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
        XCTAssertThrowsError(try CLICommand.parse(["secret", "test", "password", "--remove"]))
        XCTAssertThrowsError(try CLICommand.parse(["secret", "test", "totp", "--key", "file"]))
        XCTAssertThrowsError(try CLICommand.parse(["secret", "test", "certificate", "--remove", "--key", "file"]))
        XCTAssertNotNil(VPNLog.clientCertificateError("Valid client certificate is required"))
        XCTAssertNotNil(VPNLog.clientCertificateError("TLS alert bad certificate"))
        XCTAssertNil(VPNLog.clientCertificateError("Gateway certificate validation failed"))
        XCTAssertFalse(ConnectionManager.isRetryable(ClientIdentity.Failure.expired))
    }

    func testInterruptedFilesAndSweep() throws {
        let files = PrivateToolFiles()
        defer { files.shutdown() }
        let fm = FileManager.default
        for purpose in PrivateToolFiles.Purpose.allCases {
            let path = try files.create(purpose, in: home.path)
            for file in purpose.files { try files.write(Data([1]), in: path, file: file) }
            let stale = home.appendingPathComponent(purpose.prefix + "123ABC")
            try fm.createDirectory(at: stale, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
            for file in purpose.files { try Data([2]).write(to: stale.appendingPathComponent(file)) }
            let other = home.appendingPathComponent("other-" + purpose.rawValue)
            try fm.createDirectory(at: other, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
            let keep = other.appendingPathComponent(purpose.files[0])
            try Data([3]).write(to: keep)
            try fm.createSymbolicLink(at: home.appendingPathComponent(purpose.prefix + "ZZZZZZ"), withDestinationURL: other)
            PrivateToolFiles.sweep(in: home.path, purpose: purpose)
            XCTAssertFalse(fm.fileExists(atPath: stale.path))
            XCTAssertTrue(fm.fileExists(atPath: keep.path))
            XCTAssertTrue(fm.fileExists(atPath: path + "/" + purpose.files[0]))
        }
        files.shutdown()
        XCTAssertThrowsError(try files.create(.import, in: home.path))
        XCTAssertFalse(try fm.contentsOfDirectory(atPath: home.path).contains { $0.hasPrefix("passtunnel-") && !$0.hasSuffix("ZZZZZZ") })
    }

    @MainActor func testOpenConnectFailuresDoNotRetry() async throws {
        let alert = "Failed to read from TLS/DTLS socket: A TLS fatal alert has been received."
        for message in [
            "Server requested SSL client certificate; none was configured",
            "Server requested SSL client certificate after one was provided",
            "Client certificate missing or incorrect (Certificate Validation Failure)",
            "SSL connection failure due to fatal alert: Certificate is bad",
            "SSL connection failure due to fatal alert: Certificate is required",
            "SSL connection failure due to fatal alert: CA is unknown", "Got HTTP response: HTTP/1.1 401 No certificate", alert
        ] {
            let log = message + "\n"
            let errors = [
                VPNLog.openConnectSignInError(log, status: 1, credentialsSent: true, authgroup: "", server: ""),
                VPNLog.globalProtectSignInError(log, status: 1, credentialsSent: false, gateway: "", host: "", port: 443, server: ""),
                try XCTUnwrap(VPNLog.openConnectTLSFailure(log, tunnel: true))
            ]
            for error in errors {
                guard case .signInUnusable(let reason) = error else { return XCTFail(message) }
                XCTAssertFalse(ConnectionManager.isRetryable(error))
                XCTAssertFalse(reason.lowercased().contains("import one"))
                XCTAssertEqual(reason.lowercased().contains("certificate"), message != alert)
            }
        }
    }

    func testCertificateRequestRepeatsInit() {
        let post = "POST https://192.0.2.1/\n"
        for request in [VPNLog.noClientCertificate, VPNLog.repeatedClientCertificate] {
            let repeatInit = post + request + "\n" + post
            XCTAssertFalse(VPNLog.openConnectCredentialsSent(repeatInit))
            XCTAssertTrue(VPNLog.openConnectCredentialsSent(repeatInit + post))
            XCTAssertTrue(VPNLog.openConnectCredentialsSent(post + post + request + "\n"))
            XCTAssertTrue(VPNLog.openConnectCredentialsSent(post + "prompt: " + request + "\n" + post))
        }
        XCTAssertTrue(VPNLog.openConnectCredentialsSent(post + post))
        guard
            case .signInUnusable = VPNLog.openConnectSignInError(
                post + post, status: 1, credentialsSent: true, authgroup: "", server: "", possibleCertificateRetry: true)
        else { return XCTFail("A silent retry cannot establish a password rejection") }
    }

    func testFortiStatusSurvivesMasking() {
        let up = "INFO:   Tunnel is up and running."
        for password in ["Run", "tunnel"] {
            let copier = MaskingCopier(readFD: -1, logFD: -1, secrets: [password], forti: true)
            XCTAssertTrue(VPNLog.fortiIsUp(copier.masked(Array(up.utf8))))
            XCTAssertFalse(copier.masked(Array((up + " " + password).utf8)).lowercased().contains(password.lowercased()))
            XCTAssertFalse(VPNLog.fortiIsUp(OutputMask.apply(up, secrets: [password])))
        }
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
    private func generate(checkFormats: Bool = false) throws -> ClientIdentity {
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
        if checkFormats {
            let export = ["pkcs12", "-export", "-in", cert.path, "-inkey", key.path, "-passout", "stdin", "-out", bundle.path]
            try run(export + ["-name", "Müşteri"])
            XCTAssertEqual(try ClientCertificate.load(bundle, passphrase: password), identity)
            #if os(Linux)
            let version = try SystemToolRunner().run("/usr/bin/openssl", ["version"], environment: [:], input: Data(), timeout: 5)
            if let major = Int(String(decoding: version.output, as: UTF8.self).split(separator: " ").dropFirst().first?.prefix(1) ?? ""),
                major >= 3
            {
                try run(export + ["-legacy", "-certpbe", "PBE-SHA1-RC2-40"])
                XCTAssertEqual(try ClientCertificate.load(bundle, passphrase: password), identity)
            }
            #endif
            let other = home.appendingPathComponent("other.pem")
            try run([
                "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-days", "2", "-subj", "/CN=other",
                "-keyout", home.appendingPathComponent("other.key").path, "-out", other.path
            ])
            let ca = try String(contentsOf: other, encoding: .utf8)
            let chain = try write(ca + identity.certificates, name: "chain.pem")
            let reordered = try ClientCertificate.load(chain, keyFile: key, passphrase: "")
            XCTAssertTrue(reordered.certificates == identity.certificates + ca)
            XCTAssertTrue(reordered.key == identity.key)
        }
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
        let identity = try generate(checkFormats: true)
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
