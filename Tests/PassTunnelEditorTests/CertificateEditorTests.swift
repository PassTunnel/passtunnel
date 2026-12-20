import Foundation
import PassTunnelKit
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnel
@testable import PassTunnelCore

final class CertificateEditorTests: XCTestCase {
    private static let passphrase = "sample-passphrase"

    private struct Fixture {
        let root: URL
        let store: ProfileStore
        let vault: SecretVault
        var bundle: URL { root.appendingPathComponent("alice.p12") }
        var certificate: URL { root.appendingPathComponent("alice.pem") }
        var key: URL { root.appendingPathComponent("alice.key") }
        var otherKey: URL { root.appendingPathComponent("other.key") }
    }

    /// A temporary store, secrets in memory, and a certificate made for the test.
    @MainActor private func withFixture(_ test: @MainActor (Fixture) async throws -> Void) async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        let overrides = [
            "PASSTUNNEL_HOME": root.path, "PASSTUNNEL_KEYCHAIN_SERVICE": "PassTunnelTests-\(UUID().uuidString)",
            "PASSTUNNEL_SECRET_STORE": "memory"
        ]
        let previous = ProcessInfo.processInfo.environment
        for (key, value) in overrides { setenv(key, value, 1) }
        defer {
            for key in overrides.keys {
                if let value = previous[key] { setenv(key, value, 1) } else { unsetenv(key) }
            }
            try? FileManager.default.removeItem(at: root)
        }
        let f = Fixture(root: root, store: ProfileStore(paths: AppPaths(root: root.appendingPathComponent("home"))), vault: SecretVault())
        try openssl([
            "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-days", "90", "-subj", "/CN=alice", "-keyout", f.key.path, "-out",
            f.certificate.path
        ])
        try openssl(["pkcs12", "-export", "-in", f.certificate.path, "-inkey", f.key.path, "-passout", "stdin", "-out", f.bundle.path])
        try openssl(["genrsa", "-out", f.otherKey.path, "2048"])
        try await test(f)
    }

    private func openssl(_ args: [String]) throws {
        let run = try SystemToolRunner().run(
            "/usr/bin/openssl", args, environment: ["LC_ALL": "C"], input: Data((Self.passphrase + "\n").utf8), timeout: 20)
        XCTAssertEqual(run.status, 0)
    }

    @MainActor private func savedModel(_ f: Fixture, type: VPNType = .forti) throws -> EditorModel {
        var p = try f.store.create(name: "Acme", type: type)
        p.host = "vpn.example.com"
        p.username = "alice"
        p.otpMode = .none
        try f.store.save(p)
        try Secrets.set(p.id, .password, "sample-value")
        return EditorModel(profileID: p.id, newType: nil, store: f.store, vault: f.vault)
    }

    @MainActor func testBundleAsksForItsPassphraseAndIsSavedOnlyOnSave() async throws {
        try await withFixture { f in
            let model = try savedModel(f, type: .anyconnect)
            let id = model.draft.id
            model.certificate.choose(f.bundle)
            await model.openCertificate()
            XCTAssertTrue(model.certificate.asksPassphrase)
            XCTAssertNil(model.error(.certificate), "a locked file is not an error yet")
            XCTAssertNil(model.save())
            XCTAssertEqual(model.firstErrorField, .certificate)

            model.certificate.passphrase = "wrong"
            await model.openCertificate()
            XCTAssertEqual(model.error(.certificate), CertificateInput.message(for: ClientIdentity.Failure.passphrase))

            model.certificate.passphrase = Self.passphrase
            await model.openCertificate()
            XCTAssertEqual(model.certificate.opened?.details.subject, "alice")
            XCTAssertEqual(model.certificate.passphrase, "")
            XCTAssertNil(try f.store.get(id).clientIdentity, "nothing is stored before Save")
            XCTAssertFalse(Secrets.has(id, .identity))

            XCTAssertEqual(model.save(), id, String(describing: model.errors))
            let saved = try f.store.get(id)
            let revision = try XCTUnwrap(saved.clientIdentity)
            XCTAssertEqual(try ClientCertificate.resolve(revision, stored: Secrets.get(id, .identity)), model.certificate.opened?.identity)
            guard case .details(let details) = ClientCertificate.stored(saved, vault: f.vault) else { return XCTFail("Expected the details") }
            XCTAssertEqual(details.subject, "alice")
            XCTAssertEqual(details.validity(at: Date()), .valid)
            XCTAssertEqual(details.validity(at: details.expires.addingTimeInterval(-5 * 86_400)), .expiresSoon(days: 5))
            XCTAssertEqual(details.validity(at: details.expires), .expired)

            // Removing: undone, then saved. The password stays.
            let again = EditorModel(profileID: id, newType: nil, store: f.store, vault: f.vault)
            again.removeCertificate()
            XCTAssertNil(again.normalized.clientIdentity)
            again.keepStoredCertificate()
            XCTAssertEqual(again.normalized.clientIdentity, revision)
            again.removeCertificate()
            XCTAssertEqual(again.save(), id)
            XCTAssertNil(try f.store.get(id).clientIdentity)
            XCTAssertFalse(Secrets.has(id, .identity))
            XCTAssertEqual(Secrets.get(id, .password), "sample-value")
        }
    }

    @MainActor func testSeparateKeyFile() async throws {
        try await withFixture { f in
            let model = try savedModel(f)
            model.certificate.choose(f.certificate)
            XCTAssertTrue(model.certificate.needsKeyFile)
            XCTAssertNil(model.save())
            XCTAssertNotNil(model.error(.certificate))

            model.certificate.chooseKey(f.otherKey)
            await model.openCertificate()
            XCTAssertEqual(model.error(.certificate), CertificateInput.message(for: ClientIdentity.Failure.mismatch))
            model.certificate.chooseKey(f.key)
            await model.openCertificate()
            XCTAssertNotNil(model.certificate.opened)
            XCTAssertNotNil(model.save(), String(describing: model.errors))
        }
    }

    @MainActor func testNewProfileAndUnusableFiles() async throws {
        try await withFixture { f in
            let model = EditorModel(profileID: nil, newType: .globalprotect, store: f.store, vault: f.vault)
            model.draft.name = "Acme"
            model.setServerText("vpn.example.com")
            model.draft.otpMode = .none
            model.newPassword = "sample-value"
            model.certificate.choose(f.otherKey)
            XCTAssertEqual(model.error(.certificate), CertificateInput.message(for: ClientIdentity.Failure.malformed))
            XCTAssertNil(model.save())

            model.certificate.choose(f.bundle)
            await model.openCertificate()
            model.certificate.passphrase = Self.passphrase
            await model.openCertificate()
            let id = try XCTUnwrap(model.save(), String(describing: model.errors))
            let saved = try f.store.get(id)
            XCTAssertNotNil(try ClientCertificate.resolve(XCTUnwrap(saved.clientIdentity), stored: Secrets.get(id, .identity)))
        }
    }

    @MainActor func testExpiredFileIsRefused() async throws {
        try await withFixture { f in
            let request = f.root.appendingPathComponent("alice.csr")
            let config = f.root.appendingPathComponent("ca.cnf")
            let expired = f.root.appendingPathComponent("expired.pem")
            try Data().write(to: f.root.appendingPathComponent("index.txt"))
            try Data("01\n".utf8).write(to: f.root.appendingPathComponent("serial"))
            let text = """
                [ca]
                default_ca = sample
                [sample]
                database = \(f.root.path)/index.txt
                serial = \(f.root.path)/serial
                new_certs_dir = \(f.root.path)
                default_md = sha256
                policy = any
                [any]
                commonName = supplied

                """
            try Data(text.utf8).write(to: config)
            try openssl(["req", "-new", "-key", f.key.path, "-subj", "/CN=alice", "-out", request.path])
            try openssl([
                "ca", "-batch", "-notext", "-config", config.path, "-selfsign", "-keyfile", f.key.path, "-in", request.path,
                "-startdate", "200101000000Z", "-enddate", "210101000000Z", "-out", expired.path
            ])
            let model = try savedModel(f)
            model.certificate.choose(expired)
            model.certificate.chooseKey(f.key)
            await model.openCertificate()
            XCTAssertEqual(model.error(.certificate), CertificateInput.message(for: ClientIdentity.Failure.expired))
            XCTAssertNil(model.save())
        }
    }

    @MainActor func testErrorsGoToTheCertificateField() {
        XCTAssertEqual(EditorModel.field(for: ClientIdentity.Failure.mismatch), .certificate)
        XCTAssertEqual(EditorModel.field(for: PTError.protectedSecretUnreadable(.identity)), .certificate)
        XCTAssertEqual(EditorModel.field(for: PTError.protectedSecretUnreadable(.totp)), .totpSecret)
        XCTAssertEqual(EditorModel.field(for: PTError.invalidField("client_identity")), .certificate)
        var unusable = ProtectionKeyUnusable(CocoaError(.featureUnsupported))
        unusable.kinds = [.identity]
        XCTAssertEqual(EditorModel.field(for: unusable), .certificate)
    }

    /// The cards follow the errors Core reports.
    func testProblemsFromFailures() {
        func problem(_ error: Error, log: String? = nil) -> ClientCertificateProblem? {
            ClientCertificateProblem(
                ConnectionFailure.of(error, log: log, handed: nil, at: Date(), credentialsSent: false), error: error.localizedDescription)
        }
        XCTAssertEqual(problem(VPNLog.clientCertificateError("TLS alert certificate required")!), .required)
        XCTAssertEqual(problem(VPNLog.clientCertificateError("SSL alert bad certificate")!), .refused)
        XCTAssertEqual(problem(ClientIdentity.Failure.expired), .expired)
        XCTAssertEqual(problem(ClientIdentity.Failure.missing), .missing)
        XCTAssertEqual(problem(ClientIdentity.Failure.mismatch), .unusable)
        XCTAssertEqual(problem(PTError.protectedSecretUnreadable(.identity)), .unusable)
        XCTAssertNil(problem(ClientIdentity.Failure.unavailable))
        XCTAssertNil(problem(PTError.protectedSecretUnreadable(.password)))
        XCTAssertNil(problem(PTError.signInUnusable("another server")))
        XCTAssertEqual(ClientCertificateProblem.reasons.count, ClientCertificateProblem.allCases.count)
    }
}
