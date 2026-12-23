import Foundation
import PassTunnelKit
import PassTunnelShared
import PassTunnelVPNConfig

/// Cisco AnyConnect: what openconnect 9.21 and PassTunnel's own hook write (docs/ARCHITECTURE.md, "Supervision
/// and log"). Two runs: the user's sign-in (`openconnect --authenticate`, its standard error, which
/// `AnyConnectSignIn` writes to the profile's log) and the helper's tunnel run (its log, which the helper
/// replaces when it starts the tunnel).
///
/// A server chooses part of what openconnect prints (form errors and messages, the CONNECT reply's status
/// line, which may hold a CR), so none of this decides anything a server could gain from: whether the
/// tunnel is up or its set-up failed comes from the helper (`TunnelStatus`, from the hook's root-owned
/// record), and the sign-in's lines are read only in the exact form openconnect writes them, as whole
/// LF-terminated lines, mostly from before the first TLS session.
extension VPNLog {
    // MARK: lines

    /// The log's complete lines, split at LF only, without the ones that hold any other control byte or anything
    /// but printable ASCII: those are text a server sent (a CR could make a line look like two), never a line of
    /// openconnect's or the hook's own that is read here. What follows the last LF is not a line yet (the
    /// tool was writing it, or a server's text ends there) and is never read.
    static func openConnectLines(_ text: String) -> [Substring] {
        text.split(separator: "\n", omittingEmptySubsequences: false).dropLast().filter { line in
            line.utf8.allSatisfy { (0x20...0x7E).contains($0) }
        }
    }

    // MARK: the tunnel run (display only)

    /// What the hook's last line says, for display (the address shown, the routes and DNS kept for the
    /// overlap check): never whether the session is up, which is `TunnelStatus`. Only whole lines of printable
    /// ASCII that start with the hook's prefix count, a success line only in exactly the form the hook writes
    /// (`VPNHook.Report.parse`).
    public enum OpenConnectHookState: Equatable, Sendable {
        case up(VPNHook.Report)
        case failed(reason: String)
    }

    public static func openConnectHook(_ text: String) -> OpenConnectHookState? {
        var state: OpenConnectHookState?
        for line in openConnectLines(text) where line.hasPrefix(VPNHook.linePrefix) {
            if line.hasPrefix(VPNHook.failurePrefix) {
                state = .failed(reason: String(line.dropFirst(VPNHook.failurePrefix.count)))
            } else if let report = VPNHook.Report.parse(line) {
                state = .up(report)
            }
        }
        return state
    }

    /// The hook's report in the log, for display, when its last line is the success line and (when given) it
    /// names `interface`, the one the helper reported.
    public static func openConnectReport(_ text: String, interface: String? = nil) -> VPNHook.Report? {
        guard case .up(let report) = openConnectHook(text), interface == nil || report.interface == interface else { return nil }
        return report
    }

    /// The log's last line is the hook's success line (display only: the activity's "disconnected" wording).
    public static func openConnectIsUp(_ text: String) -> Bool { openConnectReport(text) != nil }

    /// The address to show for a session the helper reports up on `interface`: the first one of the hook's
    /// line, "" when the log has none for that interface.
    public static func openConnectAddress(_ text: String, interface: String?) -> String {
        openConnectReport(text, interface: interface)?.addresses.first?.description ?? ""
    }

    // MARK: the sign-in run

    /// Every request openconnect makes while signing in is logged before it is sent, as
    /// `POST https://<host>[:<port>]/<path>` (http.c 894). The first is the initial request
    /// (`<config-auth type="init">`), which carries no credentials; a form is only submitted, with the
    /// password and the code, in a later one. Count even after a prompt without a line break.
    /// A caller that has only part of the output must take the credentials as sent.
    public static func openConnectPosts(_ text: String) -> Int {
        text.components(separatedBy: openConnectPost).count - 1
    }

    static let openConnectPost = "POST https://"

    static let noClientCertificate = "Server requested SSL client certificate; none was configured"
    static let repeatedClientCertificate = "Server requested SSL client certificate after one was provided"

    /// auth.c 1403–1426 repeats the XML init after a certificate request. Only
    /// discount an exact, marked repeat. A silent retry looks like a form submission.
    public static func openConnectCredentialsSent(_ text: String) -> Bool {
        let parts = text.components(separatedBy: openConnectPost)
        guard parts.count == 3 else { return parts.count > 3 }
        guard parts[1].hasSuffix("\n"), let first = parts[1].firstIndex(of: "\n"),
            let second = parts[2].firstIndex(of: "\n"), parts[1][..<first] == parts[2][..<second]
        else { return true }
        return !openConnectLines(parts[1]).contains { $0 == noClientCertificate || $0 == repeatedClientCertificate }
    }

    /// The lines up to the first TLS session with the server ("Connected to HTTPS on …", gnutls.c): only
    /// openconnect's own words, since nothing of the server's has been read yet. Certificate and network
    /// failures are read from these lines alone.
    static func openConnectBeforeServer(_ text: String) -> [Substring] {
        var lines: [Substring] = []
        for line in openConnectLines(text) {
            if line.hasPrefix("Connected to HTTPS on ") { break }
            lines.append(line)
        }
        return lines
    }

    /// openconnect refuses a server that asks for a CSD host scan when it has no `csd-wrapper` (auth.c
    /// 1176–1187), which PassTunnel never gives it: each message as the two whole lines it prints.
    static let openConnectHostScanMessages: [(String, String)] = [
        ("Error: Server asked us to run CSD hostscan.", "You need to provide a suitable --csd-wrapper argument."),
        (
            "Error: Server asked us to download and run a 'Cisco Secure Desktop' trojan.",
            "This facility is disabled by default for security reasons, so you may wish to enable it."
        )
    ]

    static func openConnectAskedForHostScan(_ lines: [Substring]) -> Bool {
        zip(lines, lines.dropFirst()).contains { pair in
            openConnectHostScanMessages.contains { pair.0 == $0.0 && pair.1 == $0.1 }
        }
    }

    /// What follows "None of the <n>" in openconnect's line for a pin that did not match (main.c 2613).
    static let openConnectPinMismatch = " fingerprint(s) specified via --servercert match server's certificate: "

    /// The server's certificate or key was refused: openconnect's reason ("signer not found",
    /// "certificate expired"; "not the pinned key" when a pin did not match) and the pin of the key it saw,
    /// from its hint (`--servercert pin-sha256:…`, main.c 2613–2626). nil when the lines before the TLS
    /// session say nothing of the kind. With a pin openconnect still prints "Server certificate verify
    /// failed: …" for the CA check it then ignores, so that line alone is no failure.
    static func openConnectCertificateFailure(_ lines: [Substring]) -> (reason: String, pin: String?)? {
        var reason: String?
        var pin: String?
        var failed = false
        for line in lines {
            if line.hasPrefix("Server certificate verify failed: ") {
                reason = String(line.dropFirst("Server certificate verify failed: ".count))
            } else if line.hasPrefix("None of the "), let r = line.range(of: openConnectPinMismatch) {
                failed = true
                reason = "not the pinned key"
                let hint = String(line[r.upperBound...])
                if OpenConnectPin.isValid(hint) { pin = hint }
            } else if line.hasPrefix("Certificate from VPN server \""), line.hasSuffix("\" failed verification.") {
                failed = true
            } else if line.hasPrefix("    --servercert ") {
                let hint = String(line.dropFirst("    --servercert ".count))
                if OpenConnectPin.isValid(hint) { pin = hint }
            } else if line == "SSL connection failure: Error in the certificate." {
                failed = true
            }
        }
        guard failed else { return nil }
        return (reason ?? "certificate not trusted", pin)
    }

    /// The server was not reached, from the lines before the TLS session: its name did not resolve
    /// ("getaddrinfo failed for host 'vpn.example.com': nodename nor servname provided, or not known",
    /// ssl.c 410), or nothing answered ("Failed to connect to 192.0.2.10:443: Connection refused", ssl.c 514;
    /// "Failed to open HTTPS connection to …", http.c), or the TLS handshake failed ("SSL connection failure:
    /// …"). nil when they show nothing of the kind.
    static func openConnectUnreached(_ lines: [Substring]) -> Verdict? {
        var verdict: Verdict?
        for line in lines {
            if line.hasPrefix("getaddrinfo failed for host '"), let r = line.range(of: "': ") {
                return Verdict(kind: .hostNotFound, reason: String(line[r.upperBound...]))
            }
            if line.hasPrefix("Failed to connect to "), !line.hasPrefix("Failed to connect to host "),
                let r = line.range(of: ": ", options: .backwards)
            {
                // A connection that failed on this computer stays the reason over what follows it (#325).
                if verdict.map({ PTError.isLocalConnectError($0.reason ?? "") }) != true {
                    verdict = Verdict(kind: .unreachable, reason: String(line[r.upperBound...]))
                }
            } else if line.hasPrefix("SSL connection failure: "), verdict.map({ PTError.isLocalConnectError($0.reason ?? "") }) != true {
                verdict = Verdict(kind: .unreachable, reason: String(line.dropFirst("SSL connection failure: ".count)))
            } else if line.hasPrefix("Failed to open HTTPS connection to ") || line.hasPrefix("Failed to connect to host ") {
                verdict = verdict ?? Verdict(kind: .unreachable, reason: "no connection")
            }
        }
        return verdict
    }

    /// Whether a sign-in run at the server's last known address that was stopped at its time limit (`ToolTimeout`)
    /// got no answer there: its standard error (`text`), which must be all of it (`ToolTimeout.errorOutputComplete`,
    /// the caller's to check), shows nothing sent (`sent` false: no form, by the caller's rule for the protocol), no
    /// TLS session with a server ("Connected to HTTPS on", looked for in the raw text, a last line without its line
    /// break included) and ends with a whole line. Anything else may have used the code.
    static func openConnectTimeoutUnanswered(_ text: String, sent: Bool) -> Bool {
        !sent && !text.contains("Connected to HTTPS on") && (text.isEmpty || text.hasSuffix("\n"))
    }

    /// A server name openconnect could not resolve, in its exact shape at the end of its output: "getaddrinfo failed
    /// for host '<name>': <reason>" (ssl.c 410) right before "Failed to open HTTPS connection to <name>" (the same
    /// name) and, last, an optional "Failed to complete authentication". The name when it is a valid host, "" when it
    /// is something else; nil for any other output. Whole printable lines only; a server could still print these lines
    /// in a message, which can at most turn its own refusal into this (also never retried).
    static func openConnectLookupFailure(_ lines: [Substring]) -> String? {
        var tail = Array(lines)
        if tail.last == "Failed to complete authentication" { tail.removeLast() }
        guard tail.count >= 2 else { return nil }
        let lookup = tail[tail.count - 2]
        let prefix = "getaddrinfo failed for host '"
        guard lookup.hasPrefix(prefix) else { return nil }
        let rest = lookup.dropFirst(prefix.count)
        guard let quote = rest.firstIndex(of: "'"), rest[quote...].hasPrefix("': ") else { return nil }
        let name = String(rest[..<quote])
        guard !name.isEmpty, tail[tail.count - 1] == "Failed to open HTTPS connection to " + name else { return nil }
        return OpenConnectAuthConfig.isValidHost(name) ? name.lowercased() : ""
    }

    /// Why a sign-in run that did not end with a session cookie failed, from its standard error (`text`, the
    /// whole of it, redacted) and its exit status (128 + the signal when one ended it). `credentialsSent`: the
    /// caller's verdict over the complete output (`openConnectCredentialsSent`, or true when it has only part
    /// of it). `authgroup`: the profile's group. `server` names the server in messages
    /// ("vpn.example.com:8443"). In this order:
    /// 1. dyld stopped openconnect (`toolUnsupported`: it never ran);
    /// 2. once a form may have been submitted, `authFailed` whatever else the output says: the server's
    ///    text is in it by then, and nothing is retried or reported as unsent that may have used the code
    ///    (a host scan asked for only then is a refused sign-in too); except a name that could not be
    ///    found then (`openConnectLookupFailure`): `hostNotFoundAfterSignIn`, also never retried;
    /// 3. the server asked for a host scan, in openconnect's two exact lines (`hostScanRequired`);
    /// 4. before any TLS session with the server: its certificate refused (`serverCertificateRejected`), its
    ///    name not found (`hostNotFound`), no answer (`serverUnreachable`);
    /// 5. the profile's group not among the server's (`Auth choice "<group>" not available`, main.c 2697);
    /// 6. the server asked for more answers than it was given ("User input required in non-interactive
    ///    mode", main.c 2718): `signInNeedsMoreAnswers`;
    /// 7. anything else: `connectFailed`.
    /// Steps 3–7 come before any form was submitted: nothing was sent.
    static func openConnectSignInError(
        _ text: String, status: Int32, credentialsSent: Bool, authgroup: String, server: String, possibleCertificateRetry: Bool = false
    ) -> PTError {
        let tail = tail(text)
        if status > 128, let reason = toolLoadFailure(text) { return .toolUnsupported(reason: reason, log: tail) }
        if let error = openConnectTLSFailure(text) { return error }
        let lines = openConnectLines(text)
        if credentialsSent {
            // A name that could not be found after the sign-in went out (a server that sends it on): a name problem.
            if let host = openConnectLookupFailure(lines) { return .hostNotFoundAfterSignIn(server: server, host: host, log: tail) }
            if possibleCertificateRetry {
                return .signInUnusable("Sign-in failed during client certificate or password authentication.")
            }
            return .authFailed(tail)
        }
        if openConnectAskedForHostScan(lines) { return .hostScanRequired(log: tail) }
        let early = openConnectBeforeServer(text)
        if let failure = openConnectCertificateFailure(early) {
            return .serverCertificateRejected(reason: failure.reason, pin: failure.pin, log: tail)
        }
        if let verdict = openConnectUnreached(early) {
            if verdict.kind == .hostNotFound { return .hostNotFound(server: server, log: tail) }
            return .serverUnreachable(server: server, reason: verdict.reason ?? "no connection", log: tail)
        }
        if !authgroup.isEmpty, lines.contains(where: { $0 == "Auth choice \"\(authgroup)\" not available" }) {
            return .invalidField("authgroup")
        }
        if lines.contains(where: { $0 == "User input required in non-interactive mode" }) {
            return .signInNeedsMoreAnswers(log: tail)
        }
        return .connectFailed(tail)
    }
}

extension VPNLog {
    static func openConnectTLSFailure(_ text: String, tunnel: Bool = false) -> PTError? {
        if let error = clientCertificateError(text) {
            if tunnel {
                return .signInUnusable(
                    "The gateway requested or refused a client certificate during tunnel setup. Only sign-in supports client certificates.")
            }
            return error
        }
        if text.contains("Failed to read from TLS/DTLS socket: A TLS fatal alert has been received.") {
            return .signInUnusable("The peer sent a fatal TLS alert. The reason is unknown.")
        }
        return nil
    }

    /// Only explicit client-authentication messages. A local failure to verify the server
    /// certificate or a generic handshake failure must retain its original diagnosis.
    static func clientCertificateError(_ text: String) -> PTError? {
        let lower = text.lowercased()
        if text.contains(repeatedClientCertificate) || lower.contains("client certificate missing or incorrect") {
            return .signInUnusable("The server did not accept client authentication. Check the certificate and its issuer.")
        }
        if [
            noClientCertificate.lowercased(), "fatal alert: certificate is required",
            "client certificate required", "client certificate is required", "requires a client certificate",
            "alert certificate required", "alert 'certificate is required'", "no client certificate provided",
            // ocserv's answer to the first form, once it has the user name (it only asks for a certificate in TLS).
            "got http response: http/1.1 401 no certificate"
        ]
        .contains(where: lower.contains) {
            return .signInUnusable("The server requested a client certificate. Check the certificate configured for this profile.")
        }
        if [
            "fatal alert: certificate is bad", "fatal alert: ca is unknown",
            "client certificate rejected", "client certificate authentication failed", "invalid client certificate",
            "alert bad certificate", "alert certificate expired", "alert certificate revoked", "alert unknown ca",
            "alert 'certificate is bad'", "alert 'certificate has expired'", "alert 'certificate has been revoked'"
        ]
        .contains(where: lower.contains) {
            return .signInUnusable("The server refused the client certificate. Check its validity and issuer.")
        }
        return nil
    }
}
