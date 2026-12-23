import Foundation
import PassTunnelKit
import PassTunnelVPNConfig

/// Why a connect failed, typed: `ConnectionManager.failures`, the `failure` object of `status --json`, of a
/// failed `connect --json` (`ErrorReport`) and of the MCP tools. Worked out from the error and, once the
/// VPN tool ran, from its log (`VPNLog.verdict`), the same way for OpenVPN and openfortivpn on the Mac and
/// on Linux.
public struct ConnectionFailure: Codable, Equatable, Sendable {
    public enum Kind: String, Codable, CaseIterable, Sendable {
        /// The server refused the sign-in (OpenVPN `AUTH_FAILED`, openfortivpn "Could not authenticate").
        /// Never retried: retrying could lock the account.
        case authRejected = "auth_rejected"
        /// The server's name could not be resolved (with `lastKnownAddress`, its last known address failed too; with
        /// `credentialsSent`, a name the sign-in was sent on to could not be found, `PTError.hostNotFoundAfterSignIn`).
        case hostNotFound = "host_not_found"
        /// The server did not answer: connection refused or timed out, no route, no TLS answer in time.
        case unreachable
        /// The configuration, a key or the server's certificate was refused, or something the profile
        /// needs is missing (password, TOTP secret, configuration file, server address).
        case configuration
        /// The tunnel came up, but its network setup failed (DNS, the routes that take all traffic).
        case setup
        /// The server took the sign-in but the tunnel did not come up in time.
        case timeout
        /// Stopped before it finished (a disconnect, Ctrl-C, a cancelled confirmation).
        case cancelled
        /// The VPN tool did not start on this version of macOS: dyld stopped it before it ran, for a
        /// symbol or library this macOS lacks ("Symbol not found: _strchrnul"), or, for Cisco AnyConnect,
        /// PassTunnel did not start it because this macOS is older than it needs (15.4). Nothing was sent.
        case toolUnsupported = "tool_unsupported"
        /// The server requires a host scan (Cisco AnyConnect's Cisco Secure Desktop), which PassTunnel never
        /// runs. Nothing was sent.
        case hostScanRequired = "host_scan_required"
        /// Palo Alto GlobalProtect: the portal or the gateway signs in with single sign-on (SAML), which PassTunnel
        /// does not support (`PTError.ssoRequired`). At the portal nothing was sent; at a gateway behind a password
        /// portal the portal's sign-in was (`credentialsSent`).
        case ssoRequired = "sso_required"
        /// Anything else (the helper refused, the tool exited without a reason PassTunnel knows).
        case failed
    }

    public var kind: Kind
    public var at: Date
    /// authRejected: what the server answered ("AUTH_FAILED,Invalid OTP"), when it said anything.
    public var reply: String?
    /// The tool's own words for a network or configuration failure ("Connection refused").
    public var reason: String?
    /// configuration, Cisco AnyConnect: the key of the server whose certificate openconnect did not trust, as
    /// openconnect's hint gives it (`pin-sha256:…`), for a front end to offer trusting it (`server_cert`).
    public var serverCert: String?
    /// configuration, Palo Alto GlobalProtect, `PTError.invalidField("gateway")`: the portal lists more than one
    /// gateway and the profile names none of them (or none it lists). The portal's labels as openconnect listed them,
    /// in its order, for a front end to offer as the profile's `gateway` (`VPNLog.globalProtectGateways`: each
    /// printable ASCII of 1–64 bytes, at most 32, read from the redacted log); nil when they could not be read that
    /// way (the log has them).
    public var gateways: [String]?
    /// What Core knows about a `configuration` failure beyond its kind, typed where it classified it (the GlobalProtect
    /// sign-in, `GlobalProtectSignIn`), for the app's status and card. Not part of the JSON (`CodingKeys`): `status
    /// --json` and the MCP tools report the kind, `reason` and `gateways` as before.
    public var detail: Detail?

    /// See `detail`.
    public enum Detail: String, Equatable, Sendable {
        /// Palo Alto GlobalProtect: the portal lists more than one gateway and the profile names none of them
        /// (`PTError.invalidField("gateway")` from the sign-in, `gateways` when the labels could be read).
        case gatewayRequired = "gateway_required"
        /// Palo Alto GlobalProtect: the server is neither a portal nor a gateway (`PTError.invalidField("host")` from the
        /// sign-in; `reason` is `VPNLog.notGlobalProtectServer`, in the user's language).
        case notGlobalProtectServer = "not_globalprotect_server"
    }

    /// hostNotFound: the name was not found, so the server's last known address was tried, and how that ended with
    /// nothing sent (`PTError.knownAddressFailed`); `reason` is then that try's.
    public var lastKnownAddress: KnownAddressTry?

    /// hostNotFound: a VPN's DNS left on the network service the Mac uses when the connect failed
    /// (`DNSLeftBehind.current`), the likely reason no name could be found; with `lastKnownAddress` too, the likely
    /// reason the name failed and the address was tried at all.
    public var dnsLeftBehind: DNSLeftBehind?

    /// unreachable, failed: a host route to the server an earlier session left behind through a router of a network the
    /// Mac is no longer on, which the helper could not remove before the try (`ServerRouteLeftBehind`, #325): the reason
    /// nothing reached the server.
    public var serverRouteLeftBehind: ServerRouteLeftBehind?

    /// The JSON keys: every stored property but `detail`.
    enum CodingKeys: String, CodingKey {
        case kind, at, reply, reason, serverCert, gateways, credentialsSent, codeSent, codeSecondsLeft, tries, clock, lastKnownAddress,
            dnsLeftBehind, serverRouteLeftBehind
    }

    /// The connect failed on this Mac before anything was sent, not at the server (#325): the tool's reason is a local
    /// socket error (`PTError.isLocalConnectError`: "Can't assign requested address"). A name not found whose last known
    /// address was tried (`lastKnownAddress`): the same of that try. A route left behind alone never makes a failure
    /// local: a network error can be the server's network's.
    public var isLocal: Bool {
        guard kind == .unreachable || kind == .failed || (kind == .hostNotFound && lastKnownAddress != nil) else { return false }
        return reason.map(PTError.isLocalConnectError) ?? false
    }
    /// The credentials reached the server, or may have (`VPNLog.credentialsSent`): it answered OpenVPN and its
    /// certificate was not refused, openfortivpn was "Connected to gateway", or it answered the sign-in.
    public var credentialsSent: Bool
    /// A one-time code went to the server with them (so its period is used up).
    public var codeSent: Bool
    /// That code's seconds left when it was handed to the VPN tool ("Sent with 22 s left").
    public var codeSecondsLeft: Int?
    /// unreachable: how many tries the log shows.
    public var tries: Int?
    /// authRejected: how far this computer's clock was off, when it was measured after the rejection
    /// (the FortiGate gateway's time, `ConnectionManager.checkGatewayClock`) or on request since
    /// (`ConnectionManager.checkClock`).
    public var clock: ClockOffset?

    public init(
        kind: Kind, at: Date, reply: String? = nil, reason: String? = nil, credentialsSent: Bool = false,
        codeSent: Bool = false, codeSecondsLeft: Int? = nil, tries: Int? = nil
    ) {
        self.kind = kind
        self.at = at
        self.reply = reply
        self.reason = reason
        self.credentialsSent = credentialsSent
        self.codeSent = codeSent
        self.codeSecondsLeft = codeSecondsLeft
        self.tries = tries
    }

    /// What was handed to the VPN tool before the attempt failed.
    public struct Handed: Equatable, Sendable {
        /// A one-time code was among it.
        public var code: Bool
        /// The code's seconds left then (TOTP).
        public var codeSecondsLeft: Int?

        public init(code: Bool, codeSecondsLeft: Int? = nil) {
            self.code = code
            self.codeSecondsLeft = codeSecondsLeft
        }
    }

    /// Why `error` ended a connect. `log`: the VPN tool's log when the attempt got as far as starting it
    /// (nil before, when the log would be an older session's); `handed`: what the tool was given.
    /// `credentialsSent`: whether the sign-in left this computer, when the caller knows it better than the log
    /// does (Cisco AnyConnect's sign-in run, `VPNLog.OpenConnectSignIn`).
    public static func of(
        _ error: Error, log: String?, handed: Handed?, at: Date, credentialsSent: Bool? = nil
    ) -> ConnectionFailure {
        let sent = credentialsSent ?? log.map(VPNLog.credentialsSent) ?? false
        var f = ConnectionFailure(kind: .failed, at: at, credentialsSent: sent)
        let verdict = log.flatMap(VPNLog.verdict)
        if let verdict {
            f.reason = verdict.reason
            if verdict.kind == .unreachable, let log { f.tries = VPNLog.tries(log) }
        }
        // The connection failed on this computer (#325): told as such, whatever `verdict` (and so the retries) says.
        if let local = log.flatMap({ VPNLog.localReason($0) }) { f.reason = local }
        switch error {
        case let failure as ClientIdentity.Failure:
            f.kind = .configuration
            f.reason = failure.description
        case PTError.authFailed:
            f.kind = .authRejected
            f.reason = nil
            f.reply = log.flatMap(VPNLog.authFailureReply)
            f.credentialsSent = true
        case PTError.serverUnreachable(_, let reason, _):
            f.kind = .unreachable
            f.reason = reason
            f.tries = f.tries ?? log.map(VPNLog.tries)
        case PTError.hostNotFound:
            f.kind = .hostNotFound
        case let PTError.knownAddressFailed(_, tried, _):
            // The root cause stays the failure's kind: the name; the try at the address is the detail.
            f.kind = .hostNotFound
            f.reason = tried.reason.isEmpty ? nil : tried.reason
            f.credentialsSent = false
            f.lastKnownAddress = tried
            f.tries = nil
        case PTError.hostNotFoundAfterSignIn:
            f.kind = .hostNotFound
            f.reason = nil
            f.credentialsSent = true
        case PTError.setupFailed(let reason, _):
            f.kind = .setup
            f.reason = reason
            f.credentialsSent = true
        case PTError.connectTimeout:
            f.kind = sent ? .timeout : verdict?.kind ?? .timeout
        case PTError.connectFailed:
            f.kind = verdict?.kind ?? .failed
        case PTError.toolUnsupported(let reason, _):
            f.kind = .toolUnsupported
            f.reason = reason
        case PTError.anyConnectRequiresMacOS(let version), PTError.globalProtectRequiresMacOS(let version):
            f.kind = .toolUnsupported
            f.reason = "requires macOS \(version) or later"
        case PTError.hostScanRequired:
            f.kind = .hostScanRequired
            f.reason = nil
        case PTError.serverCertificateRejected(let reason, let pin, _):
            f.kind = .configuration
            f.reason = reason
            f.serverCert = pin
        case PTError.gatewayCertificateRejected(_, let reason, let pin, _):
            f.kind = .configuration
            f.reason = reason
            f.serverCert = pin
            f.credentialsSent = true
        case PTError.ssoRequired:
            f.kind = .ssoRequired
            f.reason = nil
        case PTError.signInNeedsMoreAnswers:
            f.kind = .configuration
            f.reason = nil
        case PTError.signInUnusable(let reason):
            f.kind = .failed
            f.reason = reason
        case PTError.connectCancelled, PTError.userConfirmationCancelled, is CancellationError:
            f.kind = .cancelled
        case PTError.missingConfig, PTError.missingHost, PTError.missingPassword, PTError.missingTOTPSecret,
            PTError.missingCredential, PTError.invalidField, PTError.usernameTooLong, PTError.invalidSecret,
            PTError.invalidFile, PTError.ovpnNotAllowed, PTError.ovpnReferencedFile, PTError.protectedSecretUnreadable,
            PTError.anyConnectToolUnavailable, PTError.globalProtectToolUnavailable, is ProtectionKeyUnusable:
            f.kind = .configuration
        default:
            f.kind = .failed
        }
        if f.kind == .authRejected { f.tries = nil }
        if f.kind != .unreachable { f.tries = nil }
        f.codeSent = f.credentialsSent && handed?.code == true
        f.codeSecondsLeft = f.codeSent ? handed?.codeSecondsLeft : nil
        return f
    }

    /// The facts behind it, worded for the CLI ("The code was sent with 22 s left."); nil when there
    /// is nothing to add to the error's message.
    public var details: String? {
        var parts: [String] = []
        switch kind {
        case .authRejected:
            if let reply, !reply.isEmpty { parts.append(String(localized: "The server answered: \(reply).")) }
            if codeSent, let left = codeSecondsLeft { parts.append(String(localized: "The code was sent with \(left) s left.")) }
            if let clock { parts.append(clock.sentence) }
            parts.append(String(localized: "Not retried, to avoid a lockout."))
        case .unreachable, .hostNotFound:
            if isLocal {
                #if os(Linux)
                parts.append(String(localized: "The connection failed on this computer before anything was sent; the server was not asked."))
                #else
                parts.append(String(localized: "The connection failed on this Mac before anything was sent; the server was not asked."))
                #endif
            } else if let tries, tries > 1 {
                parts.append(String(localized: "No answer after \(tries) tries."))
            }
            if let serverRouteLeftBehind { parts.append(serverRouteLeftBehind.sentence) }
            if let dnsLeftBehind { parts.append(dnsLeftBehind.sentence) }
        case .failed:
            if let serverRouteLeftBehind { parts.append(serverRouteLeftBehind.sentence) }
            if !credentialsSent { parts.append(String(localized: "Your sign-in was not sent.")) }
        case .ssoRequired:
            if !credentialsSent { parts.append(String(localized: "Your sign-in was not sent.")) }
        case .configuration, .setup, .timeout, .cancelled, .toolUnsupported, .hostScanRequired:
            break
        }
        return parts.isEmpty ? nil : parts.joined(separator: " ")
    }
}
