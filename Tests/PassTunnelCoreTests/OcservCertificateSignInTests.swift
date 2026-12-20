import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelVPNConfig

// MARK: - Against a real ocserv that asks for a client certificate too (opt-in)

/// Client certificates (#378) against the same image started with `certificate` (Tests/ocserv/certificate.conf):
/// it takes a certificate of its test CA, the password and the code, all three. As `OcservSignInTests`, and only
/// with these as well:
///
/// - `PASSTUNNEL_TEST_OCSERV_CERT_SERVER`: `host:port` of that server (the same image, so the same pin).
/// - `PASSTUNNEL_TEST_OCSERV_CERT_DIR`: a copy of the image's `/etc/ocserv/client`.
///
/// The import runs as a regular user only (`ClientCertificate.load`), so as root these are skipped.
extension OcservSignInTests {
    /// The passphrase of bob's key in the image (test only).
    nonisolated static let passphrase = "example-passphrase"

    /// Points `server` at the one that asks for a certificate.
    func useCertificateServer() throws {
        let env = ProcessInfo.processInfo.environment
        guard let address = env["PASSTUNNEL_TEST_OCSERV_CERT_SERVER"], !address.isEmpty else {
            throw XCTSkip("set PASSTUNNEL_TEST_OCSERV_CERT_SERVER to the test server started with `certificate` to run")
        }
        guard geteuid() != 0 else { throw XCTSkip("client certificates are imported by a regular user") }
        let colon = try XCTUnwrap(address.lastIndex(of: ":"), address)
        server.host = String(address[..<colon])
        server.port = try XCTUnwrap(Int(address[address.index(after: colon)...]), address)
    }

    /// Imports `<name>.pem` and `<name>-key.pem` of the image, as `passtunnel secret ID certificate` does.
    func importCertificate(_ name: String, passphrase: String = "", to p: Profile, _ m: ConnectionManager) throws {
        let dir = try XCTUnwrap(ProcessInfo.processInfo.environment["PASSTUNNEL_TEST_OCSERV_CERT_DIR"], "PASSTUNNEL_TEST_OCSERV_CERT_DIR")
        let file = URL(fileURLWithPath: dir).appendingPathComponent(name)
        let identity = try ClientCertificate.load(
            file.appendingPathExtension("pem"), keyFile: URL(fileURLWithPath: file.path + "-key.pem"), passphrase: passphrase)
        try ClientCertificate.save(identity, id: p.id, store: store, vault: m.vault)
    }

    /// A manager whose real openconnect runs are watched for the files they are given.
    fileprivate func makeWatchedManager(holdAtTheCode: Bool = false) -> (ConnectionManager, WatchingRunner) {
        let runner = WatchingRunner(holdAtTheCode: holdAtTheCode)
        let m = makeManager()
        m.toolRunner = runner
        return (m, runner)
    }

    /// While the one sign-in ran, its directory held the key and the certificate, for this user only; now it is gone.
    fileprivate func checkTheFilesAreGone(_ runner: WatchingRunner, file: StaticString = #filePath, line: UInt = #line) throws {
        XCTAssertEqual(runner.runs, 1, "one sign-in", file: file, line: line)
        let seen = try XCTUnwrap(runner.seen, "openconnect reached the server", file: file, line: line)
        XCTAssertEqual(seen.directoryMode, 0o700, file: file, line: line)
        XCTAssertEqual(seen.modes, ["client.key": 0o600, "client.pem": 0o600, "openconnect.conf": 0o600], file: file, line: line)
        XCTAssertEqual(seen.owners, [geteuid()], file: file, line: line)
        XCTAssertTrue(seen.holdsKey, "client.key is the private key", file: file, line: line)
        XCTAssertFalse(FileManager.default.fileExists(atPath: seen.directory), "removed", file: file, line: line)
    }

    /// Connects `user` with the certificate, and checks what reached the helper and what is left.
    private func signIn(_ user: String, passphrase: String = "") async throws {
        // This server keeps its own record of the codes it accepted.
        let account = user + " (certificate)"
        try await freshWindow(account)
        let p = try makeProfile(user: user)
        let (m, runner) = makeWatchedManager()
        try importCertificate(user, passphrase: passphrase, to: p, m)
        try await m.connect(p.id)
        guard case .connected = m.state(p.id) else { return XCTFail("\(m.state(p.id)) \(m.lastError[p.id] ?? "")") }
        Self.accepted[account] = m.usedCode(p.id)?.counter
        let s = try XCTUnwrap(starts().first)
        XCTAssertEqual(s.serverCert, server.pin)
        try checkTheHelperTakesIt(s)
        checkNothingLeaks(p, m, cookie: s.cookie)
        try checkTheFilesAreGone(runner)
    }

    // MARK: Signed in

    func testACertificateWithAnUnencryptedKey() async throws {
        try useCertificateServer()
        try await signIn("alice")
    }

    /// The passphrase opens the key at the import; openconnect gets the key without it.
    func testACertificateWithAPassphraseProtectedKey() async throws {
        try useCertificateServer()
        try await signIn("bob", passphrase: Self.passphrase)
    }

    // MARK: Refused

    /// Refused by the import with its own reason: nothing is saved and openconnect never runs, so neither the
    /// password nor a code goes anywhere.
    func testAWrongPassphrase() async throws {
        try useCertificateServer()
        let p = try makeProfile(user: "bob")
        let (m, runner) = makeWatchedManager()
        for wrong in ["not-the-passphrase", ""] {
            XCTAssertThrowsError(try importCertificate("bob", passphrase: wrong, to: p, m)) { error in
                guard case ClientIdentity.Failure.passphrase = error else { return XCTFail("\(error)") }
                XCTAssertEqual(ConnectionFailure.of(error, log: nil, handed: nil, at: Date()).kind, .configuration)
            }
        }
        XCTAssertNil(try store.get(p.id).clientIdentity)
        XCTAssertFalse(Secrets.has(p.id, .identity))
        XCTAssertEqual(runner.runs, 0)
        XCTAssertNil(m.usedCode(p.id))
    }

    /// ocserv takes the user name, then answers "401 No certificate": told as a certificate that is missing, not as
    /// a wrong password. The user name's form counts as the sign-in (docs/ARCHITECTURE.md, "Credentials sent"), so
    /// the code stays reserved, though ocserv never asked for it.
    func testNoCertificate() async throws {
        try useCertificateServer()
        let p = try makeProfile()
        let (m, runner) = makeWatchedManager()
        do {
            try await m.connect(p.id)
            XCTFail("connected")
        } catch {
            guard case .signInUnusable? = error as? PTError else { return XCTFail("\(error)") }
            XCTAssertFalse(ConnectionManager.isRetryable(error))
        }
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .failed)
        XCTAssertEqual(failure.reason, "The server requested a client certificate. Check the certificate configured for this profile.")
        #if os(macOS)
        XCTAssertEqual(ClientCertificateProblem(failure, error: m.lastError[p.id]), .required, "what the app tells")
        #endif
        XCTAssertTrue(failure.credentialsSent)
        XCTAssertNotNil(m.usedCode(p.id))
        let log = VPNLog.read(store.logURL(p.id))
        XCTAssertTrue(log.contains("401 No certificate"), log)
        XCTAssertFalse(log.contains("Please enter your password."), "it never asked for the password")
        XCTAssertTrue(starts().isEmpty)
        checkNothingLeaks(p, m)
        let seen = try XCTUnwrap(runner.seen)
        XCTAssertEqual(seen.modes, ["openconnect.conf": 0o600], "no identity, no key file")
        XCTAssertFalse(FileManager.default.fileExists(atPath: seen.directory))
    }

    /// ocserv closes the connection on a certificate of another CA without a TLS alert or any other word, before a
    /// form: no evidence of the cause, so the failure is the general one, with nothing sent and the code given back.
    func testACertificateOfAnotherCA() async throws {
        try useCertificateServer()
        let p = try makeProfile()
        let (m, runner) = makeWatchedManager()
        try importCertificate("other", to: p, m)
        do {
            try await m.connect(p.id)
            XCTFail("connected")
        } catch {
            guard case .connectFailed? = error as? PTError else { return XCTFail("\(error)") }
        }
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .failed)
        XCTAssertFalse(failure.credentialsSent)
        XCTAssertNil(m.usedCode(p.id), "no form was sent: the code's window is given back")
        let log = VPNLog.read(store.logURL(p.id))
        XCTAssertTrue(log.contains("Using client certificate 'alice'"), log)
        XCTAssertFalse(log.contains("Please enter your"), log)
        XCTAssertTrue(starts().isEmpty)
        checkNothingLeaks(p, m)
        try checkTheFilesAreGone(runner)
    }

    /// The certificate does not stand in for the code: a wrong one is a refused sign-in, as without a certificate.
    func testTheRightCertificateAndAWrongCode() async throws {
        try useCertificateServer()
        let p = try makeProfile(totpSecret: "JBSWY3DPEHPK3PXP")
        let (m, runner) = makeWatchedManager()
        try importCertificate("alice", to: p, m)
        do {
            try await m.connect(p.id)
            XCTFail("connected")
        } catch {
            guard case .authFailed? = error as? PTError else { return XCTFail("\(error)") }
        }
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .authRejected)
        XCTAssertTrue(failure.codeSent)
        let log = VPNLog.read(store.logURL(p.id))
        XCTAssertTrue(log.contains("Please enter your OTP password."), log)
        XCTAssertTrue(starts().isEmpty)
        checkNothingLeaks(p, m)
        try checkTheFilesAreGone(runner)
    }

    // MARK: Cancelled

    /// Disconnected while openconnect waits at ocserv's form for the code, signed in that far with the certificate
    /// and the password: the key is there until then, and gone once the connect has ended.
    func testACancelledSignInRemovesTheKey() async throws {
        try useCertificateServer()
        let p = try makeProfile()
        let (m, runner) = makeWatchedManager(holdAtTheCode: true)
        try importCertificate("alice", to: p, m)
        let connecting = Task { try await m.connect(p.id) }
        let deadline = Date().addingTimeInterval(30)
        while runner.seen == nil, Date() < deadline { try await Task.sleep(nanoseconds: 50_000_000) }
        let directory = runner.seen?.directory ?? ""
        XCTAssertTrue(FileManager.default.fileExists(atPath: directory + ClientIdentity.keyFile), "still signing in")
        guard case .connecting = m.state(p.id) else { return XCTFail("\(m.state(p.id))") }
        try await m.disconnect(p.id)
        do {
            try await connecting.value
            XCTFail("connected")
        } catch {
            XCTAssertEqual(error as? PTError, .connectCancelled)
        }
        XCTAssertTrue(starts().isEmpty)
        try checkTheFilesAreGone(runner)
    }
}

/// The real runner, which also looks at the files a sign-in was given while its openconnect runs: once that has a TLS
/// session with the server or, with `holdAtTheCode`, once the server asks for the code. Standard input stays open
/// until then; with `holdAtTheCode` the code is kept back, so openconnect waits there until it is stopped.
private final class WatchingRunner: ToolRunning, @unchecked Sendable {
    struct Seen {
        var directory: String
        var directoryMode: Int
        var modes: [String: Int]
        var owners: Set<uid_t>
        var holdsKey: Bool
    }

    private let base = SystemToolRunner(timeoutStop: .kill)
    private let holdAtTheCode: Bool
    private let lock = NSLock()
    private var _runs = 0
    private var _seen: Seen?

    init(holdAtTheCode: Bool) { self.holdAtTheCode = holdAtTheCode }

    /// The sign-ins started.
    var runs: Int { lock.withLock { _runs } }
    var seen: Seen? { lock.withLock { _seen } }

    func run(
        _ path: String, _ arguments: [String], environment: [String: String], input: Data, timeout: TimeInterval
    ) throws -> ToolOutput {
        try run(path, arguments, environment: environment, input: input, timeout: timeout, cancellation: nil)
    }

    func run(
        _ path: String, _ arguments: [String], environment: [String: String], input: Data, timeout: TimeInterval,
        cancellation: ToolCancellation?
    ) throws -> ToolOutput {
        guard arguments.last == "--authenticate", let config = arguments.first?.dropFirst("--config=".count) else {
            return try base.run(path, arguments, environment: environment, input: input, timeout: timeout, cancellation: cancellation)
        }
        lock.withLock { _runs += 1 }
        let directory = (String(config) as NSString).deletingLastPathComponent
        let marker = Data((holdAtTheCode ? "Please enter your OTP password." : "Connected to HTTPS on ").utf8)
        let first = holdAtTheCode ? input.prefix(through: try XCTUnwrap(input.firstIndex(of: 0x0A))) : input
        let watched = ToolInput(
            [UInt8](first), second: { _ in false },
            decide: { [self] errorOutput in
                guard errorOutput.range(of: marker) != nil else { return .wait }
                if seen == nil {
                    let found = Self.look(directory)
                    lock.withLock { _seen = found }
                }
                return holdAtTheCode ? .wait : .close
            })
        return try base.run(path, arguments, environment: environment, input: watched, timeout: timeout, cancellation: cancellation)
    }

    private static func look(_ directory: String) -> Seen {
        func info(_ path: String) -> stat {
            var st = stat()
            return lstat(path, &st) == 0 ? st : stat()
        }
        var seen = Seen(directory: directory, directoryMode: Int(info(directory).st_mode & 0o777), modes: [:], owners: [], holdsKey: false)
        for name in (try? FileManager.default.contentsOfDirectory(atPath: directory)) ?? [] {
            let st = info(directory + "/" + name)
            seen.modes[name] = Int(st.st_mode & 0o777)
            seen.owners.insert(st.st_uid)
        }
        let key = FileManager.default.contents(atPath: directory + ClientIdentity.keyFile) ?? Data()
        seen.holdsKey = key.starts(with: Data("-----BEGIN PRIVATE KEY-----\n".utf8))
        return seen
    }
}
