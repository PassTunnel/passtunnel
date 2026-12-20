import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared
@testable import PassTunnelVPNConfig

final class ClientCertificateTests: CoreTestCase {
    @MainActor func testCommandAndFailures() async throws {
        XCTAssertEqual(
            try CLICommand.parse(["secret", "test", "certificate", "leaf.pem", "--key", "key.pem", "--json"]),
            .certificate(id: "test", file: "leaf.pem", key: "key.pem", json: true))
        XCTAssertEqual(
            try CLICommand.parse(["secret", "test", "certificate", "--remove"]),
            .certificate(id: "test", file: nil, key: nil))
        XCTAssertThrowsError(try CLICommand.parse(["secret", "test", "certificate", "bundle", "--passphrase", "value"]))
        XCTAssertThrowsError(try CLICommand.parse(["secret", "test", "identity"]))
        XCTAssertNotNil(VPNLog.clientCertificateError("Valid client certificate is required"))
        XCTAssertNotNil(VPNLog.clientCertificateError("TLS alert bad certificate"))
        XCTAssertNil(VPNLog.clientCertificateError("Gateway certificate validation failed"))
        XCTAssertFalse(ConnectionManager.isRetryable(ClientIdentity.Failure.expired))
    }

    func testChecksRequireBothExactPaths() throws {
        let dir = "/private/run"
        let forti = FortiConfig(host: "192.0.2.1", username: "test", password: "test")
        let text = try forti.render(identityDirectory: dir)
        let count = text.split(separator: "\n").count
        XCTAssertThrowsError(try FortiConfig.checkRendered(text, lineCount: count))
        XCTAssertThrowsError(
            try FortiConfig.checkRendered(
                text.replacingOccurrences(of: "client.key", with: "other"), lineCount: count, identityDirectory: dir))
        XCTAssertThrowsError(try forti.render(identityDirectory: "/tmp/../etc"))
        for proto in OpenConnectProtocol.allCases {
            let auth = OpenConnectAuthConfig(protocol: proto, host: "192.0.2.1", username: "test")
            let output = try auth.render(noExternalAuth: true, identityDirectory: dir)
            let lines = output.split(separator: "\n").count
            let ca = OpenConnectConfig.systemCAFile
            XCTAssertThrowsError(try OpenConnectAuthConfig.checkRendered(output, lineCount: lines, caFile: ca))
            XCTAssertThrowsError(try OpenConnectConfig.checkRendered(output, lineCount: lines))
            for changed in ["pkcs11:token", "/private/run/other", "/private/run/../client.key", ""] {
                let bad = output.replacingOccurrences(of: dir + ClientIdentity.keyFile, with: changed)
                XCTAssertThrowsError(try OpenConnectAuthConfig.checkRendered(bad, lineCount: lines, caFile: ca, identityDirectory: dir))
            }
        }
    }

    /// Make a fresh identity locally. The generated key never enters the test log.
    private func generate() throws -> ClientIdentity {
        guard geteuid() != 0, FileManager.default.isExecutableFile(atPath: "/usr/bin/openssl") else {
            throw XCTSkip("Needs a regular user and the system certificate tool")
        }
        let key = home.appendingPathComponent("key.pem")
        let cert = home.appendingPathComponent("leaf.pem")
        let bundle = home.appendingPathComponent("bundle.p12")
        let password = UUID().uuidString
        func run(_ args: [String]) throws {
            var result = try SystemToolRunner().run(
                "/usr/bin/openssl", args, environment: ["LC_ALL": "C"], input: Data((password + "\n").utf8), timeout: 15)
            defer { result.wipe() }
            guard result.status == 0 else { throw ClientIdentity.Failure.unavailable }
        }
        try run([
            "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-days", "2", "-subj", "/CN=test",
            "-keyout", key.path, "-out", cert.path
        ])
        try run(["pkcs12", "-export", "-in", cert.path, "-inkey", key.path, "-passout", "stdin", "-out", bundle.path])
        XCTAssertThrowsError(try ClientCertificate.load(bundle, passphrase: "wrong")) { error in
            guard case ClientIdentity.Failure.passphrase = error else { return XCTFail("Unexpected error") }
        }
        let identity = try ClientCertificate.load(bundle, passphrase: password)
        XCTAssertEqual(try ClientCertificate.load(cert, keyFile: key, passphrase: ""), identity)
        let combined = try write(identity.certificates + identity.key, name: "combined.pem")
        XCTAssertEqual(try ClientCertificate.load(combined, passphrase: ""), identity)
        try run(["pkcs8", "-topk8", "-in", key.path, "-passout", "stdin", "-out", combined.path])
        XCTAssertEqual(try ClientCertificate.load(cert, keyFile: combined, passphrase: password), identity)
        try run(["genrsa", "-out", key.path, "2048"])
        XCTAssertThrowsError(try ClientCertificate.load(cert, keyFile: key, passphrase: "")) { error in
            guard case ClientIdentity.Failure.mismatch = error else { return XCTFail("Unexpected error") }
        }
        return identity
    }

    @MainActor func testImportStorageAndRemoval() async throws {
        let identity = try generate()
        let vault = SecretVault()
        for type in [VPNType.forti, .anyconnect, .globalprotect] {
            let id = try store.create(name: type.rawValue, type: type).id
            try ClientCertificate.save(identity, id: id, store: store, vault: vault)
            var profile = try store.get(id)
            let revision = try XCTUnwrap(profile.clientIdentity)
            XCTAssertEqual(try ClientCertificate.resolve(revision, stored: Secrets.get(id, .identity)), identity)
            XCTAssertThrowsError(try ClientCertificate.resolve(UUID(), stored: Secrets.get(id, .identity)))
            XCTAssertFalse(String(decoding: try JSONCoding.encode(profile), as: UTF8.self).contains("PRIVATE KEY"))
            XCTAssertNil(try ShareFile.decode(ShareFile(profile: profile).data()).profile.clientIdentity)
            profile.requireAuth = .connect
            XCTAssertTrue(SecretVault.protectedKinds(profile).contains(.identity))
            XCTAssertTrue(SecretVault.usedKinds(profile).contains(.identity))
            try ClientCertificate.save(nil, id: id, store: store, vault: vault)
            XCTAssertNil(try store.get(id).clientIdentity)
            XCTAssertFalse(Secrets.has(id, .identity))
        }
    }

    private final class RejectingTool: ToolRunning {
        var directory: String?

        func run(
            _ path: String, _ arguments: [String], environment: [String: String], input: Data, timeout: TimeInterval
        ) throws -> ToolOutput {
            let arg = try XCTUnwrap(arguments.first)
            let config = String(arg.dropFirst("--config=".count))
            XCTAssertTrue(arguments == ["--config=" + config, "--authenticate"])
            XCTAssertTrue(input == Data("answer\n".utf8))
            let dir = URL(fileURLWithPath: config).deletingLastPathComponent().path
            directory = dir
            let key = try Data(contentsOf: URL(fileURLWithPath: dir + ClientIdentity.keyFile))
            return ToolOutput(status: 1, output: Data(), errorOutput: key + Data("Client certificate rejected\n".utf8))
        }
    }

    func testFailedSignInsMaskKeyAndRemoveDirectory() throws {
        let identity = try generate()
        let answer = Array("answer\n".utf8)
        for proto in OpenConnectProtocol.allCases {
            let tool = RejectingTool()
            let config = OpenConnectAuthConfig(protocol: proto, host: "192.0.2.1", username: "test")
            let log: String
            if proto == .gp {
                let run = GlobalProtectSignIn(toolPath: "/usr/bin/openssl", runner: tool, temporaryDirectory: home.path, identity: identity)
                guard case .failure(let failure) = run.run(config, answers: answer, second: nil, secrets: [], server: config.host)
                else { return XCTFail("Expected rejection") }
                log = failure.log
            } else {
                let run = AnyConnectSignIn(toolPath: "/usr/bin/openssl", runner: tool, temporaryDirectory: home.path, identity: identity)
                guard case .failure(let failure) = run.run(config, answers: answer, secrets: [], server: config.host)
                else { return XCTFail("Expected rejection") }
                log = failure.log
            }
            XCTAssertTrue(log.contains("Client certificate rejected"))
            XCTAssertFalse(identity.logSecrets.contains(where: log.contains))
            XCTAssertFalse(FileManager.default.fileExists(atPath: try XCTUnwrap(tool.directory)))
        }
    }

    func testPrivateFilesAndWire() throws {
        let identity = try generate()
        XCTAssertThrowsError(try ClientIdentity(certificates: identity.certificates, key: identity.key + identity.key))
        XCTAssertThrowsError(try ClientIdentity(certificates: identity.certificates, key: "pkcs11:token"))
        XCTAssertThrowsError(try ClientIdentity(certificates: identity.certificates + "extra", key: identity.key))
        for proto in OpenConnectProtocol.allCases {
            let files = try SignInFiles(
                OpenConnectAuthConfig(protocol: proto, host: "192.0.2.1", username: "test"),
                temporaryDirectory: home.path, caFile: OpenConnectConfig.systemCAFile,
                noExternalAuth: true, disableIPv6: false, identity: identity)
            defer { files.remove() }
            XCTAssertEqual(try mode(URL(fileURLWithPath: files.directory)), 0o700)
            XCTAssertEqual(try mode(URL(fileURLWithPath: files.directory + ClientIdentity.keyFile)), 0o600)
            let text = try String(contentsOfFile: files.configPath, encoding: .utf8)
            XCTAssertTrue(text.contains("sslkey " + files.directory + ClientIdentity.keyFile + "\n"))
            XCTAssertFalse(text.contains("PRIVATE KEY"))
            files.remove()
            XCTAssertFalse(FileManager.default.fileExists(atPath: files.directory))
        }
        let dir = home.appendingPathComponent(PT.profilesSubpath).appendingPathComponent("test")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let start = FortiStart(
            profileID: "test", profileDir: dir.path, host: "192.0.2.1", username: "test",
            password: "test", logPath: dir.path + "/vpn.log", identity: identity)
        let core = HelperCore(runRoot: home.path + "/run", homeDirectory: { _ in self.home.path })
        let plan = try core.prepareForti(start, uid: getuid())
        defer { close(plan.logFD) }
        XCTAssertEqual(plan.arguments, ["-c", plan.runDir + "/openfortivpn.conf"])
        XCTAssertEqual(try mode(URL(fileURLWithPath: plan.runDir + ClientIdentity.keyFile)), 0o600)
        let config = try String(contentsOfFile: plan.runDir + "/openfortivpn.conf", encoding: .utf8)
        XCTAssertTrue(config.contains("user-cert = " + plan.runDir + ClientIdentity.certificateFile))
        XCTAssertTrue(config.contains("user-key = " + plan.runDir + ClientIdentity.keyFile))
        core.removeRunDir(profileID: "test", uid: getuid())
        XCTAssertFalse(FileManager.default.fileExists(atPath: plan.runDir))
        let request = HelperRequest.startForti(start)
        let data = try request.jsonData()
        XCTAssertEqual(try HelperCore.decodeRequest(data), request)
        let json = String(decoding: data, as: UTF8.self)
        XCTAssertTrue(json.contains("start_forti_identity"))
        XCTAssertThrowsError(try HelperCore.decodeRequest(Data(json.replacingOccurrences(of: "start_forti_identity", with: "start_forti").utf8)))
        XCTAssertThrowsError(try HelperCore.decodeRequest(Data(json.replacingOccurrences(of: "BEGIN PRIVATE KEY", with: "BEGIN OTHER").utf8)))
        XCTAssertFalse(String(reflecting: request).contains("PRIVATE KEY"))
    }
}
