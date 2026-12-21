import Foundation
import PassTunnelKit
import PassTunnelShared
import PassTunnelVPNConfig

#if canImport(Combine)
import Combine
#endif
#if canImport(CryptoKit)
import CryptoKit
#else
import Crypto  // swift-crypto: the same API, outside Apple platforms
#endif
#if canImport(AppKit)
import AppKit
#endif
#if os(macOS)
import Darwin
#endif

// MARK: - Public types

public enum ConnectionState: Equatable, Sendable {
    case disconnected
    case connecting(String)  // localized phase, e.g. "Signing in…"
    case connected(ip: String, since: Date?)

    public var isConnected: Bool { if case .connected = self { return true }; return false }
    public var isConnecting: Bool { if case .connecting = self { return true }; return false }
    /// Connected or on the way there.
    public var isActive: Bool { self != .disconnected }
}

/// Result of the periodic reachability probe of `Profile.healthHost` while connected.
public enum HealthState: Equatable, Sendable {
    case unknown  // not probed yet, or one failure so far
    case reachable(ms: Int)
    case unreachable  // consecutive failures: "connected but unreachable"
}

/// A pending automatic reconnect after a drop.
public struct ReconnectInfo: Equatable, Sendable {
    public var attempt: Int  // 1-based
    public var maxAttempts: Int
    public var at: Date  // when the attempt starts

    public init(attempt: Int, maxAttempts: Int, at: Date) {
        self.attempt = attempt
        self.maxAttempts = maxAttempts
        self.at = at
    }
}

/// Tries of a server that did not answer (`ConnectionManager.unreachableRetries`): after a connect or a
/// reconnect ended `unreachable`, the manager tries again every `Timing.unreachableRetryDelay` seconds.
public struct UnreachableRetry: Codable, Equatable, Sendable {
    /// Tries that found the server unreachable, since the first one or since the network last changed.
    public var tries: Int
    public var maxTries: Int
    /// When the next try starts; nil while one runs, and while the computer is offline.
    public var nextTryAt: Date?
    /// Offline: the next try starts once the network is back.
    public var waitingForNetwork: Bool
    /// When the first try failed, and the last one.
    public var firstFailedAt: Date
    public var lastFailedAt: Date

    public init(
        tries: Int, maxTries: Int, nextTryAt: Date? = nil, waitingForNetwork: Bool = false, firstFailedAt: Date,
        lastFailedAt: Date
    ) {
        self.tries = tries
        self.maxTries = maxTries
        self.nextTryAt = nextTryAt
        self.waitingForNetwork = waitingForNetwork
        self.firstFailedAt = firstFailedAt
        self.lastFailedAt = lastFailedAt
    }
}

/// Things worth telling the user about. The manager never posts notifications itself; the app maps
/// these to user notifications according to `Preferences`.
public enum ConnectionEvent: Equatable, Sendable {
    case dropped(profileID: String, willReconnect: Bool)
    case reconnected(profileID: String)
    case reconnectFailed(profileID: String, reason: String)
    case unreachable(profileID: String)
    case reachableAgain(profileID: String)
    case sessionEnding(profileID: String, minutes: Int)
    /// Dropped while the Mac was asleep and would be reconnected, but the profile requires a
    /// confirmation to connect: the user is asked to reconnect instead of being prompted out of the blue.
    case droppedWhileAsleep(profileID: String)
    /// Would be reconnected (after a drop or for an outage), but the profile's server settings changed
    /// after the user confirmed the session: not reconnected; the user connects (and confirms) again.
    /// `stillConnected`: found by the health check, so the old tunnel is still up (not responding).
    case destinationChanged(profileID: String, stillConnected: Bool = false)

    public var profileID: String {
        switch self {
        case .dropped(let id, _), .reconnected(let id), .reconnectFailed(let id, _), .unreachable(let id),
            .reachableAgain(let id), .sessionEnding(let id, _), .droppedWhileAsleep(let id),
            .destinationChanged(let id, _):
            return id
        }
    }
}

/// Where a profile sends its credentials, as one fingerprint: SHA-256 over the type and, for OpenVPN,
/// the exact bytes of config.ovpn (servers, CA, proxies, everything the helper runs); for FortiGate,
/// host, port and trusted certificate; for Cisco AnyConnect, host, port, user group and server pin
/// (the group name is not a destination: it is matched against the server's list); for Palo Alto
/// GlobalProtect, host, port, `skip_portal` and both pins (the gateway is the portal's to offer, and the
/// fingerprint binds the portal, never the gateway it names). Secrets the user confirmed are bound to the fingerprint the
/// profile had then (`SecretVault`, session secrets) and are not sent anywhere else. The helper reads
/// config.ovpn again later, so the start request carries `configSHA256` of the bytes fingerprinted
/// here and the helper refuses any other file.
public struct ProfileDestination: Equatable, Sendable {
    public var fingerprint: String
    /// The server for prompts and messages (OpenVPN: the first `remote`, with "+N more" when there are
    /// several: `OVPNAnalyzer.serverDescription`); may be empty.
    public var host: String
    /// Hex SHA-256 of the config.ovpn read for `fingerprint` (OpenVPN; nil when it could not be read).
    public var configSHA256: String?

    public init(fingerprint: String, host: String, configSHA256: String? = nil) {
        self.fingerprint = fingerprint
        self.host = host
        self.configSHA256 = configSHA256
    }

    public static func of(_ p: Profile, store: ProfileStore) -> ProfileDestination {
        var hash = SHA256()
        func field(_ text: String) {
            hash.update(data: Data(text.utf8))
            hash.update(data: Data([0]))
        }
        field("passtunnel-destination-1")
        field(p.type.rawValue)
        if let revision = p.clientIdentity { field(revision.uuidString) }
        let host: String
        var configSHA256: String?
        switch p.type {
        case .openvpn:
            if let data = try? FileIO.read(store.ovpnURL(p.id), maxSize: ProfileStore.maxOVPNSize) {
                field("config")
                hash.update(data: data)
                host = OVPNAnalyzer.serverDescription(String(decoding: data, as: UTF8.self))
                configSHA256 = HelperCore.sha256Hex(data)
            } else {
                field("no-config")
                host = ""
            }
        case .forti:
            host = p.host.trimmingCharacters(in: .whitespacesAndNewlines)
            field(host.lowercased())
            field(String(p.port))
            // As the editor saves it ("AB:CD:…" → "abcd…"), so its reformatting changes nothing.
            let cert = p.trustedCert.trimmingCharacters(in: .whitespacesAndNewlines)
            field(TLSFingerprint.normalize(cert) ?? cert.lowercased())
        case .anyconnect:
            host = p.host.trimmingCharacters(in: .whitespacesAndNewlines)
            field(host.lowercased())
            field(String(p.port))
            field(p.usergroup)
            // Stored normalized; a hand-edited file's spelling must not move the binding either.
            field(OpenConnectPin.normalize(p.serverCert) ?? p.serverCert.trimmingCharacters(in: .whitespacesAndNewlines))
        case .globalprotect:
            host = p.host.trimmingCharacters(in: .whitespacesAndNewlines)
            field(host.lowercased())
            field(String(p.port))
            field(String(p.skipPortal))
            field(OpenConnectPin.normalize(p.serverCert) ?? p.serverCert.trimmingCharacters(in: .whitespacesAndNewlines))
            field(
                OpenConnectPin.normalize(p.gatewayServerCert) ?? p.gatewayServerCert.trimmingCharacters(in: .whitespacesAndNewlines))
        case .code:
            host = ""  // no server: never connected (`checkConnectable`)
        }
        return ProfileDestination(
            fingerprint: hash.finalize().map { String(format: "%02x", $0) }.joined(), host: host,
            configSHA256: configSHA256)
    }
}

extension VPNType {
    /// The types this version connects (every type since #231). Whether this system can connect one is
    /// `ConnectionManager.connectRefusal`: Cisco AnyConnect and Palo Alto GlobalProtect need macOS 15.4, and Palo Alto
    /// GlobalProtect is refused on Linux until `passtunneld` runs it (#234). The front ends offer a type to create once
    /// they edit it: the app's type lists leave Palo Alto GlobalProtect out until its editor has the type's fields
    /// (#233). A code-only profile (`code`) is no VPN and never connects (`ConnectionManager.checkConnectable`).
    public static let connectable = allCases.filter { !$0.isCodeOnly }

    public var isConnectable: Bool { Self.connectable.contains(self) }
}

/// An automatic reconnect found the profile's server settings changed since the user confirmed the
/// session: its secrets are not sent to the new destination without a new confirmation.
public struct DestinationChangedError: Error, Equatable, LocalizedError {
    public var host: String

    public init(host: String) { self.host = host }

    public var errorDescription: String? {
        String(
            localized:
                "The server settings of this profile changed after you confirmed the connection. Connect it again yourself to confirm the new server."
        )
    }
}

/// The helper calls the manager needs; `HelperClient` in production, a fake in tests.
public protocol HelperClienting: AnyObject {
    func perform(_ request: HelperRequest, timeout: TimeInterval?) async throws -> HelperResponse
    /// Throws `HelperClientError.versionMismatch` / `.buildMismatch` unless the running helper speaks our
    /// protocol and is the build shipped with this app.
    func ensureCompatible() async throws
}

public extension HelperClienting {
    func ensureCompatible() async throws {}
}

#if os(macOS)
extension HelperClient: HelperClienting {}
#endif

/// Reads OpenVPN's state from its management socket.
public protocol ManagementQuerying {
    func state(socketPath: String, timeout: TimeInterval) async throws -> ManagementState
    /// True when this querier holds the management interface open (other processes then cannot query
    /// it), so the manager shares the state it reads through a snapshot file.
    var sharesState: Bool { get }
    /// The connection to `socketPath` is no longer needed.
    func release(socketPath: String)
    /// Sends one management command. The app's querier uses the connection it holds (OpenVPN serves one
    /// client at a time); the default opens a one-shot connection and returns the reply.
    func send(_ command: String, socketPath: String, timeout: TimeInterval) async throws -> String
    /// How this querier's connections answer OpenVPN's `>REMOTE:` question (`OpenVPNRemoteAnswer`, #298); the
    /// manager sets it. Every client of a run started with `--management-query-remote` must answer, or OpenVPN
    /// waits until the connect's time limit; a querier that keeps no answer (the default) never does.
    var remoteAnswer: OpenVPNRemoteAnswer? { get set }
}

public extension ManagementQuerying {
    var sharesState: Bool { false }
    func release(socketPath: String) {}

    func send(_ command: String, socketPath: String, timeout: TimeInterval) async throws -> String {
        try await ManagementSocket.sendOneShot(command, socketPath: socketPath, timeout: timeout, remoteAnswer: remoteAnswer)
    }

    var remoteAnswer: OpenVPNRemoteAnswer? {
        get { nil }
        set {}
    }
}

extension ManagementSocket {
    /// `command` on a background queue (its I/O is blocking).
    static func sendOneShot(
        _ command: String, socketPath: String, timeout: TimeInterval, remoteAnswer: OpenVPNRemoteAnswer? = nil
    ) async throws -> String {
        try await withCheckedThrowingContinuation { cont in
            DispatchQueue.global(qos: .userInitiated).async {
                var socket = ManagementSocket(path: socketPath)
                socket.answering(remoteAnswer)
                cont.resume(with: Result { try socket.command(command, timeout: timeout) })
            }
        }
    }

    /// Answers `>REMOTE:` on this socket with `answer` (`remoteAnswer`).
    mutating func answering(_ answer: OpenVPNRemoteAnswer?) {
        guard let answer else { return }
        let path = self.path
        remoteAnswer = { answer.command(for: $0, socketPath: path) }
    }
}

#if DEBUG
/// `passtunnel debug drop ID` (debug builds only): a test hook that makes a connected OpenVPN profile
/// drop as if the server had ended the session, so drop notifications and auto-reconnect can be tried
/// for real. The CLI posts `notification` (object: the profile ID) to a running app — distributed
/// notifications stay within the user's login session — which sends it over the management connection
/// it holds; without the app, the CLI sends it itself.
public enum DebugDrop {
    public static let notification = Notification.Name("com.furkanprlk.passtunnel.debugDrop")
    /// OpenVPN exits as on a fatal server-side error; not a user stop.
    public static let command = "signal SIGTERM"
}
#endif

/// `ManagementSocket` on a background queue (its I/O is blocking).
public struct SocketManagementQuerier: ManagementQuerying {
    public var remoteAnswer: OpenVPNRemoteAnswer?

    public init() {}

    public func state(socketPath: String, timeout: TimeInterval) async throws -> ManagementState {
        // The socket exists only while OpenVPN runs; don't spend retries waiting for it.
        guard FileManager.default.fileExists(atPath: socketPath) else {
            throw ManagementError.connectFailed(socketPath, ENOENT)
        }
        let answer = remoteAnswer
        return try await withCheckedThrowingContinuation { cont in
            DispatchQueue.global(qos: .userInitiated).async {
                var socket = ManagementSocket(path: socketPath)
                socket.answering(answer)
                socket.connectAttempts = 2
                socket.retryDelay = 0.1
                cont.resume(with: Result { try socket.state(timeout: timeout) })
            }
        }
    }
}

/// Time source for everything time-dependent (TOTP windows, timeouts, backoff), injectable for tests.
public protocol ConnectionClock: AnyObject {
    func now() -> Date
    /// Throws `CancellationError` when the task is cancelled.
    func sleep(_ seconds: TimeInterval) async throws
}

public final class SystemClock: ConnectionClock {
    public init() {}
    public func now() -> Date { Date() }
    public func sleep(_ seconds: TimeInterval) async throws {
        guard seconds > 0 else { return try Task.checkCancellation() }
        try await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
    }
}

// MARK: - ConnectionManager

/// Owns the connection state of every profile: polling, connect / disconnect, credential resolution,
/// drop detection, auto-reconnect, health checks, wake handling and session-limit timing.
@MainActor
public final class ConnectionManager: ObservableObject {
    public typealias HealthProbe = (String) async -> (ok: Bool, ms: Int)

    public struct Timing {
        public var pollInterval: TimeInterval = 3
        public var healthInterval: TimeInterval = 30
        public var openVPNTimeout: TimeInterval = 60
        public var fortiTimeout: TimeInterval = 120
        /// Cisco AnyConnect: the longest the user's sign-in run may take (`AnyConnectSignIn`), and then the
        /// tunnel run until the hook reports the network up (the helper stops it after `VPNHook.setupDeadline`).
        public var signInTimeout: TimeInterval = AnyConnectSignIn.defaultTimeout
        public var anyConnectTimeout: TimeInterval = 90
        public var connectCheckInterval: TimeInterval = 0.5
        public var processCheckInterval: TimeInterval = 2
        public var reconnectDelays: [TimeInterval] = [5, 15, 45]
        /// With `Preferences.waitForFreshCode`, a code with this many seconds or less left waits for the next one.
        public var freshCodeSeconds = TimeInterval(Preferences.freshCodeSeconds)
        public var wakeDelay: TimeInterval = 4
        public var healthFailuresForOutage = 2
        public var helperTimeout: TimeInterval = 15
        public var stopTimeout: TimeInterval = 20
        /// A server that did not answer is tried again after this long, at most `unreachableMaxTries`
        /// times; after the network path changes, after `networkSettleDelay`.
        public var unreachableRetryDelay: TimeInterval = 30
        public var unreachableMaxTries = 10
        public var networkSettleDelay: TimeInterval = 2
        public init() {}
    }

    /// Localized connecting phases shown in `ConnectionState.connecting`.
    public enum Phase {
        public static var preparing: String { String(localized: "Preparing…") }
        public static var waitingForCode: String { String(localized: "Waiting for a fresh code…") }
        public static var starting: String { String(localized: "Starting…") }
        public static var connecting: String { String(localized: "Connecting…") }
        public static var signingIn: String { String(localized: "Signing in…") }
        public static var configuring: String { String(localized: "Configuring…") }
        public static var reconnecting: String { String(localized: "Reconnecting…") }
    }

    /// Filters connecting phases for display so they only move forward: a session followed from
    /// another process is polled, and its phases can be seen out of order (Configuring… → Preparing…).
    /// Phases outside the usual order (Reconnecting…) are shown whenever they change.
    public struct PhaseProgress {
        static var order: [String] {
            [Phase.preparing, Phase.waitingForCode, Phase.starting, Phase.connecting, Phase.signingIn, Phase.configuring]
        }
        private var last = ""
        private var rank = -1

        public init() {}

        public mutating func shouldPrint(_ phase: String) -> Bool {
            guard phase != last else { return false }
            if let r = Self.order.firstIndex(of: phase) {
                guard r > rank else { return false }
                rank = r
            }
            last = phase
            return true
        }
    }

    static let userStoppedMarker = ".user-stopped"
    /// TOTP window whose code was last sent (`UsedOTPWindow`), shared by the app and the CLI.
    static let usedOTPFile = ".last-otp"

    /// Servers usually accept a TOTP code only once, so the window of the last code sent is kept
    /// per profile and the next connect within that window waits for a new code.
    struct UsedOTPWindow: Codable, Equatable {
        var counter: UInt64
        var period: Int
    }

    /// OpenVPN state shared through the profile directory by the process that holds the management
    /// interface open (the app), for processes that then find it busy (the CLI).
    static let sharedStateFile = ".mgmt-state"

    struct SharedState: Codable, Equatable {
        var pid: Int32  // the OpenVPN process the state belongs to
        var writer: Int32  // the process that wrote it; ignored once that is gone
        var name: String
        var localIP: String
        var since: Date
        var detail: String
        var remoteIP: String
        var localIPv6: String

        // Raw values survive JSONCoding's snake_case round trip ("local_ip" ↔ "localIp").
        enum CodingKeys: String, CodingKey {
            case pid, writer, name, since, detail
            case localIP = "localIp", remoteIP = "remoteIp", localIPv6 = "localIpv6"
        }

        init(pid: Int32, writer: Int32, _ s: ManagementState) {
            self.pid = pid
            self.writer = writer
            name = s.name
            localIP = s.localIP
            since = s.since
            detail = s.detail
            remoteIP = s.remoteIP
            localIPv6 = s.localIPv6
        }

        var state: ManagementState {
            ManagementState(
                name: name, localIP: localIP, since: since, detail: detail, remoteIP: remoteIP,
                localIPv6: localIPv6)
        }
    }

    @Published public private(set) var states: [String: ConnectionState] = [:]
    @Published public private(set) var lastError: [String: String] = [:]
    /// Log excerpt for the last error (tooltip / "Show log").
    @Published public private(set) var lastErrorLog: [String: String] = [:]
    /// Why the last connect failed, typed (also for a cancelled one, which leaves `lastError` empty).
    @Published public private(set) var failures: [String: ConnectionFailure] = [:]
    /// "Trust this server": the Cisco AnyConnect server whose certificate the last connect did not trust, and its
    /// key's pin (`serverTrustOffer`). Set and cleared with `failures`.
    var trustOffers: [String: ServerTrustOffer] = [:]
    /// Palo Alto GlobalProtect: the portal's gateways after a connect failed for want of one (`gatewayChoice`), and the
    /// gateway whose certificate it did not trust (`failedGateway`). Set and cleared with `failures`.
    var gatewayChoices: [String: GatewayChoice] = [:]
    var failedGateways: [String: String] = [:]
    @Published public private(set) var health: [String: HealthState] = [:]
    @Published public private(set) var reconnecting: [String: ReconnectInfo] = [:]
    /// Why the last helper `status` call failed (nil when it worked).
    @Published public private(set) var helperError: String?
    /// Connected, but part of the tunnel set-up failed (e.g. a route OpenVPN could not add).
    @Published public private(set) var warnings: [String: String] = [:]
    /// Profiles whose state could not be read from the management interface (another client holds
    /// it, OpenVPN serves one at a time) and comes from the last state written for the same OpenVPN
    /// process or from the log instead: shown as "(status unavailable)".
    @Published public private(set) var statusUnavailable: Set<String> = []
    /// While a connect waits for a fresh TOTP code: when that wait ends.
    @Published public private(set) var codeWaitUntil: [String: Date] = [:]
    /// The last clock measurement per profile in this process (`lastClock` also reads the other
    /// processes'): the FortiGate gateway's time, after it rejected a sign-in.
    @Published public private(set) var clockOffsets: [String: ClockOffset] = [:]
    /// The last check with the time server (`checkClock`, on request only).
    @Published public private(set) var timeServerClock: ClockOffset?
    /// Measures the clock (`ServerClock`); tests put in one that never goes to the network.
    public var serverClock: ClockChecking = ServerClock()
    private var clockChecks: [String: (seq: Int, task: Task<Void, Never>)] = [:]
    private var clockCheckSeq = 0
    /// Servers that did not answer and are tried again (`retriesUnreachable`); this process's only
    /// (`unreachableRetry(_:)` also reads another process's).
    @Published public private(set) var unreachableRetries: [String: UnreachableRetry] = [:]
    /// The network path as the system sees it, while the manager runs (`start`); `.unknown` before.
    @Published public private(set) var networkStatus = NetworkStatus.unknown

    /// Try a server that did not answer again (`UnreachableRetry`), after a connect of this manager
    /// (manual or at login) and after the automatic reconnects of a drop. The app turns it on; the CLI
    /// and the MCP server report the failure and leave the retrying to their caller.
    public var retriesUnreachable = false

    /// Handle a drop (a profile seen connected, then gone without a user stop): record `link_dropped`,
    /// send `dropped` and, for a profile that can, reconnect. The app and the CLI keep it on. The MCP
    /// server turns it off: a refresh there only shows the profile as disconnected and neither records
    /// the drop nor reconnects (the app does, when it runs), so a status call never starts a VPN. Off,
    /// the manager also keeps no secrets of a confirmed session: only an automatic reconnect uses them.
    public var handlesDrops = true

    public let events = PassthroughSubject<ConnectionEvent, Never>()
    /// Every activity event this manager records, as it is appended to the profile's `activity.jsonl`
    /// (`activity(_:)` reads the file, which also holds what other processes recorded).
    public let activity = PassthroughSubject<ActivityRecord, Never>()

    public let store: ProfileStore
    /// Protected secrets (`Profile.requireAuth`): decrypting them is the user's confirmation.
    public let vault: SecretVault
    public var timing: Timing
    private let helper: HelperClienting
    private let management: ManagementQuerying
    private let clock: ConnectionClock
    private let healthProbe: HealthProbe
    private let preferences: () -> Preferences
    private let routes: () -> [RoutingTable.Route]
    /// The routes through a tunnel interface (`RoutingTable.routes(onInterface:)`), read for a FortiGate
    /// tunnel when it is up; replaced in tests.
    var tunnelRoutes: (String) -> [RoutingTable.Route] = RoutingTable.routes(onInterface:)
    /// A VPN's DNS left on the Mac's network services (`DNSLeftBehind.current`), read when a server's name is not
    /// found; replaced in tests.
    var leftBehindDNS: () -> [DNSLeftBehind]? = DNSLeftBehind.current
    /// See `defaultHelperRunRoot`; tests set their own, in every build configuration.
    var helperRunRoot = ConnectionManager.defaultHelperRunRoot
    /// Routes known to lead nowhere, host routes and networks (`ServerRouteLeftBehind.current`, the routing table read
    /// only), looked at before each try; replaced in tests.
    /// The reads take at most the given seconds, off the caller (nil once they are over).
    var leftBehindRoutes: (TimeInterval) async -> [ServerRoute]? = { await ServerRouteLeftBehind.current(timeout: $0) }
    /// Looks up a server's name for `repairServerRoutes` and `diagnose`, for at most the given seconds, only when such a
    /// route is there; replaced in tests.
    var resolveServerName: (String, TimeInterval) async -> [IPAddress] = ConnectionManager.lookUp
    /// Whether `repairServerRoutes` asks the helper to remove routes (`removesRoutesHere`); replaced in tests, which check
    /// the Mac's way on Linux too.
    var removesRoutes = ConnectionManager.removesRoutesHere
    /// A monotonic clock in seconds for the budget of `repairServerRoutes`; replaced in tests.
    var routeRepairClock: () -> TimeInterval = { ProcessInfo.processInfo.systemUptime }
    /// The macOS this runs on, for the types that need a later one than the app (`connectRefusal`); nil on
    /// Linux. Replaced in tests, and by the `passtunnel` command's tests.
    public var systemVersion: OperatingSystemVersion? = ConnectionManager.currentMacOS
    /// Runs Cisco AnyConnect's sign-in (`AnyConnectSignIn`); a fake in tests, which never run openconnect.
    /// Killed at its deadline, then its standard error read to the end, so a sign-in stopped there makes no progress
    /// afterwards and the whole of what it did is known (`SystemToolRunner.TimeoutStop.kill`).
    var toolRunner: ToolRunning = SystemToolRunner(timeoutStop: .kill)
    /// Resolves one revision on a worker. The system certificate tool can block for seconds.
    var resolveIdentity: @Sendable (UUID, String?) throws -> ClientIdentity = { try ClientCertificate.resolve($0, stored: $1) }
    /// The openconnect the sign-in runs: the app bundle's (`AnyConnectSignIn.bundledTool`); nil outside one and
    /// on Linux, where `locateOpenConnect` finds the distribution's.
    var openConnectPath: String? = AnyConnectSignIn.bundledTool()
    /// Without `openConnectPath`: finds and checks the distribution's openconnect for the protocol's minimum, what it
    /// supports and the CA bundle (`AnyConnectSignIn.distributionTool`); replaced in tests.
    var locateOpenConnect: (OpenConnectProtocol, ToolRunning) throws -> AnyConnectSignIn.Tool = {
        try AnyConnectSignIn.distributionTool(for: $0, runner: $1)
    }
    /// Cisco AnyConnect sign-ins under way, which `disconnect` stops.
    private var signIns: [String: ToolCancellation] = [:]

    private var pollSeq = 0
    private var appliedSeq = 0
    private var busy: [String: Int] = [:]  // actions in flight per profile
    private var actionToken: [String: Int] = [:]  // bumped by disconnect: cancels a running connect
    private var userStopped: Set<String> = []
    private var sessionActive: Set<String> = []  // reached "connected" in the current session
    private var connectedAt: [String: Date] = [:]
    /// The tool process of each session as the helper reports it: a new one under a session this manager
    /// knew means another process stopped it and started another between two polls (`noteSessionProcess`).
    private var sessionPIDs: [String: Int32] = [:]
    private var mgmtSockets: [String: String] = [:]  // management socket per profile, as the helper reports it
    /// The network of each openconnect session, as the helper reports it from the hook's record.
    private var tunnelStates: [String: TunnelStatus] = [:]
    /// The tunnel interface `tunnelTraffic(for:)` found in the log (nil: none there), per profile, with the state it
    /// was looked up in: looked up again only when the state changes (a reconnect opens a new interface).
    private var trafficInterfaces: [String: (state: ConnectionState, name: String?)] = [:]
    private var sharedStates: [String: SharedState] = [:]  // last state written to the shared file per profile
    private var reconnectGen: [String: Int] = [:]
    private var reconnectTasks: [String: Task<Void, Never>] = [:]
    private var codeWaits: [String: Task<Void, Error>] = [:]  // waiting for a fresh code; disconnect cancels
    /// Decrypted protected secrets of a session the user confirmed, so an automatic reconnect after a
    /// drop needs no prompt. Dropped (overwritten, best effort) when the session ends for good, and
    /// when the profile's destination no longer is the one the session was confirmed for.
    private var sessionSecrets: [String: [SecretKind: [UInt8]]] = [:]
    /// `ProfileDestination.fingerprint` each entry of `sessionSecrets` belongs to.
    private var sessionDestinations: [String: String] = [:]
    /// Sessions whose secrets were dropped because the destination changed: not reconnected
    /// automatically (`destinationChanged`) until the user connects again.
    private var changedDestinations: Set<String> = []
    private var connectTasks: [String: Task<Void, Error>] = [:]  // connects started through `connect`
    private var healthFailures: [String: Int] = [:]
    private var outage: Set<String> = []
    private var forcedReconnectDone: Set<String> = []
    private var sessionWarned: [String: Date] = [:]  // session start that was already warned about
    private var connectedBeforeSleep: Set<String> = []
    private var sleeping = false
    private var loops: [Task<Void, Never>] = []
    private var observers: [NSObjectProtocol] = []
    private let network: NetworkPathWatching
    private var retryGen: [String: Int] = [:]
    private var retryWaits: [String: Task<Void, Never>] = [:]  // the wait before the next try
    private var retryRunning: Set<String> = []  // a try is under way
    private var retryAfterDrop: Set<String> = []  // the retries continue a drop's reconnects
    private var retryNetworkChanged: Set<String> = []  // the path changed while a try ran
    public private(set) var isRunning = false

    public init(
        store: ProfileStore = ProfileStore(),
        helper: HelperClienting = ConnectionManager.defaultHelper,
        management: ManagementQuerying = SocketManagementQuerier(),
        clock: ConnectionClock = SystemClock(),
        healthProbe: @escaping HealthProbe = ConnectionManager.defaultHealthProbe,
        preferences: @escaping () -> Preferences = { Preferences.load() },
        routes: @escaping () -> [RoutingTable.Route] = RoutingTable.trafficRoutes,
        timing: Timing = Timing(),
        vault: SecretVault? = nil,
        authenticator: UserAuthenticator? = nil,
        network: NetworkPathWatching? = nil
    ) {
        self.store = store
        self.helper = helper
        var management = management
        // Whichever process OpenVPN asks, the answer comes from the profile's files (`OpenVPNRemoteAnswer`).
        if management.remoteAnswer == nil { management.remoteAnswer = OpenVPNRemoteAnswer(store: store) }
        self.management = management
        self.clock = clock
        self.healthProbe = healthProbe
        self.preferences = preferences
        self.routes = routes
        self.timing = timing
        self.network = network ?? NetworkPath()
        self.vault =
            vault
            ?? SecretVault(
                authenticator: authenticator ?? PlatformAuthenticator(),
                now: { [clock] in clock.now() },
                reuseWindow: { preferences().authReuseInterval },
                destination: { [store] in ProfileDestination.of($0, store: store) })
    }

    /// The helper a manager uses unless it is given one: the privileged helper (XPC) on the Mac,
    /// passtunneld through its unix socket on Linux (docs/LINUX.md).
    nonisolated public static var defaultHelper: HelperClienting {
        #if os(macOS)
        HelperClient.shared
        #else
        UnixSocketHelperClient.shared
        #endif
    }

    nonisolated public static func defaultHealthProbe(_ host: String) async -> (ok: Bool, ms: Int) {
        await withCheckedContinuation { cont in
            DispatchQueue.global(qos: .utility).async { cont.resume(returning: HealthCheck.check(host)) }
        }
    }

    public func state(_ id: String) -> ConnectionState { states[id] ?? .disconnected }

    // MARK: lifecycle

    /// Starts polling, health checks and sleep/wake observation (the app calls this once).
    public func start() {
        guard !isRunning else { return }
        isRunning = true
        DispatchQueue.global(qos: .utility).async { PrivateToolFiles.sweep() }
        network.start { [weak self] in self?.networkChanged($0) }
        loops.append(
            Task { [weak self] in
                while !Task.isCancelled {
                    guard let self else { return }
                    if !self.sleeping { await self.refresh() }
                    do { try await self.clock.sleep(self.timing.pollInterval) } catch { return }
                }
            })
        loops.append(
            Task { [weak self] in
                while !Task.isCancelled {
                    guard let self else { return }
                    do { try await self.clock.sleep(self.timing.healthInterval) } catch { return }
                    if !self.sleeping { await self.runHealthChecks() }
                }
            })
        #if canImport(AppKit)
        let nc = NSWorkspace.shared.notificationCenter
        observers.append(
            nc.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { [weak self] _ in
                Task { @MainActor in self?.handleWillSleep() }
            })
        observers.append(
            nc.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
                Task { @MainActor in await self?.handleDidWake() }
            })
        #endif
    }

    public func stop() {
        isRunning = false
        loops.forEach { $0.cancel() }
        loops.removeAll()
        #if canImport(AppKit)
        observers.forEach { NSWorkspace.shared.notificationCenter.removeObserver($0) }
        #endif
        observers.removeAll()
        network.stop()
        for id in Set(reconnectTasks.keys).union(unreachableRetries.keys) { cancelReconnect(id) }
    }

    // MARK: polling

    /// Reads the state of every profile once and applies it unless a newer poll or an action
    /// happened meanwhile.
    public func refresh() async {
        await refresh(wakeIDs: [])
    }

    private func refresh(wakeIDs: Set<String>) async {
        vault.prune()
        pollSeq += 1
        let seq = pollSeq
        let profiles = store.list()
        revalidateDestinations(profiles)

        var running: [String: Int32]?
        do {
            let r = try await helper.perform(.status, timeout: timing.helperTimeout)
            if r.ok {
                running = r.running ?? [:]
                mgmtSockets = r.mgmtSockets ?? [:]
                tunnelStates = r.tunnels ?? [:]
                helperError = nil
            } else {
                helperError = r.error ?? ""
            }
        } catch {
            helperError = error.localizedDescription
        }

        var observed: [String: ConnectionState] = [:]
        var unverified: Set<String> = []
        for p in profiles where !isBusy(p.id) {
            let o = await observe(p, running: running)
            observed[p.id] = o.state
            if o.unverified { unverified.insert(p.id) }
        }
        guard seq > appliedSeq else { return }  // stale: a newer poll or an action got in first
        appliedSeq = seq
        let unavailable = statusUnavailable.filter { observed[$0] == nil }.union(unverified)
        if unavailable != statusUnavailable { statusUnavailable = unavailable }

        let ids = Set(profiles.map(\.id))
        for id in states.keys where !ids.contains(id) { forget(id) }
        for p in profiles {
            guard let new = observed[p.id], !isBusy(p.id) else { continue }
            if let pid = running?[p.id] { noteSessionProcess(p.id, pid) }
            apply(new, to: p, immediateReconnect: wakeIDs.contains(p.id))
        }
        // Stopped by a disconnect in another process (app ↔ CLI): a pending reconnect and the retries end, and
        // the secrets kept for them go too. An attempt under way sees the stop itself.
        let pending = Set(unreachableRetries.keys).union(reconnectTasks.keys)
        for id in pending where !retryRunning.contains(id) && !isBusy(id) && hasUserStoppedMarker(id) {
            cancelReconnect(id)
            endSessionSecrets(id)
        }
    }

    private func observe(_ p: Profile, running: [String: Int32]?) async -> (state: ConnectionState, unverified: Bool) {
        let isRunning = running?[p.id] != nil
        switch p.type {
        case .openvpn:
            if running != nil && !isRunning {
                stopSharing(p.id)
                return (.disconnected, false)
            }
            let socket = mgmtSockets[p.id] ?? socketPath(p.id)
            if let s = await managementState(p.id, socketPath: socket, pid: running?[p.id]) {
                return (Self.map(s.state), s.unverified)
            }
            return (isRunning ? .connecting(Phase.starting) : .disconnected, false)
        case .forti:
            guard isRunning else { return (.disconnected, false) }
            let log = VPNLog.read(store.logURL(p.id))
            guard fortiIsConnected(p, log: log) else { return (.connecting(Phase.connecting), false) }
            return (.connected(ip: VPNLog.fortiAddress(log) ?? "", since: connectedAt[p.id] ?? logCreated(p.id)), false)
        case .anyconnect, .globalprotect:
            // Connected once the helper reports the network up from the hook's root-owned record, never from
            // the log, part of which the server writes. The address shown is the log's, for that interface.
            guard isRunning else { return (.disconnected, false) }
            let tunnel = tunnelStates[p.id]
            if tunnel?.state == .unknown, case .connected = state(p.id) { return (state(p.id), false) }
            guard let tunnel, tunnel.isUp else { return (.connecting(Phase.configuring), false) }
            let ip = VPNLog.openConnectAddress(VPNLog.read(store.logURL(p.id)), interface: tunnel.interface)
            return (.connected(ip: ip, since: connectedAt[p.id] ?? logCreated(p.id)), false)
        case .code:
            return (.disconnected, false)  // never connected
        }
    }

    private func logCreated(_ id: String) -> Date? {
        (try? FileManager.default.attributesOfItem(atPath: store.logURL(id).path))?[.creationDate] as? Date
    }

    /// OpenVPN's state from its management socket, or, while another process holds the interface (the
    /// app keeps a connection open), the state that process shares for the same OpenVPN `pid`.
    /// When the interface cannot be read and no live process shares the state (e.g. a client other
    /// than the app holds it, or the app that wrote the state has quit), the helper still runs
    /// OpenVPN: the last state written for that process, else the log's, marked `unverified`, rather
    /// than "Starting…" for a tunnel that is up. The app reopens the interface on every poll, so it
    /// takes it over as soon as it is free.
    private func managementState(
        _ id: String, socketPath: String,
        pid: Int32?
    ) async -> (state: ManagementState, unverified: Bool)? {
        // A live holder keeps the interface busy anyway: don't wait for the busy timeout.
        if !management.sharesState, let pid, let shared = sharedState(id, pid: pid) { return (shared, false) }
        do {
            let s = try await management.state(socketPath: socketPath, timeout: 2)
            if management.sharesState, let pid { share(id, SharedState(pid: pid, writer: getpid(), s)) }
            return (s, false)
        } catch {
            guard let pid else { return nil }
            if !management.sharesState, let shared = sharedState(id, pid: pid) { return (shared, false) }
            if let last = sharedState(id, pid: pid, requireLiveWriter: false) { return (last, true) }
            let log = VPNLog.read(store.logURL(id))
            guard VPNLog.openVPNIsUp(log) else { return nil }
            let since = connectedAt[id] ?? logCreated(id) ?? clock.now()
            return (ManagementState(name: "CONNECTED", localIP: VPNLog.openVPNLocalIP(log) ?? "", since: since), true)
        }
    }

    private func sharedStateURL(_ id: String) -> URL { store.dir(id).appendingPathComponent(Self.sharedStateFile) }

    /// Writes the shared state when it changed (not on every poll).
    private func share(_ id: String, _ state: SharedState) {
        guard sharedStates[id] != state, FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
        sharedStates[id] = state
        try? JSONCoding.write(state, to: sharedStateURL(id), mode: 0o600)
    }

    private func stopSharing(_ id: String) {
        guard sharedStates.removeValue(forKey: id) != nil else { return }
        try? FileManager.default.removeItem(at: sharedStateURL(id))
        management.release(socketPath: mgmtSockets[id] ?? socketPath(id))
    }

    /// The state another live process shared for OpenVPN process `pid`, if any.
    /// `requireLiveWriter: false`: also when the process that wrote it has exited (last known state).
    func sharedState(_ id: String, pid: Int32, requireLiveWriter: Bool = true) -> ManagementState? {
        guard let s = try? JSONCoding.read(SharedState.self, from: sharedStateURL(id)), s.pid == pid,
            ManagementState.isPlausible(s.since)
        else { return nil }
        guard !requireLiveWriter || kill(s.writer, 0) == 0 || errno == EPERM else { return nil }
        return s.state
    }

    static func map(_ s: ManagementState) -> ConnectionState {
        switch s.name {
        case "CONNECTED":
            return .connected(ip: s.localIP.isEmpty ? s.localIPv6 : s.localIP, since: s.since)
        case "EXITING":
            return .disconnected
        case "AUTH", "AUTH_PENDING":
            return .connecting(Phase.signingIn)
        case "GET_CONFIG", "ASSIGN_IP", "ADD_ROUTES":
            return .connecting(Phase.configuring)
        case "RECONNECTING":
            return .connecting(Phase.reconnecting)
        default:
            return .connecting(Phase.connecting)
        }
    }

    private func apply(_ new: ConnectionState, to p: Profile, immediateReconnect: Bool) {
        let id = p.id
        setState(id, new)
        switch new {
        case .connected(_, let since):
            if !sessionActive.contains(id) {
                // Connected by someone else (e.g. the CLI) or found running at launch.
                sessionActive.insert(id)
                userStopped.remove(id)
                noteSetupProblems(p)
            }
            if unreachableRetries[id] != nil && !retryRunning.contains(id) { endRetry(id, .connected) }
            let start = connectedAt[id] ?? since ?? clock.now()
            connectedAt[id] = start
            checkSessionLimit(p, start: start)
        case .connecting:
            break
        case .disconnected:
            guard sessionActive.remove(id) != nil else { break }
            endSession(id)
            if userStopped.remove(id) != nil || hasUserStoppedMarker(id) {
                endSessionSecrets(id)  // stopped here or in another process: nothing reconnects with them
                break
            }
            guard handlesDrops else { break }
            handleDrop(p, afterWake: immediateReconnect)
        }
    }

    /// The helper runs `id` in process `pid`. Another process than the one of the session this manager knew:
    /// that session was stopped and another started meanwhile (by another process, between two polls), so it
    /// ended here, with its kept secrets, and the new one is followed like any session started elsewhere.
    private func noteSessionProcess(_ id: String, _ pid: Int32) {
        if let known = sessionPIDs[id], known != pid, sessionActive.remove(id) != nil {
            endSession(id)
            endSessionSecrets(id)
        }
        sessionPIDs[id] = pid
    }

    /// Another process stopped `id` (`passtunnel disconnect`, the MCP server): an automatic reconnect or
    /// retry of this manager ends there, and the secrets kept for it go. True then.
    private func stoppedElsewhere(_ id: String) -> Bool {
        guard hasUserStoppedMarker(id) else { return false }
        endSessionSecrets(id)
        return true
    }

    // MARK: actions

    /// Connects `id`. `given` supplies the fields the profile asks for (`Profile.needs`).
    /// Returns once connected; cancels any pending automatic reconnect. A second call while a connect
    /// of this manager is in flight waits for that one; when another process (app ↔ CLI) is already
    /// starting the profile, its session is followed instead of starting a second one.
    /// `force` skips the check for another VPN that already takes all traffic.
    /// Protected secrets are decrypted first (`vault`: Touch ID or the Mac password); a cancel throws
    /// `PTError.userConfirmationCancelled` before anything starts. Automatic reconnects after a drop
    /// and health-forced reconnects do not ask again: they reuse the secrets of the session the user
    /// confirmed, as long as the profile still points where it did then (`ProfileDestination`).
    /// `followOnly`: only wait for an attempt already under way (this manager's, or a session the
    /// helper runs for another process); throws `NothingToFollow` instead of starting one, and asks
    /// for nothing. `role` learns whether this call started the session or follows another process's
    /// (not called when it waits for this manager's own attempt or there was nothing to do).
    /// `onAccepted`: called once when the helper starts a session or when following a session still coming up.
    /// `interactive` false (connect at login): never asks; protected secrets come only from the reuse
    /// window, else `PTError.confirmationRequired`, as for an automatic reconnect.
    public func connect(
        _ id: String, given: [CredentialField: String] = [:], force: Bool = false,
        followOnly: Bool = false, interactive: Bool = true,
        onAccepted: (() -> Void)? = nil, role: ((ConnectRole) -> Void)? = nil
    ) async throws {
        // On every path (following too), before the helper is asked anything or a confirmation would
        // decrypt the secrets.
        if let p = try? store.get(id) { try Self.checkConnectable(p, macOS: systemVersion) }
        cancelReconnect(id)
        if let inFlight = connectTasks[id] { return try await inFlight.value }
        let current = state(id).isActive || followOnly ? nil : try? store.get(id)
        // The profile is down and its automatic reconnects are cancelled: what they kept is nobody's now. This
        // connect asks, or uses the reuse window, and keeps its own once connected.
        if interactive, current != nil { endSessionSecrets(id) }
        // A confirmation given for other server settings does not count: ask now, naming the new server.
        if let p = current { vault.forgetUnlessBound(p) }
        if interactive, let p = current, vault.needsPrompt(p, for: .connect) {
            do {
                try await vault.unlock(p, for: .connect)
            } catch {
                // Shown like any connect failure; a cancel is not a failure.
                if (error as? PTError) != .userConfirmationCancelled {
                    lastError[id] = error.localizedDescription
                    lastErrorLog[id] = ""
                }
                failures[id] = ConnectionFailure.of(error, log: nil, handed: nil, at: clock.now())
                throw error
            }
            if let inFlight = connectTasks[id] { return try await inFlight.value }
        }
        let task = Task {
            try await self.performConnect(
                id, given: given, force: force, interactive: interactive, followOnly: followOnly,
                onAccepted: onAccepted, role: role)
        }
        connectTasks[id] = task
        defer { if connectTasks[id] == task { connectTasks[id] = nil } }
        do {
            try await withTaskCancellationHandler {
                try await task.value
            } onCancel: {
                task.cancel()
            }
        } catch {
            if !followOnly { beginRetryIfUnreachable(id, afterDrop: false) }
            throw error
        }
    }

    /// Whether a `connect` call started its session or follows one another process started.
    public enum ConnectRole: Sendable { case started, followed }

    /// `connect(followOnly:)` found no attempt to follow: the one seen before has ended.
    public struct NothingToFollow: Error {}

    /// Stops `id` (also cancels a connect in progress) and marks it user-stopped so the exit is not
    /// reported as a drop. Returns false when there was nothing to stop: no VPN process (the helper
    /// names the pid it stopped) and no connect in progress here.
    @discardableResult
    public func disconnect(_ id: String) async throws -> Bool {
        let wasActive = state(id).isActive || isBusy(id) || codeWaits[id] != nil
        // Also the retries of an unreachable server another process (the app) runs: it ends them on its
        // next poll (the user-stopped marker).
        let wasReconnecting = reconnecting[id] != nil || unreachableRetry(id) != nil
        // A session this process has not seen (a `passtunnel` command): whether it was up, from its log,
        // read before the stop adds its exit to it.
        let wasConnected = state(id).isConnected || (!wasActive && toolLogSaysUp(id))
        cancelReconnect(id)
        removeSharedRetry(id)
        actionToken[id, default: 0] += 1
        codeWaits.removeValue(forKey: id)?.cancel()
        signIns.removeValue(forKey: id)?.cancel()
        endSessionSecrets(id)
        changedDestinations.remove(id)
        userStopped.insert(id)
        setUserStoppedMarker(id, true)
        sessionActive.remove(id)
        endSession(id)
        begin(id)
        defer { end(id) }
        let r = try await helper.perform(.stop(profileID: id), timeout: timing.stopTimeout)
        setState(id, .disconnected)
        guard r.ok else { throw PTError.helperFailed(r.error ?? "") }
        if wasActive || wasReconnecting || r.pid != nil {
            record(id, wasConnected ? .disconnectedByUser : .stoppedByUser)
            // The helper answers once the session has ended, its DNS checked (`Supervisor.settleDNS`).
            recordDNSNotes(id)
        }
        return wasActive || r.pid != nil
    }

    /// The tool's log shows the tunnel up (OpenVPN "Initialization Sequence Completed" with no restart
    /// after it, openfortivpn "Tunnel is up and running", Cisco AnyConnect the hook's success line).
    private func toolLogSaysUp(_ id: String) -> Bool {
        guard let p = try? store.get(id) else { return false }
        let log = VPNLog.read(store.logURL(id))
        switch p.type {
        case .openvpn: return VPNLog.openVPNIsUp(log)
        case .forti: return VPNLog.fortiIsUp(log)
        case .anyconnect, .globalprotect: return VPNLog.openConnectIsUp(log)
        case .code: return false
        }
    }

    /// Disconnect when connected or connecting, connect otherwise.
    public func toggle(_ id: String, given: [CredentialField: String] = [:]) async throws {
        if state(id).isActive {
            try await disconnect(id)
        } else {
            try await connect(id, given: given)
        }
    }

    /// Disconnects every profile that is connected, connecting, or running according to the helper.
    public func disconnectAll() async throws {
        await refresh()
        var firstError: Error?
        for p in store.list() where state(p.id).isActive {
            do { try await disconnect(p.id) } catch { firstError = firstError ?? error }
        }
        if let firstError { throw firstError }
    }

    /// `interactive` false (automatic reconnects): protected secrets come from the confirmed session or
    /// the reuse window, never from a prompt (`PTError.confirmationRequired` otherwise), and never for
    /// a destination other than the one they were confirmed for (`DestinationChangedError`).
    private func performConnect(
        _ id: String, given: [CredentialField: String], force: Bool = false,
        interactive: Bool = true, followOnly: Bool = false,
        onAccepted: (() -> Void)? = nil, role: ((ConnectRole) -> Void)? = nil
    ) async throws {
        guard !isBusy(id), !state(id).isConnected else { return }
        // Before the helper is asked for its status (checked again below on the profile as read then).
        if let p = try? store.get(id) { try Self.checkConnectable(p, macOS: systemVersion) }
        // Before anything changes state: the last error of the attempt that ended stays visible.
        if followOnly, session(id, in: await currentStatus()) == nil { throw NothingToFollow() }
        guard !isBusy(id), !state(id).isConnected else { return }
        actionToken[id, default: 0] += 1
        let token = actionToken[id]!
        begin(id)
        defer {
            end(id)
            if isRunning { Task { await self.refresh() } }
        }
        userStopped.remove(id)
        setUserStoppedMarker(id, false)
        lastError[id] = nil
        lastErrorLog[id] = nil
        failures[id] = nil
        trustOffers[id] = nil
        gatewayChoices[id] = nil
        failedGateways[id] = nil
        warnings[id] = nil
        setState(id, .connecting(Phase.preparing))
        var progress = AttemptProgress()
        var notifyAccepted = onAccepted
        func accepted() {
            notifyAccepted?()
            notifyAccepted = nil
        }

        do {
            // Always the profile as stored now (the CLI may have changed it), never a cached copy.
            let p = try store.get(id)
            progress.profile = p
            try Self.checkConnectable(p, macOS: systemVersion)
            let status = await currentStatus()
            if let session = session(id, in: status) {
                role?(.followed)
                progress.toolRan = true
                // The caller already saw this attempt connecting. It can come up during the first poll.
                if followOnly { accepted() }
                return try await follow(p, token: token, session: session, onConnecting: accepted)
            }
            if followOnly { throw NothingToFollow() }
            role?(.started)
            progress.owned = true
            if p.type == .openvpn && !force { try checkNoOtherFullTunnel(p, running: status?.running ?? [:]) }
            vault.reconcile(p)  // a setting edited by hand: encrypt what it protects before use
            let destination = ProfileDestination.of(p, store: store)
            // An unreadable config.ovpn has no hash for the helper to hold the file to, and no server
            // to show in a prompt: nothing is sent.
            if p.type == .openvpn && destination.configSHA256 == nil { throw PTError.missingConfig(id) }
            let stored = try await storedSecrets(p, destination: destination, interactive: interactive)
            try checkToken(id, token)
            let creds = try await resolveCredentials(p, given: given, stored: stored)
            try checkToken(id, token)
            // A helper left running from another app version would misplace or reject the session.
            try await helper.ensureCompatible()
            // The last session's log, before the start makes it anew: what a retry of the helper added after it ended.
            recordDNSNotes(id)
            record(id, connectingEvent(p))
            progress.recorded = true
            // A route to the server an earlier session left behind on another network fails every try on this Mac (#325).
            let repaired = await repairServerRoutesAndReading(p, destination: destination)
            progress.serverRoutesLeft = repaired.left
            progress.serverRoutesSeen = repaired.seen
            try checkToken(id, token)
            // Stopped in another process during that wait (`passtunnel disconnect`, the MCP server: its user-stopped
            // marker; its stop found nothing running yet): nothing is started.
            if hasUserStoppedMarker(id) { throw PTError.connectCancelled }

            var otp = creds.otp
            var codeTime: Date?
            var response = HelperResponse(ok: false)
            var connected: (ip: String, since: Date?, server: String?)?
            // OpenVPN: at most two runs, by the server's name, then, when that run found no server by the name and sent
            // nothing, one at its last known address (the helper asks OpenVPN to let PassTunnel choose the address).
            while connected == nil {
                var started: HelperRequest?
                // At most twice: by the server's name, then, when that name was not found, at its last known address.
                while started == nil {
                    otp = creds.otp
                    codeTime = nil
                    if let secret = creds.totpSecret {
                        try await waitForFreshCode(p, secret: secret, token: token)
                        let now = clock.now()
                        codeTime = now
                        otp = TOTP.code(secret: secret, params: p.totp, at: now)
                    }
                    try checkToken(id, token)
                    // Stopped in another process meanwhile: no sign-in and no start request (#325's wait made the window wider).
                    if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                    setState(id, .connecting(Phase.starting))

                    let composed = OTPComposer.compose(
                        password: creds.password ?? "", otp: otp, delivery: p.otpDelivery,
                        template: p.otpTemplate, type: p.type)
                    do {
                        switch p.type {
                        case .openvpn:
                            // What a run at the last known address is told is recorded anew (`OpenVPNRemoteAnswer`).
                            if progress.lastKnownAddress != nil { OpenVPNRemoteAnswer.clearRecord(id, store: store) }
                            started = .startOpenVPN(
                                OpenVPNStart(
                                    profileID: id, profileDir: store.dir(id).path, username: creds.username,
                                    secret: creds.password == nil ? nil : composed.secret, logPath: store.logURL(id).path,
                                    configSHA256: destination.configSHA256, queryRemote: progress.lastKnownAddress == nil ? nil : true,
                                    setRoutes: p.setRoutes, vpnRoutes: p.vpnRoutes, bypassRoutes: p.bypassRoutes))
                        case .forti:
                            started = .startForti(
                                FortiStart(
                                    profileID: id, profileDir: store.dir(id).path, host: p.host, port: p.port,
                                    username: creds.username ?? "", password: composed.secret, otp: composed.separateOTP,
                                    trustedCert: p.trustedCert, setDNS: p.setDNS, setRoutes: p.setRoutes,
                                    logPath: store.logURL(id).path, identity: creds.identity))
                        case .anyconnect:
                            // The user's own sign-in first; only its cookie goes to the helper.
                            started = try await signIn(
                                p, identity: creds.identity, username: creds.username ?? "", password: creds.password ?? "", composed: composed,
                                otp: otp,
                                codeTime: codeTime, token: token, progress: &progress)
                        case .globalprotect:
                            // The portal's and the gateway's sign-in first; only the gateway's cookie goes to the helper.
                            started = try await globalProtectSignIn(
                                p, identity: creds.identity, username: creds.username ?? "", password: creds.password ?? "", otp: otp,
                                totpSecret: creds.totpSecret,
                                codeTime: codeTime, token: token, progress: &progress)
                        case .code:
                            throw PTError.codeOnlyProfile(id)  // refused before any secret was read (`checkConnectable`)
                        }
                    } catch {
                        guard actionToken[id] == token, let known = lastKnownAddress(p, after: error, destination: destination, progress: progress)
                        else { throw error }
                        // Stopped in another process meanwhile (`passtunnel disconnect`, the MCP server): no second try.
                        if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                        tryLastKnownAddress(known, of: p, progress: &progress)
                    }
                }
                guard let request = started else { throw PTError.connectCancelled }
                // Stopped in another process just before the start (also a sign-in that another process stopped just
                // after it ended): no tunnel.
                if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                response = try await helper.perform(request, timeout: timing.helperTimeout)
                guard response.ok else {
                    // config.ovpn changed after the secrets were checked against it: not sent anywhere.
                    if response.errorCode == HelperResponse.ErrorCode.configChanged {
                        throw DestinationChangedError(host: destination.host)
                    }
                    // Another process started it in the meantime: the helper refuses a second session.
                    if let session = session(id, in: await currentStatus()) {
                        role?(.followed)
                        progress.owned = false
                        progress.toolRan = true
                        return try await follow(p, token: token, session: session, onConnecting: accepted)
                    }
                    if p.type == .forti, creds.identity != nil, response.error?.contains("start_forti_identity") == true {
                        throw PTError.helperFailed("Update the helper or daemon to use client certificates.")
                    }
                    throw PTError.helperFailed(response.error ?? "")
                }
                if p.type == .openvpn, progress.lastKnownAddress != nil, response.remoteQuery != true {
                    // A helper that predates the question started OpenVPN as before: this run goes by the name again,
                    // and is one like any other (it learns the address it connects to).
                    progress.lastKnownAddress = nil
                }
                progress.toolRan = true
                // Cisco AnyConnect: the sign-in run had the code and the password (`signIn` noted both).
                let sent = sending(p, username: creds.username ?? "", password: creds.password ?? "", otp: otp, codeTime: codeTime)
                if !progress.anyConnect {
                    progress.handed = ConnectionFailure.Handed(code: sent.code, codeSecondsLeft: sent.secondsLeft)
                    if let codeTime {
                        // The tool has it now; given back if it never reaches the server (`noteFailure`).
                        progress.usedCode = (usedCode(id), rememberUsedCode(p, at: codeTime))
                    }
                }
                if actionToken[id] != token {
                    // Disconnected while the helper was starting the tool; its stop may have come first.
                    await stopQuietly(id)
                    throw PTError.connectCancelled
                }
                accepted()
                if creds.username != nil && !progress.anyConnect { record(id, .sending(sent)) }

                if let socket = response.mgmtSocket { mgmtSockets[id] = socket }
                do {
                    connected = try await waitUntilConnected(
                        p, token: token, socketPath: response.mgmtSocket ?? socketPath(id),
                        pid: response.pid)
                    settleOpenVPNTry(p, progress: &progress)
                } catch {
                    settleOpenVPNTry(p, progress: &progress)
                    // OpenVPN found no server by the name (the run is over: `waitUntilConnected` stopped it).
                    guard p.type == .openvpn, actionToken[id] == token,
                        let known = lastKnownAddress(p, after: error, destination: destination, progress: progress)
                    else { throw error }
                    if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                    // Recorded once the helper confirms that OpenVPN asks for the address (above).
                    tryLastKnownAddress(known, of: p, progress: &progress, recording: false)
                }
            }
            guard let result = connected else { throw PTError.connectCancelled }
            // OpenVPN: the address the management interface reported, kept only when it is the run this attempt
            // started (the socket's path is the profile's, whichever process runs there): the helper still runs that
            // process, so no other could have served the socket.
            if p.type == .openvpn, progress.lastKnownAddress == nil, let server = result.server,
                LastKnownAddress.host(of: p, store: store) != nil
            {
                if let pid = response.pid, (await currentStatus())?.running?[id] == pid {
                    progress.reachedAddress = Self.plainAddress(server)
                } else {
                    progress.keepKnownAddress = true
                }
            }
            let since = result.since ?? clock.now()
            // What the helper wrote at the start, before the tool ran: once per connect, however many tries it took.
            recordDNSNotes(id)
            // Recorded before the state changes: whoever reads the notices on that change reads this session's event.
            record(id, .connected(address: result.ip, viaLastKnownAddress: progress.lastKnownAddress?.address))
            setState(id, .connected(ip: result.ip, since: result.since ?? since))
            sessionActive.insert(id)
            sessionPIDs[id] = response.pid
            connectedAt[id] = since
            healthFailures[id] = 0
            keepSessionSecrets(p, stored, destination: destination)
            noteSetupProblems(p)
            ProfileNetwork.record(p, store: store, tunnelRoutes: tunnelRoutes)
            // The date is when a connection by the name last confirmed the address: one made at the address leaves the
            // entry as it is; one by the name keeps what it used, or forgets an entry it could not confirm.
            if progress.lastKnownAddress == nil, !progress.keepKnownAddress {
                if let address = progress.reachedAddress {
                    LastKnownAddress.save(address, for: p, destination: destination, store: store, at: since)
                } else {
                    LastKnownAddress.forget(id, store: store)
                }
            }
            if p.username.trimmingCharacters(in: .whitespaces).isEmpty, let u = creds.username, p.lastUsername != u {
                // Only this field: the profile may have been edited (CLI, editor) while connecting.
                _ = try? store.update(id) { $0.lastUsername = u }
            }
        } catch let thrown {
            // After a try at the last known address that sent nothing: the name not found stays the failure, with what
            // that try met. Once something was sent there (the sign-in, then the tunnel run), the failure is that.
            var error = thrown
            if let known = progress.lastKnownAddress, progress.credentialsSent == false {
                error = Self.explaining(thrown, triedAt: known, server: serverAddress(of: progress.profile))
            } else if let known = progress.lastKnownAddress, progress.profile?.type == .openvpn, progress.toolRan {
                // OpenVPN's run at the address: its whole log says whether anything reached a server there.
                if let log = VPNLog.readWhole(store.logURL(id)), !VPNLog.credentialsSent(log) {
                    error = Self.explainingOpenVPN(thrown, triedAt: known, server: serverAddress(of: progress.profile), log: log)
                }
            }
            // The table as it is at the failure, read only when OpenVPN's log names an address whose connection failed on
            // this computer (#325), off the caller and for at most 1 s.
            let routesNow = await routesAtFailure(id, progress)
            let cancelled = actionToken[id] != token
            if !(error is NothingToFollow) { noteFailure(id, cancelled ? PTError.connectCancelled : error, progress, routesNow: routesNow) }
            if cancelled { throw PTError.connectCancelled }
            setState(id, .disconnected)
            if (error as? PTError) == .connectCancelled || (error as? PTError) == .userConfirmationCancelled
                || error is NothingToFollow
            {
                throw error
            }
            lastError[id] = error.localizedDescription
            lastErrorLog[id] = (error as? PTError)?.logTail ?? ""
            throw error
        }
    }

    /// Cisco AnyConnect's sign-in (docs/ARCHITECTURE.md, "Authentication, split from the tunnel"): runs
    /// `openconnect --authenticate` as the user (`AnyConnectSignIn`) and returns the start request with the
    /// session cookie it got, the address and the key it reached, and the profile's own settings. The
    /// password and the code go to openconnect's standard input only, as `OpenConnectAnswers` lays them out
    /// for the profile's `otp_delivery` (`.separate`: the password, then the code; `.combined`: the composed
    /// secret). The code counts as sent once the run starts (`.last-otp`); `progress.credentialsSent` tells
    /// `noteFailure` whether it can be given back. The run's standard error, redacted, becomes the profile's log
    /// (the helper replaces it when it starts the tunnel). `disconnect` stops a run under way. A try at the
    /// server's last known address (`progress.lastKnownAddress`) hands openconnect that address for the
    /// profile's host (`resolve`); everything else, the trust included, is the same.
    private func signIn(
        _ p: Profile, identity: ClientIdentity?, username: String, password: String, composed: (secret: String, separateOTP: String?), otp: String?,
        codeTime: Date?, token: Int, progress: inout AttemptProgress
    ) async throws -> HelperRequest {
        let id = p.id
        progress.anyConnect = true
        let tool = try await openConnectTool(for: .anyconnect)
        let pin = p.serverCert.isEmpty ? "" : OpenConnectPin.normalize(p.serverCert) ?? p.serverCert
        let config = OpenConnectAuthConfig(
            host: p.host, port: p.port, usergroup: p.usergroup, username: username, authgroup: p.authgroup, serverCert: pin,
            resolveAddress: progress.lastKnownAddress?.address)
        let texts = [composed.secret] + (composed.separateOTP.map { [$0] } ?? [])
        let answers: SecretBytes
        do {
            answers = SecretBytes(try OpenConnectAnswers.stdin(texts))
        } catch {
            // Its description names the answer's position, never its value.
            throw PTError.invalidField("password")
        }
        defer { answers.wipe() }

        // openconnect has the code from here on: recorded now, given back by `noteFailure` when no form was sent.
        let sent = sending(p, username: username, password: password, otp: otp, codeTime: codeTime)
        progress.handed = ConnectionFailure.Handed(code: sent.code, codeSecondsLeft: sent.secondsLeft)
        if let codeTime { progress.usedCode = (usedCode(id), rememberUsedCode(p, at: codeTime)) }
        progress.credentialsSent = false
        record(id, .sending(sent))
        setState(id, .connecting(Phase.signingIn))

        let run = AnyConnectSignIn(
            toolPath: tool.path, runner: toolRunner, timeout: timing.signInTimeout, caFile: tool.caFile, noExternalAuth: tool.noExternalAuth,
            identity: identity)
        let cancellation = ToolCancellation()
        signIns[id] = cancellation
        defer { if signIns[id] === cancellation { signIns[id] = nil } }
        if actionToken[id] != token { cancellation.cancel() }
        // A try at the last known address also ends on a stop in another process, as on this manager's own.
        let stopWatch = progress.lastKnownAddress == nil ? nil : watchForStopElsewhere(id, cancellation)
        defer { stopWatch?.cancel() }
        let secrets = Array(Set(texts + [password] + (otp.map { [$0] } ?? [])))
        let server = serverAddress(p)
        let outcome = await withTaskCancellationHandler {
            await withCheckedContinuation { (done: CheckedContinuation<Result<AnyConnectSignIn.Success, AnyConnectSignIn.Failure>, Never>) in
                DispatchQueue.global(qos: .userInitiated).async {
                    done.resume(
                        returning: run.run(config, answers: answers.bytes, secrets: secrets, server: server, cancellation: cancellation))
                }
            }
        } onCancel: {
            cancellation.cancel()
        }

        switch outcome {
        case .failure(let failure):
            progress.credentialsSent = failure.credentialsSent
            // A server can echo a certificate request in a form. Never release
            // a code solely on the strength of that marker.
            if failure.ambiguousRepeat { progress.usedCode = nil }
            if !failure.log.isEmpty { writeSignInLog(id, failure.log) }
            progress.toolRan = !failure.log.isEmpty
            if actionToken[id] != token { throw PTError.connectCancelled }
            throw failure.error
        case .success(let success):
            progress.credentialsSent = true
            writeSignInLog(id, success.log)
            progress.toolRan = true
            try checkToken(id, token)
            record(id, .authAccepted)
            setState(id, .connecting(Phase.configuring))
            progress.reachedAddress = success.address
            let r = success.result
            return .startOpenConnect(
                OpenConnectStart(
                    protocol: .anyconnect, profileID: id, profileDir: store.dir(id).path, logPath: store.logURL(id).path, host: p.host, port: p.port,
                    usergroup: p.usergroup, connectURL: r.connectURL, resolve: success.resolve, cookie: r.tunnelCookie,
                    serverCert: r.fingerprint, profileServerCert: pin, tlsOnly: p.tlsOnly, setDNS: p.setDNS,
                    setRoutes: p.setRoutes))
        }
    }

    /// `diagnose` on Linux (`systemVersion` nil, no bundled openconnect): why the distribution's openconnect cannot be
    /// used for `protocol`'s VPN type, as its sign-in would refuse it (missing, untrusted, older than the type's
    /// minimum: `PTError.globalProtectToolUnavailable` with the version found and needed); nil when it can, and on the
    /// Mac. Runs the tool as the sign-in's check does (`--version`, `--help`, as the user); nothing is contacted.
    public func openConnectToolProblem(_ protocol: OpenConnectProtocol) async -> Error? {
        guard systemVersion == nil, openConnectPath == nil else { return nil }
        do {
            _ = try await openConnectTool(for: `protocol`)
            return nil
        } catch {
            return error
        }
    }

    /// The openconnect a sign-in of `protocol` runs: the app bundle's, or on Linux the distribution's, checked for the
    /// protocol's minimum before the code is used (it runs the tool twice, as the user).
    private func openConnectTool(for protocol: OpenConnectProtocol) async throws -> AnyConnectSignIn.Tool {
        if let path = openConnectPath { return AnyConnectSignIn.Tool(path: path) }
        let locate = locateOpenConnect
        let lookup = AnyConnectSignIn.Lookup(locate: { try locate(`protocol`, $0) }, runner: toolRunner)
        let found = await withCheckedContinuation { (done: CheckedContinuation<Result<AnyConnectSignIn.Tool, Error>, Never>) in
            DispatchQueue.global(qos: .userInitiated).async { done.resume(returning: lookup.run()) }
        }
        return try found.get()
    }

    /// Palo Alto GlobalProtect's sign-in (docs/ARCHITECTURE.md, "Signing in: portal, then gateway"): runs
    /// `openconnect --authenticate` with `protocol gp` as the user (`GlobalProtectSignIn`) and returns the start
    /// request for the gateway it ended on, with its cookie, address and key and both of the profile's pins. Standard
    /// input holds `GlobalProtectAnswers`: the first part now, and, with a TOTP secret and without `skip_portal`, a
    /// second part with the code of a later window once the run shows the second sign-in and the first code's window
    /// has ended; that code is recorded in `.last-otp` when it was written. The time limit is the sign-in's plus the
    /// TOTP period when a second part may wait for the next window. The rest as `signIn`; the last known address is
    /// the portal's (or, with `skip_portal`, the gateway's) host's, and learned only when the gateway is on that host.
    private func globalProtectSignIn(
        _ p: Profile, identity: ClientIdentity?, username: String, password: String, otp: String?, totpSecret: Data?, codeTime: Date?, token: Int,
        progress: inout AttemptProgress
    ) async throws -> HelperRequest {
        let id = p.id
        progress.anyConnect = true
        let tool = try await openConnectTool(for: .gp)
        func normalized(_ pin: String) -> String { pin.isEmpty ? "" : OpenConnectPin.normalize(pin) ?? pin }
        let pin = normalized(p.serverCert)
        let gatewayPin = normalized(p.gatewayServerCert)
        let config = OpenConnectAuthConfig(
            protocol: .gp, host: p.host, port: p.port, username: username, serverCert: pin, skipPortal: p.skipPortal,
            gateway: p.gateway, gatewayServerCert: gatewayPin, resolveAddress: progress.lastKnownAddress?.address)
        let texts = GlobalProtectAnswers.lines(password: password, code: otp, delivery: p.otpDelivery, template: p.otpTemplate)
        let answers: SecretBytes
        do {
            answers = SecretBytes(try OpenConnectAnswers.stdin(texts))
        } catch {
            throw PTError.invalidField("password")
        }
        defer { answers.wipe() }

        let second: GlobalProtectSignIn.SecondPart?
        if let secret = totpSecret, let codeTime, GlobalProtectAnswers.hasSecondPart(skipPortal: p.skipPortal, totp: true) {
            let params = p.totp
            let delivery = p.otpDelivery
            let template = p.otpTemplate
            let clock = self.clock
            let directory = store.dir(id)
            let usedURL = usedCodeURL(id)
            second = GlobalProtectSignIn.SecondPart(
                notBefore: GlobalProtectAnswers.secondPartNotBefore(codeTime: codeTime, params: params), params: params,
                now: { clock.now() },
                answers: { date in
                    let code = TOTP.code(secret: secret, params: params, at: date)
                    let lines = GlobalProtectAnswers.lines(password: password, code: code, delivery: delivery, template: template)
                    return (lines, [code])
                },
                record: { date in
                    // From the runner's thread, before the code leaves this process: another process (the CLI, the
                    // MCP server) that connects the profile meanwhile, or after a crash, waits for a later window.
                    Self.writeUsedCode(Self.usedWindow(params, at: date), to: usedURL, in: directory)
                },
                isUsed: { date in
                    // Another process may have sent this window's code while the run waited (`.last-otp`).
                    (try? JSONCoding.read(UsedOTPWindow.self, from: usedURL)) == Self.usedWindow(params, at: date)
                })
        } else {
            second = nil
        }

        let sent = sending(p, username: username, password: password, otp: otp, codeTime: codeTime)
        progress.handed = ConnectionFailure.Handed(code: sent.code, codeSecondsLeft: sent.secondsLeft)
        if let codeTime { progress.usedCode = (usedCode(id), rememberUsedCode(p, at: codeTime)) }
        progress.credentialsSent = false
        record(id, .sending(sent))
        setState(id, .connecting(Phase.signingIn))

        let run = GlobalProtectSignIn(
            toolPath: tool.path, runner: toolRunner,
            timeout: GlobalProtectSignIn.timeout(base: timing.signInTimeout, secondPartPeriod: second == nil ? nil : p.totp.period),
            caFile: tool.caFile, noExternalAuth: tool.noExternalAuth, disableIPv6: tool.disableIPv6, identity: identity)
        let cancellation = ToolCancellation()
        signIns[id] = cancellation
        defer { if signIns[id] === cancellation { signIns[id] = nil } }
        if actionToken[id] != token { cancellation.cancel() }
        // A try at the last known address also ends on a stop in another process, as on this manager's own.
        let stopWatch = progress.lastKnownAddress == nil ? nil : watchForStopElsewhere(id, cancellation)
        defer { stopWatch?.cancel() }
        let secrets = Array(Set(texts + [password] + (otp.map { [$0] } ?? [])))
        let server = serverAddress(p)
        let outcome = await withTaskCancellationHandler {
            await withCheckedContinuation {
                (done: CheckedContinuation<Result<GlobalProtectSignIn.Success, GlobalProtectSignIn.Failure>, Never>) in
                DispatchQueue.global(qos: .userInitiated).async {
                    done.resume(
                        returning: run.run(
                            config, answers: answers.bytes, second: second, secrets: secrets, server: server, cancellation: cancellation))
                }
            }
        } onCancel: {
            cancellation.cancel()
        }

        // The second code went to openconnect: `record` kept it in `.last-otp` before it was written.
        let secondAt: Date?
        switch outcome {
        case .success(let s): secondAt = s.secondPartAt
        case .failure(let f): secondAt = f.secondPartAt
        }
        if let secondAt { progress.usedCode = (progress.usedCode?.previous, Self.usedWindow(p.totp, at: secondAt)) }

        switch outcome {
        case .failure(let failure):
            progress.credentialsSent = failure.credentialsSent
            progress.gateways = failure.gateways
            progress.failureReason = failure.reason
            progress.failureDetail = failure.detail
            if !failure.log.isEmpty { writeSignInLog(id, failure.log) }
            progress.toolRan = !failure.log.isEmpty
            if actionToken[id] != token { throw PTError.connectCancelled }
            throw failure.error
        case .success(let success):
            progress.credentialsSent = true
            writeSignInLog(id, success.log)
            progress.toolRan = true
            try checkToken(id, token)
            record(id, .authAccepted)
            setState(id, .connecting(Phase.configuring))
            let r = success.result
            let gateway = success.destination
            // Only a sign-in to the profile's host alone (`skip_portal`): a portal could send it on to another name.
            if LastKnownAddress.applies(to: p), gateway.host == LastKnownAddress.hostName(p) { progress.reachedAddress = gateway.resolveAddress }
            return .startOpenConnect(
                OpenConnectStart(
                    protocol: .gp, profileID: id, profileDir: store.dir(id).path, logPath: store.logURL(id).path, host: gateway.host,
                    port: gateway.port, connectURL: r.connectURL, resolve: gateway.resolveAddress == nil ? nil : r.resolve,
                    cookie: r.tunnelCookie, serverCert: r.fingerprint, profileServerCert: pin, profileGatewayServerCert: gatewayPin,
                    tlsOnly: p.tlsOnly, setDNS: p.setDNS, setRoutes: p.setRoutes))
        }
    }

    /// The sign-in's standard error (already redacted) as the profile's log, 0600; best effort.
    private func writeSignInLog(_ id: String, _ log: String) {
        guard FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
        try? FileIO.writeAtomically(Data(log.utf8), to: store.logURL(id), mode: 0o600)
    }

    /// The helper's `status` reply, nil when it failed.
    private func currentStatus() async -> HelperResponse? {
        guard let r = try? await helper.perform(.status, timeout: timing.helperTimeout), r.ok else { return nil }
        tunnelStates = r.tunnels ?? [:]
        return r
    }

    /// The management socket and pid of `id` when the helper already runs it (started by another
    /// process, or left from before), else nil.
    private func session(_ id: String, in status: HelperResponse?) -> (socket: String, pid: Int32)? {
        guard let pid = status?.running?[id] else { return nil }
        let socket = status?.mgmtSockets?[id] ?? socketPath(id)
        mgmtSockets[id] = socket
        return (socket, pid)
    }

    #if DEBUG
    /// Test hook (`DebugDrop`): asks the OpenVPN of `id` to exit over its management interface. The
    /// profile is not marked user-stopped, so the exit is handled as a drop (notification,
    /// auto-reconnect). Returns false when the helper does not run the profile.
    @discardableResult
    public func simulateDrop(_ id: String) async throws -> Bool {
        let p = try store.get(id)
        guard p.type == .openvpn else { throw PTError.wrongProfileType(id) }
        guard let session = session(id, in: await currentStatus()) else { return false }
        _ = try await management.send(DebugDrop.command, socketPath: session.socket, timeout: 3)
        return true
    }
    #endif

    /// The macOS this process runs on; nil on Linux.
    public nonisolated static var currentMacOS: OperatingSystemVersion? {
        #if os(macOS)
        return ProcessInfo.processInfo.operatingSystemVersion
        #else
        return nil
        #endif
    }

    /// Why a profile of `type` cannot be connected on this system, nil when it can: what the front ends show
    /// such a profile (and its type in the type picker) disabled with. Cisco AnyConnect needs macOS 15.4 or
    /// later (`HelperCore.Tool.minimumMacOS`: dyld stops the bundled openconnect on anything older; owner
    /// decision, #2): `PTError.anyConnectRequiresMacOS`. On Linux (`macOS` nil) nothing is refused here: the
    /// distribution's openconnect is checked when the sign-in starts (`AnyConnectSignIn.distributionTool`).
    /// Palo Alto GlobalProtect is refused below macOS 15.4 the same way (`PTError.globalProtectRequiresMacOS`); on
    /// Linux it is not refused here either (#234): its sign-in checks the distribution's openconnect for the type's
    /// 9.11 before any code is used (`PTError.globalProtectToolUnavailable`), as `passtunneld` checks it again.
    public nonisolated static func connectRefusal(_ type: VPNType, macOS: OperatingSystemVersion? = currentMacOS) -> PTError? {
        switch type {
        case .openvpn, .forti, .code:
            return nil
        case .anyconnect:
            return openConnectMinimum(macOS).map(PTError.anyConnectRequiresMacOS)
        case .globalprotect:
            return openConnectMinimum(macOS).map(PTError.globalProtectRequiresMacOS)
        }
    }

    /// The macOS the bundled openconnect needs ("15.4") when `macOS` is older; nil when it runs, and on Linux.
    private nonisolated static func openConnectMinimum(_ macOS: OperatingSystemVersion?) -> String? {
        guard let macOS else { return nil }
        let tool = HelperCore.Tool.openconnect
        guard !tool.runs(on: macOS), let minimum = tool.minimumMacOS else { return nil }
        return HelperCore.Tool.versionText(minimum)
    }

    /// `connectRefusal` for this manager's system.
    public func connectRefusal(_ type: VPNType) -> PTError? { Self.connectRefusal(type, macOS: systemVersion) }

    /// Throws `connectRefusal`'s error for a profile whose type cannot be connected on this system: before
    /// any secret is read, any confirmation is asked or the helper is asked anything.
    /// A code-only profile throws `PTError.codeOnlyProfile`: it has nothing to connect, on any system (its code is
    /// shown as any other profile's, so `connectRefusal` does not name it).
    public nonisolated static func checkConnectable(_ p: Profile, macOS: OperatingSystemVersion? = currentMacOS) throws {
        if p.type.isCodeOnly { throw PTError.codeOnlyProfile(p.id) }
        if let refusal = connectRefusal(p.type, macOS: macOS) { throw refusal }
    }

    /// The check `connect` runs before starting `id` (without `force`), on its own, so a caller can
    /// report a refusal before it says it is connecting. Nothing to check when the helper already runs
    /// the profile (`connect` then follows that session). Throws when another VPN takes all traffic or
    /// the profile's type is not connected yet (`checkConnectable`); returns the profiles of PassTunnel's
    /// own sessions whose routes or DNS names overlap with the ones `id` takes (`overlaps(for:)`), which
    /// is a warning for the caller to show, never a refusal.
    @discardableResult
    public func checkCanStart(_ id: String) async throws -> [ProfileOverlap] {
        let p = try store.get(id)
        try Self.checkConnectable(p, macOS: systemVersion)
        let status = await currentStatus()
        guard status?.running?[id] == nil else { return [] }
        if p.type == .openvpn { try checkNoOtherFullTunnel(p, running: status?.running ?? [:]) }
        return overlaps(of: p, running: status?.running ?? [:])
    }

    /// The connected profiles (connecting ones too) whose tunnel takes over some of the same networks or DNS
    /// names as `id`'s would (`NetworkClaims.overlaps`): what the app shows a sheet for ("Switch to …",
    /// "Connect both") and the CLI and MCP warn about. From the profiles' configs and what their servers
    /// pushed the last time they connected (`ProfileNetwork`), so a profile that never connected is only
    /// compared by its own config lines. Empty for a profile that is already running, when nothing is
    /// connected, and when anything cannot be read.
    public func overlaps(for id: String) async -> [ProfileOverlap] {
        guard let p = try? store.get(id) else { return [] }
        let status = await currentStatus()
        guard status?.running?[id] == nil else { return [] }
        return overlaps(of: p, running: status?.running ?? [:])
    }

    private func overlaps(of p: Profile, running: [String: Int32]) -> [ProfileOverlap] {
        let active = Set(running.keys).union(states.filter { $0.value.isActive }.keys).subtracting([p.id])
        let others = active.sorted().compactMap { try? store.get($0) }
        guard !others.isEmpty else { return [] }
        return ProfileNetwork.overlaps(of: p, with: others, store: store, tunnelRoutes: tunnelRoutes)
    }

    /// Refuses to start a profile that takes all traffic while another VPN (not one of ours) already
    /// does: its routes would collide, and OpenVPN's teardown would then delete the other tunnel's.
    /// Whether the profile redirects is read from its config, else from its last log if it takes pushed routes.
    private func checkNoOtherFullTunnel(_ p: Profile, running: [String: Int32]) throws {
        guard let config = try? String(contentsOf: store.ovpnURL(p.id), encoding: .utf8) else { return }
        let redirects =
            OVPNAnalyzer.redirectsGateway(config)
            ?? (p.setRoutes && VPNLog.pushedRedirectGateway(VPNLog.readHead(store.logURL(p.id))))
        guard redirects else { return }
        // Cisco AnyConnect sessions: the interface the helper reports from the hook's record.
        let own = Set(running.keys.filter { $0 != p.id }.compactMap { VPNLog.tunnelInterface(VPNLog.readHead(store.logURL($0))) })
            .union(tunnelStates.filter { $0.key != p.id && running[$0.key] != nil }.compactMap(\.value.interface))
        if let other = FullTunnelCheck.foreignFullTunnel(in: routes(), own: own) {
            throw PTError.otherVPNActive(other)
        }
    }

    /// Publishes a warning when the log shows a failed set-up step (see `VPNLog.setupProblem`).
    private func noteSetupProblems(_ p: Profile) {
        guard p.type == .openvpn,
            let problem = VPNLog.setupProblem(VPNLog.readHead(store.logURL(p.id), maxBytes: 256 * 1024), routeUpOnlyRecords: routeUpOnlyRecords)
        else {
            warnings[p.id] = nil
            return
        }
        warnings[p.id] = String(localized: "Connected, but part of the network setup failed: \(problem.reason)")
    }

    /// Waits for a session this manager did not start to come up. Failures are reported but the
    /// session is left alone: the process that started it handles them.
    private func follow(
        _ p: Profile, token: Int, session: (socket: String, pid: Int32), onConnecting: (() -> Void)?
    ) async throws {
        let result = try await waitUntilConnected(
            p, token: token, socketPath: session.socket, pid: session.pid,
            owned: false, onConnecting: onConnecting)
        let since = result.since ?? clock.now()
        setState(p.id, .connected(ip: result.ip, since: since))
        sessionActive.insert(p.id)
        sessionPIDs[p.id] = session.pid
        connectedAt[p.id] = since
        healthFailures[p.id] = 0
    }

    struct Credentials {
        var username: String?
        var password: String?  // nil: certificate only
        var otp: String?  // `.ask` code
        var identity: ClientIdentity?
        var totpSecret: Data?
    }

    /// The stored secrets connecting `p` uses: from the vault without asking (plain, or unlocked), from
    /// the confirmed session, or decrypted now (asking) when `interactive`. Decrypted values confirmed
    /// for another destination are dropped first; an automatic reconnect then stops.
    private func storedSecrets(
        _ p: Profile, destination: ProfileDestination,
        interactive: Bool
    ) async throws -> [SecretKind: String] {
        dropSecrets(p.id, unlessBoundTo: destination.fingerprint)
        vault.forgetUnlessBound(p.id, to: destination.fingerprint)
        if !interactive && changedDestinations.contains(p.id) && vault.requiresConfirmation(p) {
            throw DestinationChangedError(host: destination.host)
        }
        try vault.refuseUnconfirmable(p, SecretVault.usedKinds(p))
        var out: [SecretKind: String] = [:]
        if p.clientIdentity != nil {
            guard try Secrets.exists(p.id, .identity) else { throw ClientIdentity.Failure.missing }
            if p.requireAuth != .off {
                vault.reconcile(p)
                guard try Secrets.isProtectedChecked(p.id, .identity) else { throw PTError.protectionUnavailable }
            }
        }
        for kind in SecretVault.usedKinds(p) {
            if let value = vault.available(p.id, kind) {
                out[kind] = value
            } else if let bytes = sessionSecrets[p.id]?[kind] {
                out[kind] = String(decoding: bytes, as: UTF8.self)
            } else if let value = try await vault.secret(p, kind, for: .connect, prompt: interactive) {
                out[kind] = value
            }
        }
        return out
    }

    private func keepSessionSecrets(_ p: Profile, _ stored: [SecretKind: String], destination: ProfileDestination) {
        endSessionSecrets(p.id)
        changedDestinations.remove(p.id)
        guard handlesDrops else { return }  // nothing here reconnects with them
        let protected = stored.filter { vault.isProtected(p.id, $0.key) }
        guard !protected.isEmpty else { return }
        sessionSecrets[p.id] = protected.mapValues { Array($0.utf8) }
        sessionDestinations[p.id] = destination.fingerprint
    }

    /// Ends the session secrets of `id` when they were confirmed for another destination.
    private func dropSecrets(_ id: String, unlessBoundTo fingerprint: String) {
        guard let bound = sessionDestinations[id], bound != fingerprint else { return }
        endSessionSecrets(id)
        changedDestinations.insert(id)
    }

    /// Drops session secrets and confirmations of profiles whose destination is no longer the one the
    /// user confirmed (profile.json or config.ovpn changed). Runs on every poll; the app also calls
    /// it when the profile files change. Reads only profiles that hold such secrets.
    public func revalidateDestinations(_ profiles: [Profile]? = nil) {
        for p in profiles ?? store.list() where sessionDestinations[p.id] != nil || vault.hasDecrypted(p.id) {
            let fingerprint = ProfileDestination.of(p, store: store).fingerprint
            dropSecrets(p.id, unlessBoundTo: fingerprint)
            vault.forgetUnlessBound(p.id, to: fingerprint)
        }
    }

    private func endSessionSecrets(_ id: String) {
        sessionDestinations[id] = nil
        guard var secrets = sessionSecrets.removeValue(forKey: id) else { return }
        for kind in Array(secrets.keys) {
            _ = secrets[kind]?.withUnsafeMutableBytes { $0.initializeMemory(as: UInt8.self, repeating: 0) }
        }
    }

    /// `stored`: the Keychain secrets `p` uses, already decrypted (`storedSecrets`).
    func resolveCredentials(_ p: Profile, given: [CredentialField: String], stored: [SecretKind: String]) async throws -> Credentials {
        let id = p.id
        switch p.type {
        case .code: throw PTError.codeOnlyProfile(id)
        case .openvpn:
            guard FileManager.default.fileExists(atPath: store.ovpnURL(id).path) else { throw PTError.missingConfig(id) }
        case .forti:
            guard !p.host.trimmingCharacters(in: .whitespaces).isEmpty else { throw PTError.missingHost(id) }
            // The helper refuses it too; a profile.json changed outside the app fails here, before any secret is sent.
            guard FortiConfig.isValidHost(p.host) else { throw PTError.invalidField("host") }
        case .anyconnect:
            guard !p.host.trimmingCharacters(in: .whitespaces).isEmpty else { throw PTError.missingHost(id) }
            // As stored, which is what the sign-in uses; a profile.json changed outside the app fails here.
            guard Profile.isValidHost(p.host, type: .anyconnect) else { throw PTError.invalidField("host") }
            try p.checkAnyConnectFields()
        case .globalprotect:
            guard !p.host.trimmingCharacters(in: .whitespaces).isEmpty else { throw PTError.missingHost(id) }
            guard Profile.isValidHost(p.host, type: .globalprotect) else { throw PTError.invalidField("host") }
            try p.checkGlobalProtectFields()
        }
        // A store that cannot be read says so (`SecretStoreUnavailable`), rather than "missing".
        if p.passwordMode == .keychain, try !Secrets.exists(id, .password) { throw PTError.missingPassword(id) }
        if p.otpMode == .totp, try !Secrets.exists(id, .totp) { throw PTError.missingTOTPSecret(id) }

        func value(_ field: CredentialField) -> String? {
            let v = given[field]?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            return v.isEmpty ? nil : v
        }
        var c = Credentials()
        if let revision = p.clientIdentity {
            guard p.type == .forti || p.type.usesOpenConnect else { throw PTError.invalidField("client_identity") }
            let value = stored[.identity]
            let resolve = resolveIdentity
            c.identity = try await Task.detached { try resolve(revision, value) }.value
        }
        if p.type == .openvpn && p.passwordMode == .none { return c }

        let fixed = p.username.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let username = fixed.isEmpty ? value(.username) : fixed else { throw PTError.missingCredential(.username) }
        try Profile.checkUsername(username, type: p.type)
        c.username = username

        switch p.passwordMode {
        case .keychain:
            guard let pw = stored[.password] else { throw PTError.missingPassword(id) }
            c.password = pw
        case .ask:
            guard let pw = given[.password], !pw.isEmpty else { throw PTError.missingCredential(.password) }
            c.password = pw
        case .none:
            c.password = ""
        }

        switch p.otpMode {
        case .none:
            break
        case .totp:
            guard let text = stored[.totp] else { throw PTError.missingTOTPSecret(id) }
            c.totpSecret = try TOTP.decodeSecret(text)
        case .ask:
            guard let code = value(.otp) else { throw PTError.missingCredential(.otp) }
            c.otp = code
        }
        return c
    }

    /// Waits for the next TOTP window when the code of the current one was already sent by this or
    /// another process (always: servers reject a reused code), or when `freshCodeSeconds` or less
    /// remain in it and `Preferences.waitForFreshCode` is on. The wait is at most one window, is not
    /// counted against the connect timeout, and ends at once on `disconnect`.
    private func waitForFreshCode(_ p: Profile, secret: Data, token: Int) async throws {
        let period = Double(max(1, p.totp.period))
        let now = clock.now()
        let left = period - (now.timeIntervalSince1970 - Double(TOTP.counter(params: p.totp, at: now)) * period)
        let reused = usedCode(p.id) == UsedOTPWindow(counter: TOTP.counter(params: p.totp, at: now), period: Int(period))
        let fresh = timing.freshCodeSeconds
        let expiring = period > fresh && left <= fresh && preferences().waitForFreshCode
        guard reused || expiring else { return }
        let wait = max(0, left) + 0.25
        codeWaitUntil[p.id] = now.addingTimeInterval(wait)
        defer { codeWaitUntil[p.id] = nil }
        record(
            p.id,
            .waitingForCode(
                reason: reused ? .used : .expiring, seconds: Int(max(0, left).rounded(.up)),
                codePrefix: ActivityEvent.codePrefix(TOTP.code(secret: secret, params: p.totp, at: now))))
        setState(p.id, .connecting(Phase.waitingForCode))
        try await waitCancellably(p.id, wait)
        try checkToken(p.id, token)
    }

    /// `clock.sleep` that `disconnect` (or cancelling the calling task) ends early with `connectCancelled`,
    /// so a cancelled connect does not keep the profile busy until its wait is over.
    private func waitCancellably(_ id: String, _ seconds: TimeInterval) async throws {
        let clock = self.clock
        let wait = Task { try await clock.sleep(seconds) }
        codeWaits[id] = wait
        defer { if codeWaits[id] == wait { codeWaits[id] = nil } }
        do {
            try await withTaskCancellationHandler {
                try await wait.value
            } onCancel: {
                wait.cancel()
            }
        } catch {
            throw PTError.connectCancelled
        }
    }

    private func usedCodeURL(_ id: String) -> URL { store.dir(id).appendingPathComponent(Self.usedOTPFile) }

    func usedCode(_ id: String) -> UsedOTPWindow? {
        try? JSONCoding.read(UsedOTPWindow.self, from: usedCodeURL(id))
    }

    /// When `id` last sent a one-time code (by this process or another): the start of that code's window; nil
    /// when it never did. Reads the profile directory.
    public func lastCodeSent(_ id: String) -> Date? {
        usedCode(id).map { Date(timeIntervalSince1970: TimeInterval($0.counter) * TimeInterval($0.period)) }
    }

    @discardableResult
    private func rememberUsedCode(_ p: Profile, at date: Date) -> UsedOTPWindow {
        let used = Self.usedWindow(p.totp, at: date)
        Self.writeUsedCode(used, to: usedCodeURL(p.id), in: store.dir(p.id))
        return used
    }

    /// The TOTP window of a code of `date`.
    nonisolated static func usedWindow(_ params: TOTPParams, at date: Date) -> UsedOTPWindow {
        UsedOTPWindow(counter: TOTP.counter(params: params, at: date), period: max(1, params.period))
    }

    /// Writes `.last-otp` (`url`) while the profile's directory exists; from any thread (a GlobalProtect sign-in's
    /// second code is recorded from the runner's).
    nonisolated static func writeUsedCode(_ used: UsedOTPWindow, to url: URL, in directory: URL) {
        guard FileManager.default.fileExists(atPath: directory.path) else { return }
        try? JSONCoding.write(used, to: url, mode: 0o600)
    }

    /// Puts back the record that a code which never reached the server replaced (none: removes it).
    private func restoreUsedCode(_ id: String, _ previous: UsedOTPWindow?) {
        guard FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
        if let previous {
            try? JSONCoding.write(previous, to: usedCodeURL(id), mode: 0o600)
        } else {
            try? FileManager.default.removeItem(at: usedCodeURL(id))
        }
    }

    /// How far a connect got, for the failure it may end with.
    struct AttemptProgress {
        /// This manager started the session (not one another process started, which it follows).
        var owned = false
        /// `connecting` is in the activity.
        var recorded = false
        /// The VPN tool ran for this attempt (or the followed session's does): its log is about it.
        var toolRan = false
        /// What the tool was given.
        var handed: ConnectionFailure.Handed?
        /// The used-code record before this attempt, and the one it wrote.
        var usedCode: (previous: UsedOTPWindow?, written: UsedOTPWindow)?
        /// Cisco AnyConnect: the sign-in ran (or was about to run) in this process (`signIn`). Its errors carry
        /// what the log says, and whether the credentials left is `credentialsSent`, not the log's markers.
        var anyConnect = false
        /// Whether the sign-in's credentials can have reached the server, when this process knows it.
        var credentialsSent: Bool?
        /// Palo Alto GlobalProtect: the portal's gateway labels the sign-in's failure lists (`ConnectionFailure.gateways`).
        var gateways: [String]?
        /// Palo Alto GlobalProtect: the reason the sign-in's failure gives beside its error.
        var failureReason: String?
        /// Palo Alto GlobalProtect: what the sign-in's failure showed, typed (`ConnectionFailure.detail`).
        var failureDetail: ConnectionFailure.Detail?
        /// The profile as the attempt read it.
        var profile: Profile?
        /// Routes to the server left behind that the helper did not remove before the try (`repairServerRoutes`).
        var serverRoutesLeft: [ServerRouteLeftBehind] = []
        /// Every host route known to lead nowhere in the last reading before the try, whoever's it is (DNS or not):
        /// a failure names a route to the address it failed on only when it is still the same one.
        var serverRoutesSeen: [ServerRoute] = []
        /// The address the sign-in reached the profile's host at, kept once the tunnel is up (`LastKnownAddress`).
        var reachedAddress: String?
        /// This try goes to the address the server's name had at the last connection by name, the name not found.
        var lastKnownAddress: LastKnownAddress.Entry?
        /// A try at the last known address was set up (even if, with an older helper, it ran by the name): no other.
        var triedKnownAddress = false
        /// OpenVPN: the connection's server address could not be tied to this attempt's run: the entry stays as it is.
        var keepKnownAddress = false
        /// OpenVPN: whether the run at the last known address was told the address is settled (`settleOpenVPNTry`).
        var openVPNTrySettled = false
    }

    /// While a try at the last known address signs in: another process's stop (its user-stopped marker, which
    /// `passtunnel disconnect` and the MCP server write) cancels the run, as this manager's own `disconnect` does, so
    /// nothing more is sent and no tunnel follows. Checked every 0.2 s until the returned task is cancelled.
    private func watchForStopElsewhere(_ id: String, _ cancellation: ToolCancellation) -> Task<Void, Never> {
        Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { return }
                if self.hasUserStoppedMarker(id) { return cancellation.cancel() }
                try? await Task.sleep(nanoseconds: 200_000_000)
            }
        }
    }

    /// The address to try after `error` (`LastKnownAddress`): only when the sign-in sent nothing and found no server by
    /// the profile's name (`hostNotFound`), when this attempt has not tried an address yet, when the profile can use
    /// one (`LastKnownAddress.host(of:store:)`), and when one is known for its destination as it is now. nil otherwise: the
    /// failure stands as it is (a sign-in by the name that ran into its time limit among them, as before #292).
    /// OpenVPN (#298): the run's log shows that nothing reached a server (`VPNLog.credentialsSent`: no
    /// server answered) and that the only names it could not resolve are the profile's one server's
    /// (`VPNLog.openVPNUnresolvedHosts`).
    private func lastKnownAddress(
        _ p: Profile, after error: Error, destination: ProfileDestination, progress: AttemptProgress
    ) -> LastKnownAddress.Entry? {
        guard !progress.triedKnownAddress, case .hostNotFound? = error as? PTError,
            let host = LastKnownAddress.host(of: p, store: store)
        else { return nil }
        if p.type == .openvpn {
            // The whole log of the run (the helper starts every run with a new one), never only its end: a run whose
            // log is too long to read whole never falls back.
            guard let log = VPNLog.readWhole(store.logURL(p.id)) else { return nil }
            let names = VPNLog.openVPNUnresolvedHosts(log)
            guard !VPNLog.credentialsSent(log), !names.isEmpty, names.allSatisfy({ $0.lowercased() == host }) else { return nil }
        } else if progress.credentialsSent != false {
            return nil
        }
        return LastKnownAddress.read(p, destination: destination, store: store, droppingStale: true)
    }

    /// OpenVPN's run at the last known address is one only once the profile's record says that it was told the
    /// address (`OpenVPNRemoteAnswer`: `remote MOD`, recorded before it was sent): then the activity says so. Told
    /// `remote ACCEPT`, or nothing, it went (or would have gone) by the name, and is treated as a run by the name:
    /// not marked, not explained as a try at the address, and it may learn. Once per run.
    private func settleOpenVPNTry(_ p: Profile, progress: inout AttemptProgress) {
        guard p.type == .openvpn, let known = progress.lastKnownAddress, !progress.openVPNTrySettled else { return }
        progress.openVPNTrySettled = true
        if OpenVPNRemoteAnswer.recordedAddress(p.id, store: store) == known.address {
            record(p.id, .tryingLastKnownAddress(host: known.host, address: known.address, confirmedAt: known.confirmedAt))
        } else {
            progress.lastKnownAddress = nil
        }
    }

    /// An address as `LastKnownAddress` keeps it: an IPv4 address OpenVPN reports in IPv6 form (`::ffff:192.0.2.10`)
    /// as itself.
    nonisolated static func plainAddress(_ address: String) -> String {
        let trimmed = address.trimmingCharacters(in: .whitespaces)
        if trimmed.lowercased().hasPrefix("::ffff:"), trimmed.contains(".") { return String(trimmed.dropFirst(7)) }
        return trimmed
    }

    /// The reasons of a sign-in that ended at another server or another key than the profile's
    /// (`OpenConnectAuthResult.checkDestination`), which at a remembered address show that it is not the server's.
    nonisolated static let wrongServerAtAddress: Set<String> = [
        OpenConnectAuthResult.DestinationError.otherServer.description,
        OpenConnectAuthResult.DestinationError.fingerprintMismatch.description
    ]

    /// What a try at the last known address `known` that sent nothing (the caller checks) ends a connect with, when it
    /// failed for want of the server: it could not be reached (refused, no TLS answer, nothing before the sign-in's time
    /// limit), a server there failed the certificate check, or a name was still needed and not found. Then
    /// `PTError.knownAddressFailed`, which says that the name was not found and what happened at the address,
    /// confirmed when. Anything else (the server there answered) stays as it is.
    nonisolated static func explaining(_ error: Error, triedAt known: LastKnownAddress.Entry, server: String) -> Error {
        func tried(_ outcome: KnownAddressTry.Outcome, _ reason: String, _ log: String) -> Error {
            PTError.knownAddressFailed(
                server: server, tried: KnownAddressTry(address: known.address, confirmedAt: known.confirmedAt, outcome: outcome, reason: reason),
                log: log)
        }
        switch error as? PTError {
        case let .serverUnreachable(_, reason, log)?: return tried(.unreachable, reason, log)
        case let .serverCertificateRejected(reason, _, log)?: return tried(.certificateRefused, reason, log)
        case let .hostNotFound(_, log)?: return tried(.nameNotFound, "", log)
        default: return error
        }
    }

    /// `explaining` for OpenVPN's run at the last known address `known`, which sent nothing (the caller checks):
    /// a server there that failed the config's certificate checks (`VPNLog.openVPNPeerCheckFailure`) ends the
    /// connect like one that could not be reached, with `certificateRefused` (the address is then forgotten).
    nonisolated static func explainingOpenVPN(_ error: Error, triedAt known: LastKnownAddress.Entry, server: String, log: String) -> Error {
        switch error as? PTError {
        case .connectFailed?, .connectTimeout?:
            guard let reason = VPNLog.openVPNPeerCheckFailure(log) else { return error }
            return PTError.knownAddressFailed(
                server: server,
                tried: KnownAddressTry(address: known.address, confirmedAt: known.confirmedAt, outcome: .certificateRefused, reason: reason),
                log: VPNLog.tail(log))
        default:
            return explaining(error, triedAt: known, server: server)
        }
    }

    /// Readies the attempt's second try, at `known`: the code never reached a server, so it is given back as after
    /// any such failure (`noteFailure`) and the try takes the code of its own time; the activity says why (`recording`;
    /// OpenVPN records it once the helper confirmed the question that hands OpenVPN the address).
    private func tryLastKnownAddress(
        _ known: LastKnownAddress.Entry, of p: Profile, progress: inout AttemptProgress, recording: Bool = true
    ) {
        if let used = progress.usedCode, usedCode(p.id) == used.written { restoreUsedCode(p.id, used.previous) }
        progress.usedCode = nil
        progress.handed = nil
        progress.credentialsSent = nil
        progress.toolRan = false
        progress.gateways = nil
        progress.failureReason = nil
        progress.failureDetail = nil
        progress.lastKnownAddress = known
        progress.triedKnownAddress = true
        // The name was not found: a VPN's DNS left on the service the Mac uses is the likely reason. Said once,
        // before the try, whatever it ends with (`recordDNSNotes` does not record it again for its failure).
        recordLeftBehindDNS(p.id)
        if recording { record(p.id, .tryingLastKnownAddress(host: known.host, address: known.address, confirmedAt: known.confirmedAt)) }
    }

    /// Keeps why the attempt failed (`failures`), records it in the activity of a session this manager
    /// started, and gives the code's period back when the code never reached the server, so the next
    /// connect need not wait for a fresh code (only if no other process recorded a code since). Not after
    /// a cancel: the tool may still be on its way to the server while the stop is under way.
    /// The routes known to lead nowhere now, for `noteFailure`: only when the try ran OpenVPN and its log names one address
    /// whose connection failed on this computer; else nil, and nothing is read.
    private func routesAtFailure(_ id: String, _ progress: AttemptProgress) async -> [ServerRoute]? {
        let anyConnect = progress.anyConnect || (try? store.get(id))?.type.usesOpenConnect == true
        guard progress.toolRan, !anyConnect, VPNLog.locallyFailedAddress(VPNLog.read(store.logURL(id))) != nil else {
            return nil
        }
        return await leftBehindRoutes(1)
    }

    private func noteFailure(_ id: String, _ error: Error, _ progress: AttemptProgress, routesNow: [ServerRoute]? = nil) {
        // A Cisco AnyConnect log is openconnect's: its errors (`VPNLog.openConnectSignInError`, `waitUntilConnected`)
        // already carry what it says, which the markers of the other tools would misread.
        let anyConnect = progress.anyConnect || (try? store.get(id))?.type.usesOpenConnect == true
        let log = progress.toolRan && !anyConnect ? runLog(id, progress.profile?.type ?? (try? store.get(id))?.type) : nil
        var failure = ConnectionFailure.of(
            error, log: log, handed: progress.handed, at: clock.now(), credentialsSent: progress.credentialsSent)
        // A try of the retries counts on from the ones before it.
        if failure.kind == .unreachable, let retry = unreachableRetries[id] { failure.tries = retry.tries + (failure.tries ?? 1) }
        if case PTError.invalidField("gateway") = error { failure.gateways = progress.gateways }
        if let reason = progress.failureReason { failure.reason = reason }
        failure.detail = progress.failureDetail
        // Only a leftover the Mac uses now explains it (an unused adapter's does not).
        if failure.kind == .hostNotFound { failure.dnsLeftBehind = leftBehindDNS()?.first(where: \.inEffect) }
        // Nothing left this computer for the server: a route to it left behind that is still there is why (#325). Only
        // for a local reason, only the host route to the one numeric address whose connection failed with it (OpenVPN's
        // log names it; by its name or the last known address alike, whatever DNS said), and only as the table holds it
        // now (`routesNow`): still known to lead nowhere, no other route to that address (`ambiguous`; a route no command
        // can name is told all the same), and the same route (its full identity) as the reading before the try had to that
        // address, whoever's it seemed: a route first seen at the failure is never its cause (`diagnose` shows it).
        if failure.kind == .unreachable || failure.kind == .failed || failure.lastKnownAddress != nil, !failure.credentialsSent,
            failure.reason.map(PTError.isLocalConnectError) == true, let failed = log.flatMap(VPNLog.locallyFailedAddress).flatMap(IPAddress.init),
            let now = routesNow?.first(where: { $0.isHost && IPAddress($0.address) == failed && !$0.ambiguous })
        {
            let seen = progress.serverRoutesSeen.first { IPAddress($0.address) == failed }
            let left = progress.serverRoutesLeft.first { IPAddress($0.address) == failed }
            let before = seen?.identity ?? left.map { $0.fullRoute?.identity ?? $0.route.identity }
            if let before, before == now.identity {
                failure.serverRouteLeftBehind = ServerRouteLeftBehind(now, notRemoved: left?.notRemoved)
            }
        }
        failures[id] = failure
        var gateway: String?
        if case PTError.gatewayCertificateRejected(let host, _, _, _) = error { gateway = host }
        // A server reached at the remembered address instead of by its name is never offered to be trusted. The
        // address is forgotten only on evidence that it is not the server's any more: a server there failed the
        // certificate check, or the sign-in there demonstrably ended at another server or key
        // (`Self.wrongServerAtAddress`); not for an output it could not read, which says nothing about the address.
        let viaKnownAddress = progress.lastKnownAddress != nil
        if viaKnownAddress {
            switch error as? PTError {
            case .knownAddressFailed(_, let tried, _)? where tried.outcome == .certificateRefused: LastKnownAddress.forget(id, store: store)
            case .signInUnusable(let reason)? where Self.wrongServerAtAddress.contains(reason): LastKnownAddress.forget(id, store: store)
            default: break
            }
        }
        trustOffers[id] = viaKnownAddress ? nil : progress.profile.flatMap { ServerTrustOffer($0, pin: failure.serverCert, gateway: gateway) }
        failedGateways[id] = failure.serverCert == nil || viaKnownAddress ? nil : gateway
        if failure.detail == .gatewayRequired {
            gatewayChoices[id] = progress.profile.flatMap { GatewayChoice($0, labels: failure.gateways) }
        } else {
            gatewayChoices[id] = nil
        }
        if failure.kind == .authRejected && progress.owned { checkGatewayClock(id, after: failure) }
        if let used = progress.usedCode, !failure.credentialsSent, failure.kind != .cancelled, usedCode(id) == used.written {
            restoreUsedCode(id, used.previous)
        }
        guard progress.owned && progress.recorded else { return }
        recordDNSNotes(id, failure: failure)
        if let tried = failure.lastKnownAddress { return record(id, .lastKnownAddressFailed(tried)) }
        switch failure.kind {
        case .authRejected: record(id, .rejected(reply: failure.reply))
        case .unreachable: record(id, .unreachable(tries: failure.tries ?? 1, reason: failure.reason))
        case .cancelled: break  // `disconnect` records the stop
        case .hostNotFound, .configuration, .setup, .timeout, .toolUnsupported, .hostScanRequired, .ssoRequired, .failed:
            record(id, .failed(kind: failure.kind, reason: failure.reason, credentialsSent: failure.credentialsSent))
        }
    }

    // MARK: routes left behind (#325)

    /// The longest the routes left behind may hold a try up, all in: reading the table, the request to the helper (whose
    /// own deadline is the time left), then the lookups that tie a route to the profile's server for the report. The try
    /// goes on when it is over.
    static let routeRepairBudget: TimeInterval = 3
    /// No request or lookup is started with less time left than this.
    static let routeRepairFloor: TimeInterval = 0.25
    /// What the request leaves of the budget, for reading the table again and telling a route still there.
    static let routeReportReserve: TimeInterval = 0.5

    /// Before a try, when the routing table holds a route known to lead nowhere (`leftBehindRoutes`, host routes and
    /// networks): asks the helper, once, to remove those of the user's records (`removeSessionRoutes`: the helper removes
    /// only routes it saw a session of its own add, and only while they lead nowhere), and records each removed one in the
    /// activity. Then reads the table again: a host route to one of `p`'s servers that is still there is recorded in the
    /// activity with what the helper said of it (`KeptRoute`), or that it has no record of it, or that it did not answer
    /// in time, and returned, with the command that removes it, for the failure that may follow. Everything within
    /// `routeRepairBudget` of a monotonic clock started before the table is read.
    /// `knownAddress`: the profile's last known address (`LastKnownAddress`), which OpenVPN may try when the name does not
    /// resolve: a route to it is the profile's as well, whatever DNS says now.
    func repairServerRoutes(_ p: Profile, knownAddress: String? = nil) async -> [ServerRouteLeftBehind] {
        await repairServerRoutesAndReading(p, knownAddress: knownAddress).left
    }

    /// `repairServerRoutes`, with `seen`: every host route known to lead nowhere in the last reading (whoever's it is).
    /// Every step is awaited off the caller under the one budget: the table's readings (`leftBehindRoutes`), the request
    /// (`withinBudget`, whatever the helper client does with its own timeout), the lookups. What the activity says of
    /// the routes are collected (`RouteFindings`, only while the budget is open) and appended once the preflight has
    /// returned (`recordRouteEvents`): at most `maxRouteEvents` + 1 ordinary, synchronous activity appends, and the
    /// helper's note kept beside the profile, outside the budget, each as blocking as any activity event.
    /// The preflight's own work is raced against the budget from its start (`raceBudget`): when the budget is over first
    /// the try goes on with nothing (`([], [])`), and what comes later is dropped (no event recorded past the budget).
    /// `destination`: the profile's, for its last known address (read off the caller with its other files).
    func repairServerRoutesAndReading(
        _ p: Profile, knownAddress: String? = nil, destination: ProfileDestination? = nil
    ) async -> (left: [ServerRouteLeftBehind], seen: [ServerRoute]) {
        let start = routeRepairClock()
        let remaining = { Self.routeRepairBudget - (self.routeRepairClock() - start) }
        guard p.type != .code, remaining() > 0 else { return ([], []) }
        let found = RouteFindings(open: { remaining() > 0 })
        let result = await Self.raceBudget(remaining()) { @MainActor in
            await self.repairWithin(p, knownAddress: knownAddress, destination: destination, remaining: remaining, found: found)
        }
        // Once the preflight has returned, what it found goes into the activity, in order, as every event does; anything
        // found later (the budget was over) is dropped.
        found.closed = true
        recordRouteEvents(p.id, found.events, notRecordedToken: found.notRecordedToken)
        return result ?? ([], [])
    }

    /// The route events a preflight found, recorded once it has returned (`recordRouteEvents`). Taken only while the
    /// budget is open (`open`, its monotonic clock) and before they are recorded: a reply handled past the deadline adds
    /// nothing, even before the race has gone on.
    final class RouteFindings {
        private(set) var events: [ActivityEvent.Kind] = []
        private(set) var notRecordedToken: String?
        /// Set once they are recorded: nothing more is taken.
        var closed = false
        private let open: () -> Bool

        init(open: @escaping () -> Bool) { self.open = open }

        private var taking: Bool { !closed && open() }

        func add(_ kind: ActivityEvent.Kind) {
            guard taking else { return }
            events.append(kind)
        }

        /// The note that routes went unrecorded, with its token, together; first, so that no cap leaves it out.
        func addNote(token: String) {
            guard taking else { return }
            events.insert(.routesNotRecorded, at: 0)
            notRecordedToken = token
        }
    }

    /// Runs `work` (on the main actor) and returns what it gives, or nil once `seconds` pass first: the caller is never
    /// held up longer, whatever `work` waits for; `work` goes on, unawaited.
    nonisolated static func raceBudget<T: Sendable>(_ seconds: TimeInterval, _ work: @escaping @MainActor @Sendable () async -> T) async -> T? {
        await withCheckedContinuation { (continuation: CheckedContinuation<T?, Never>) in
            let once = OnceContinuation(continuation)
            Task { @MainActor in once.resume(await work()) }
            DispatchQueue.global().asyncAfter(deadline: .now() + max(0, seconds)) { once.resume(nil) }
        }
    }

    /// The files the preflight reads (the helper's note, the profile's servers from its configuration, its last known
    /// address), read on another thread within the time left; nil when that is over first.
    struct PreflightFiles: Sendable {
        var noted: String?
        var servers: [String]
    }

    private func repairWithin(
        _ p: Profile, knownAddress: String?, destination: ProfileDestination?, remaining: @escaping () -> TimeInterval,
        found: RouteFindings
    ) async -> (left: [ServerRouteLeftBehind], seen: [ServerRoute]) {
        guard let dead = await leftBehindRoutes(remaining()), !dead.isEmpty, remaining() > 0 else { return ([], []) }
        let files = Unchecked((store, p, destination))
        let read = await ServerRouteLeftBehind.within(remaining()) { () -> PreflightFiles? in
            let (store, p, destination) = files.value
            let known = knownAddress ?? destination.flatMap { LastKnownAddress.read(p, destination: $0, store: store)?.address }
            return PreflightFiles(
                noted: RoutesNotRecordedNote.read(p.id, store: store),
                servers: ServerHosts.of(p, store: store) + (known.flatMap(IPAddress.init).map { [$0.description] } ?? []))
        }
        guard let read else { return ([], []) }
        var kept: [String: String] = [:]
        var removed: Set<String> = []
        var answer = HelperAnswer.notAsked
        var omitted = false
        // Linux: PassTunnel records and reports routes there, and removes none: nothing is asked.
        if removesRoutes, remaining() - Self.routeReportReserve >= Self.routeRepairFloor {
            // The note's token already recorded for the profile (also by another process): acknowledged, said once.
            let noted = read.noted
            // The time left, taken right before the request goes, less what reporting a route still there takes.
            let time = remaining() - Self.routeReportReserve
            let request = HelperRequest.removeSessionRoutes(profileID: p.id, timeout: time, acknowledged: noted)
            let response: HelperResponse?
            do {
                let helper = self.helper
                response = try await Self.withinBudget(time) { try await helper.perform(request, timeout: time) }
            } catch HelperClientError.timeout {
                response = nil
                answer = .timedOut
            } catch {
                response = nil
                answer = .unavailable
            }
            if let response, !response.ok { answer = .refused }
            if let response, response.ok {
                answer = .answered
                omitted = (response.routesOmitted ?? 0) > 0
                for route in response.removedRoutes ?? [] {
                    removed.insert(route.identity)
                    if route.isHost {
                        found.add(.serverRouteRemoved(address: route.address, gateway: route.gateway, interface: route.interface))
                    } else {
                        found.add(
                            .networkRouteRemoved(
                                network: "\(route.address)/\(route.prefixLength)", gateway: route.gateway, interface: route.interface))
                    }
                }
                for entry in response.keptRoutes ?? [] { kept[entry.route.identity] = entry.reason }
                if let token = response.routesNotRecorded, token != noted { found.addNote(token: token) }
            }
        }
        // What is there now, whatever the helper did or said; with no time left the first reading, less what the
        // helper said it removed.
        let first = dead.filter { !removed.contains($0.identity) }
        let now = remaining() >= Self.routeRepairFloor ? (await leftBehindRoutes(remaining()) ?? first) : first
        let hosts = now.filter(\.isHost)
        guard !hosts.isEmpty else { return ([], []) }
        let mine = await ServerHosts.matching(hosts, hosts: read.servers, resolve: resolveServerName, remaining: remaining)
        // Past the budget the caller has gone on: nothing more is said.
        guard remaining() > 0 else { return ([], []) }
        let left = mine.map { route in
            let reason =
                removesRoutes
                ? Self.notRemovedReason(answer, kept: kept[route.identity], omitted: omitted)
                : Self.notRemovedReason(.answered, kept: KeptRoute.Reason.notSupportedHere)
            found.add(.serverRouteLeftBehind(address: route.address, gateway: route.gateway, interface: route.interface, reason: reason))
            return ServerRouteLeftBehind(route, notRemoved: reason)
        }
        return (left, hosts)
    }

    /// Runs `work` and returns what it gives, or throws `HelperClientError.timeout` once `seconds` pass first; the caller
    /// is never held up longer, whatever `work` does (it goes on, unawaited, and its result is dropped).
    nonisolated static func withinBudget<T: Sendable>(
        _ seconds: TimeInterval, _ work: @escaping @Sendable () async throws -> T
    ) async throws -> T {
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<T, Error>) in
            let once = OnceContinuation(continuation)
            Task.detached {
                do { once.resume(.success(try await work())) } catch { once.resume(.failure(error)) }
            }
            DispatchQueue.global().asyncAfter(deadline: .now() + max(0, seconds)) {
                once.resume(.failure(HelperClientError.timeout(seconds)))
            }
        }
    }

    /// Whether an OpenVPN launch's `--route-up` only records routes (#325), known from where the session runs, never from
    /// its log: on the Mac every launch's DNS hook is `--dns-updown` and `--route-up`, when there is one, is the route
    /// hook; on Linux OpenVPN 2.6's `--route-up` is the DNS hook (`VPNLog.setupProblem`). Replaced in tests.
    var routeUpOnlyRecords = ConnectionManager.removesRoutesHere

    /// Whether the helper removes routes here (#325): the Mac's does; on Linux PassTunnel only reports them.
    #if os(Linux)
    static let removesRoutesHere = false
    #else
    static let removesRoutesHere = true
    #endif

    /// What became of the request to the helper (`repairServerRoutes`).
    enum HelperAnswer: Equatable {
        case answered
        /// No time was left to ask.
        case notAsked
        /// It did not answer within the time left (`HelperClientError.timeout`).
        case timedOut
        /// It could not be asked: not installed or not running, another version, or no reply that could be read.
        case unavailable
        /// It answered and did not do it (`ok: false`, such as a request that waited too long).
        case refused
    }

    /// Why the helper did not remove a route, in the user's language: what it said of it (`KeptRoute.Reason`), that it
    /// has no record of it, or why it gave no answer (`HelperAnswer`).
    /// `omitted`: the reply left routes out, so one it does not name may be one of them.
    static func notRemovedReason(_ answer: HelperAnswer, kept: String?, omitted: Bool = false) -> String {
        switch answer {
        case .answered: break
        case .notAsked, .timedOut: return String(localized: "PassTunnel’s helper did not answer in time")
        case .unavailable: return String(localized: "PassTunnel’s helper could not be asked")
        case .refused: return String(localized: "PassTunnel’s helper turned the request down")
        }
        switch kept {
        case nil where omitted: return String(localized: "PassTunnel’s helper did not say what it did with it")
        case nil: return String(localized: "no record shows that a PassTunnel session added it, so PassTunnel leaves it to you")
        case KeptRoute.Reason.notDead?: return String(localized: "PassTunnel’s record has it, but whether it leads nowhere could not be established")
        case KeptRoute.Reason.ambiguous?: return String(localized: "more than one route leads there, so PassTunnel leaves them to you")
        case KeptRoute.Reason.notSupportedHere?: return String(localized: "PassTunnel does not remove routes on this computer")
        case KeptRoute.Reason.unreadable?: return String(localized: "the routing table could not be read")
        case KeptRoute.Reason.outOfTime?: return String(localized: "PassTunnel’s helper did not answer in time")
        case KeptRoute.Reason.sessionRunning?: return String(localized: "a session of its profile is running, so PassTunnel leaves it")
        default: return String(localized: "removing it failed")
        }
    }

    /// `HostResolver`, off the actor, for at most `timeout` seconds (and never more than 3).
    nonisolated static func lookUp(_ name: String, timeout: TimeInterval) async -> [IPAddress] {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                continuation.resume(returning: HostResolver.addresses(of: name, timeout: min(3, max(0.1, timeout))))
            }
        }
    }

    /// The log a failure is explained with. OpenVPN's is read whole (the helper keeps it under
    /// `HelperCore.maxLogBytes`): that the server answered can be further back than `VPNLog.read` goes.
    private func runLog(_ id: String, _ type: VPNType?) -> String {
        VPNLog.read(store.logURL(id), maxBytes: type == .openvpn ? HelperCore.maxLogBytes : VPNLog.maxReadBytes)
    }

    /// The server was never reached, as its log tells: `hostNotFound`, or `serverUnreachable` with the
    /// tool's reason; after `timeout` seconds also when the tool tried and nothing answered. nil when the
    /// log tells otherwise (or nothing).
    private func unreached(_ p: Profile, log: String, timeout: TimeInterval? = nil) -> PTError? {
        let log = p.type == .openvpn ? runLog(p.id, p.type) : log
        let tail = VPNLog.tail(log)
        let verdict = VPNLog.verdict(log)
        switch verdict?.kind {
        case .hostNotFound?: return .hostNotFound(server: serverAddress(p), log: tail)
        case .unreachable?:
            // A connection that failed on this computer is told as such (#325); the kind, and so a retry, is `verdict`'s.
            return .serverUnreachable(server: serverAddress(p), reason: VPNLog.localReason(log) ?? verdict?.reason ?? "", log: tail)
        default: break
        }
        guard let timeout, verdict == nil, !VPNLog.credentialsSent(log), VPNLog.attempted(log) else { return nil }
        // A packet that could not leave this computer is told as such (#325), also when the time ran out on that try; not
        // when a later try was under way then.
        let local = VPNLog.localReason(log, finalTryOnly: true)
        return .serverUnreachable(
            server: serverAddress(p), reason: local ?? String(localized: "no answer within \(Int(timeout)) seconds"), log: tail)
    }

    /// Why a tool that stopped on its own (`exited`) or showed a fatal error ended: dyld did not let it
    /// start on this macOS (`toolUnsupported`, only once it is gone: dyld aborts it), the server was not
    /// reached (`unreached`), else `connectFailed`.
    private func ended(_ p: Profile, log: String, exited: Bool) -> PTError {
        if exited, let reason = VPNLog.toolLoadFailure(log) { return .toolUnsupported(reason: reason, log: VPNLog.tail(log)) }
        return unreached(p, log: log) ?? .connectFailed(VPNLog.tail(log))
    }

    /// `serverAddress` of the profile an attempt read, "" before it read one.
    private func serverAddress(of p: Profile?) -> String { p.map { serverAddress($0) } ?? "" }

    /// "vpn.example.com:1194", "[2001:db8::1]:443": the server a connect goes to; "" when unknown.
    private func serverAddress(_ p: Profile) -> String {
        guard case let .connecting(host, port, _) = connectingEvent(p), !host.isEmpty else { return "" }
        let name = host.contains(":") ? "[\(host)]" : host
        return port.map { "\(name):\($0)" } ?? name
    }

    /// Polls until `p` is connected: its tunnel address, since when, and for OpenVPN the server address its management
    /// interface reports (empty when it gives none). When `owned` is false (a session another process started), the
    /// session is never stopped here.
    private func waitUntilConnected(
        _ p: Profile, token: Int, socketPath: String, pid: Int32?,
        owned: Bool = true, onConnecting: (() -> Void)? = nil
    ) async throws -> (ip: String, since: Date?, server: String?) {
        let id = p.id
        let timeout: TimeInterval
        switch p.type {
        case .openvpn: timeout = timing.openVPNTimeout
        case .forti: timeout = timing.fortiTimeout
        case .anyconnect, .globalprotect: timeout = timing.anyConnectTimeout
        case .code: throw PTError.codeOnlyProfile(id)
        }
        let started = clock.now()
        var notifyConnecting = onConnecting
        var lastProcessCheck = started
        let logURL = store.logURL(id)
        // The activity of a session another process started is that process's to record.
        var accepted = false
        func noteAccepted() {
            guard owned, !accepted else { return }
            accepted = true
            record(id, .authAccepted)
        }

        while true {
            try checkToken(id, token)
            let log = VPNLog.read(logURL)
            if p.type.usesOpenConnect {
                // The sign-in is over (`signIn` recorded it accepted). Up or failed is what the helper reads in
                // the hook's record; the log only gives the address shown and the failure's tail.
                if let r = try? await helper.perform(.status, timeout: timing.helperTimeout), r.ok {
                    try checkToken(id, token)
                    guard (r.running ?? [:])[id] != nil else {
                        if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                        throw anyConnectEnded(VPNLog.read(logURL))
                    }
                    let tunnel = r.tunnels?[id]
                    if let tunnel { tunnelStates[id] = tunnel }
                    if tunnel?.state == .failed {
                        if owned { await stopQuietly(id) }
                        throw PTError.setupFailed(reason: tunnel?.reason ?? "", log: VPNLog.tail(VPNLog.read(logURL)))
                    }
                    if let tunnel, tunnel.isUp {
                        return (VPNLog.openConnectAddress(VPNLog.read(logURL), interface: tunnel.interface), clock.now(), nil)
                    }
                }
            } else {
                if p.type == .forti, let error = VPNLog.clientCertificateError(log) {
                    if owned { await stopQuietly(id) }
                    throw error
                }
                if VPNLog.isAuthFailure(log) {
                    if owned { await stopQuietly(id) }
                    throw PTError.authFailed(VPNLog.tail(log))
                }
                if VPNLog.isFatal(log) {
                    if owned { await stopQuietly(id) }
                    throw ended(p, log: log, exited: false)
                }
                try await checkSetup(p, log: log, owned: owned)
                if VPNLog.authAccepted(log) { noteAccepted() }
            }
            switch p.type {
            case .openvpn:
                if let s = await managementState(id, socketPath: socketPath, pid: pid)?.state {
                    try checkToken(id, token)
                    if s.isConnected {
                        // Routes and DNS are set up before CONNECTED: their errors are in the log by now.
                        try await checkSetup(p, log: VPNLog.read(logURL), owned: owned)
                        noteAccepted()
                        return (s.localIP.isEmpty ? s.localIPv6 : s.localIP, s.since, s.remoteIP)
                    }
                    if s.name == "RECONNECTING" && s.detail.lowercased().contains("auth") {
                        if owned { await stopQuietly(id) }
                        throw PTError.authFailed(VPNLog.tail(VPNLog.read(logURL)))
                    }
                    // Past the sign-in: the server is sending the tunnel settings.
                    if ["GET_CONFIG", "ASSIGN_IP", "ADD_ROUTES"].contains(s.name) { noteAccepted() }
                    setState(id, Self.map(s))
                }
            case .forti:
                if fortiIsConnected(p, log: log) {
                    noteAccepted()
                    return (VPNLog.fortiAddress(log) ?? "", clock.now(), nil)
                }
            case .anyconnect, .globalprotect:
                break  // above
            case .code:
                throw PTError.codeOnlyProfile(id)  // never started (`checkConnectable`)
            }

            let now = clock.now()
            if now.timeIntervalSince(lastProcessCheck) >= timing.processCheckInterval {
                lastProcessCheck = now
                if let r = try? await helper.perform(.status, timeout: timing.helperTimeout), r.ok,
                    (r.running ?? [:])[id] == nil
                {
                    try checkToken(id, token)
                    // Stopped by a disconnect in another process (app ↔ CLI): a cancel, not a failure.
                    if hasUserStoppedMarker(id) { throw PTError.connectCancelled }
                    let final = VPNLog.read(logURL)
                    if p.type.usesOpenConnect { throw anyConnectEnded(final) }
                    if p.type == .forti, let error = VPNLog.clientCertificateError(final) { throw error }
                    if VPNLog.isAuthFailure(final) { throw PTError.authFailed(VPNLog.tail(final)) }
                    throw ended(p, log: final, exited: true)
                }
            }
            if clock.now().timeIntervalSince(started) >= timeout {
                if owned { await stopQuietly(id) }
                // Cisco AnyConnect, Palo Alto GlobalProtect: the sign-in reached the server already.
                if p.type.usesOpenConnect {
                    if let error = VPNLog.openConnectTLSFailure(VPNLog.read(logURL), tunnel: true) { throw error }
                    throw PTError.connectTimeout(Int(timeout))
                }
                throw unreached(p, log: VPNLog.read(logURL), timeout: timeout) ?? PTError.connectTimeout(Int(timeout))
            }
            notifyConnecting?()
            notifyConnecting = nil
            do { try await clock.sleep(timing.connectCheckInterval) } catch { throw PTError.connectCancelled }
        }
    }

    /// Why the tunnel run of a Cisco AnyConnect or Palo Alto GlobalProtect session ended before it was up: dyld stopped it
    /// (`toolUnsupported`; its line comes first, before the tool could write anything), else `connectFailed`
    /// with the log's tail (the server ended the session, the cookie was refused, the helper stopped a set-up
    /// that failed or took too long).
    private func anyConnectEnded(_ log: String) -> PTError {
        if let error = VPNLog.openConnectTLSFailure(log, tunnel: true) { return error }
        if let reason = VPNLog.toolLoadFailure(log) { return .toolUnsupported(reason: reason, log: VPNLog.tail(log)) }
        return .connectFailed(VPNLog.tail(log))
    }

    /// An OpenVPN session whose DNS hook or all-traffic routes failed is unusable (another VPN is in
    /// the way): stop it (when ours) and fail instead of reporting it connected. On Linux the same for a
    /// FortiGate session whose DNS passtunneld could not set (it ends the session itself as well).
    private func checkSetup(_ p: Profile, log: String, owned: Bool) async throws {
        guard p.type == .openvpn || Self.daemonSetsFortiDNS, let problem = VPNLog.setupProblem(log, routeUpOnlyRecords: routeUpOnlyRecords),
            problem.allTraffic
        else {
            return
        }
        if owned { await stopQuietly(p.id) }
        throw PTError.setupFailed(reason: problem.reason, log: VPNLog.tail(log))
    }

    /// Linux: passtunneld sets a FortiGate session's DNS itself (docs/LINUX.md, "DNS"); on the Mac
    /// openfortivpn does, and nothing is waited for.
    #if os(Linux)
    static let daemonSetsFortiDNS = true
    #else
    static let daemonSetsFortiDNS = false
    #endif

    /// A FortiGate session is connected once openfortivpn's tunnel is up and, where passtunneld sets the
    /// DNS of a profile with `set_dns`, once it said how that went.
    func fortiIsConnected(_ p: Profile, log: String) -> Bool {
        guard VPNLog.fortiIsUp(log) else { return false }
        return !(Self.daemonSetsFortiDNS && p.setDNS) || VPNLog.fortiDNSSettled(log)
    }

    private func checkToken(_ id: String, _ token: Int) throws {
        if actionToken[id] != token { throw PTError.connectCancelled }
    }

    private func stopQuietly(_ id: String) async {
        _ = try? await helper.perform(.stop(profileID: id), timeout: timing.stopTimeout)
    }

    // MARK: drops and auto-reconnect

    /// True when the profile may be reconnected without asking: enabled, unattended, secrets present.
    public func canAutoReconnect(_ p: Profile) -> Bool {
        guard p.autoReconnect, p.unattended else { return false }
        if p.clientIdentity != nil && !Secrets.has(p.id, .identity) { return false }
        if p.passwordMode == .keychain && !Secrets.has(p.id, .password) { return false }
        if p.otpMode == .totp && !Secrets.has(p.id, .totp) { return false }
        return true
    }

    /// `afterWake`: the drop was found right after the Mac woke up; reconnect at once, or, for a profile
    /// that requires a confirmation to connect, ask the user (`droppedWhileAsleep`) rather than prompt.
    private func handleDrop(_ p: Profile, afterWake: Bool) {
        // What the helper said about the Mac's DNS when the session ended, if it is in the log by now.
        defer { recordDNSNotes(p.id) }
        let willReconnect = canAutoReconnect(p)
        if afterWake && willReconnect && vault.requiresConfirmation(p) {
            endSessionSecrets(p.id)
            record(p.id, .linkDropped(willReconnect: false))
            events.send(.droppedWhileAsleep(profileID: p.id))
            return
        }
        if willReconnect && stopsForChangedDestination(p) {
            record(p.id, .linkDropped(willReconnect: false))
            return
        }
        record(p.id, .linkDropped(willReconnect: willReconnect))
        events.send(.dropped(profileID: p.id, willReconnect: willReconnect))
        if willReconnect { scheduleReconnect(p.id, immediate: afterWake) } else { endSessionSecrets(p.id) }
    }

    /// Cancels a pending automatic reconnect and the retries of an unreachable server (any manual action
    /// does this).
    public func cancelReconnect(_ id: String) {
        reconnectGen[id, default: 0] += 1
        reconnectTasks.removeValue(forKey: id)?.cancel()
        reconnecting[id] = nil
        endRetry(id, .cancelled)
    }

    private func scheduleReconnect(_ id: String, immediate: Bool) {
        cancelReconnect(id)
        let gen = reconnectGen[id]!
        let first = immediate ? 0 : (timing.reconnectDelays.first ?? 0)
        reconnecting[id] = ReconnectInfo(
            attempt: 1, maxAttempts: timing.reconnectDelays.count,
            at: clock.now().addingTimeInterval(first))
        reconnectTasks[id] = Task { [weak self] in
            await self?.runReconnect(id, gen: gen, immediate: immediate)
        }
    }

    private func runReconnect(_ id: String, gen: Int, immediate: Bool) async {
        let delays = timing.reconnectDelays
        var reason = ""
        var unreachableTries = 0  // of the attempts in a row that found the server unreachable
        defer {
            if reconnectGen[id] == gen {
                reconnecting[id] = nil
                reconnectTasks[id] = nil
            }
        }
        for (i, delay) in delays.enumerated() {
            guard reconnectGen[id] == gen, !stoppedElsewhere(id) else { return }
            let wait = (i == 0 && immediate) ? 0 : delay
            reconnecting[id] = ReconnectInfo(
                attempt: i + 1, maxAttempts: delays.count,
                at: clock.now().addingTimeInterval(wait))
            // After a failed attempt; before the first one, the drop says it reconnects.
            if i > 0 && wait > 0 { record(id, .nextTry(at: clock.now().addingTimeInterval(wait))) }
            do { try await clock.sleep(wait) } catch { return }
            // Stopped in another process during the wait: no attempt (it would remove the stop's marker).
            guard reconnectGen[id] == gen, !stoppedElsewhere(id) else { return }
            if state(id).isConnected {
                events.send(.reconnected(profileID: id))
                return
            }
            record(id, .reconnecting(attempt: i + 1, of: delays.count))
            do {
                try await performConnect(id, given: [:], interactive: false)
                guard reconnectGen[id] == gen else { return }
                if state(id).isConnected {
                    events.send(.reconnected(profileID: id))
                    return
                }
            } catch {
                guard reconnectGen[id] == gen else { return }
                if error is DestinationChangedError { return reportChangedDestination(id) }
                reason = error.localizedDescription
                unreachableTries = failures[id]?.kind == .unreachable ? unreachableTries + (failures[id]?.tries ?? 1) : 0
                if !Self.isRetryable(error) { break }
            }
        }
        guard reconnectGen[id] == gen else { return }
        // A server that does not answer is tried on (decision D-7); the session's secrets stay for it.
        if beginRetryIfUnreachable(id, afterDrop: true, tries: unreachableTries) { return }
        endSessionSecrets(id)
        events.send(.reconnectFailed(profileID: id, reason: reason))
    }

    /// The session's secrets were dropped because the destination changed and connecting needs a
    /// confirmation: tells the user (`destinationChanged`) instead of reconnecting. Returns true then.
    /// `stillConnected`: the health check asked, the tunnel was not stopped.
    private func stopsForChangedDestination(_ p: Profile, stillConnected: Bool = false) -> Bool {
        guard changedDestinations.contains(p.id), vault.requiresConfirmation(p) else { return false }
        reportChangedDestination(p.id, stillConnected: stillConnected)
        return true
    }

    private func reportChangedDestination(_ id: String, stillConnected: Bool = false) {
        endSessionSecrets(id)
        changedDestinations.remove(id)
        events.send(.destinationChanged(profileID: id, stillConnected: stillConnected))
    }

    /// Wrong credentials or missing secrets will not fix themselves; retrying could lock the account.
    static func isRetryable(_ error: Error) -> Bool {
        if error is ClientIdentity.Failure || error is DestinationChangedError || error is ProtectionKeyMismatch || error is ProtectionKeyUnusable
            || error is KeychainItemNotReplaced || error is SecretStoreUnavailable
        {
            return false
        }
        switch error as? PTError {
        case .authFailed, .missingPassword, .missingTOTPSecret, .missingCredential, .missingConfig,
            .missingHost, .usernameTooLong, .invalidSecret, .profileNotFound, .otherVPNActive, .setupFailed,
            .userConfirmationCancelled, .userConfirmationFailed, .confirmationRequired, .protectedSecretUnreadable,
            .protectionUnavailable, .anyConnectRequiresMacOS, .anyConnectToolUnavailable, .globalProtectRequiresMacOS,
            .globalProtectToolUnavailable,
            .hostScanRequired, .ssoRequired, .gatewayCertificateRejected,
            .serverCertificateRejected, .signInNeedsMoreAnswers, .signInUnusable, .hostNotFoundAfterSignIn:
            return false
        default:
            return true
        }
    }

    // MARK: unreachable server

    /// The retries of each profile, shared through its directory for the CLI and the MCP server.
    static let sharedRetryFile = ".retry"

    struct SharedRetry: Codable, Equatable {
        var writer: Int32  // the process that runs the retries; ignored once that is gone
        var retry: UnreachableRetry
    }

    /// With `retriesUnreachable`, after a connect or a drop's reconnects that ended `unreachable` (the
    /// server never answered, so nothing was sent): tries it again every `unreachableRetryDelay` seconds,
    /// at most `unreachableMaxTries` times. `host_not_found`, a rejected sign-in and any other failure are
    /// not retried. `afterDrop`: the end is reported as the reconnect's (`reconnected`,
    /// `reconnectFailed`). `tries`: the tries that already found it unreachable (default: the failure's).
    @discardableResult
    private func beginRetryIfUnreachable(_ id: String, afterDrop: Bool, tries: Int? = nil) -> Bool {
        guard retriesUnreachable, let failure = failures[id], failure.kind == .unreachable, unreachableRetries[id] == nil,
            !hasUserStoppedMarker(id)
        else { return false }
        retryGen[id, default: 0] += 1
        if afterDrop { retryAfterDrop.insert(id) } else { retryAfterDrop.remove(id) }
        setRetry(
            id,
            UnreachableRetry(
                tries: max(1, tries ?? failure.tries ?? 1), maxTries: max(1, timing.unreachableMaxTries),
                firstFailedAt: failure.at, lastFailedAt: failure.at))
        scheduleRetry(id, after: timing.unreachableRetryDelay)
        return true
    }

    /// The next try after `delay` seconds, or the end after the last one. While offline nothing is
    /// scheduled: the try waits for the network (`networkChanged`).
    private func scheduleRetry(_ id: String, after delay: TimeInterval) {
        guard var retry = unreachableRetries[id] else { return }
        retryWaits.removeValue(forKey: id)?.cancel()
        guard retry.tries < retry.maxTries else { return endRetry(id, .failed) }
        retryGen[id, default: 0] += 1
        retry.waitingForNetwork = networkStatus.online == false
        guard !retry.waitingForNetwork else {
            retry.nextTryAt = nil
            return setRetry(id, retry)
        }
        let at = clock.now().addingTimeInterval(delay)
        retry.nextTryAt = at
        setRetry(id, retry)
        if delay > 0 { record(id, .nextTry(at: at)) }
        let gen = retryGen[id]!
        let clock = self.clock
        retryWaits[id] = Task { [weak self] in
            do { try await clock.sleep(delay) } catch { return }
            guard let self, self.retryGen[id] == gen else { return }
            self.retryWaits[id] = nil
            await self.runRetry(id, gen: gen)
        }
    }

    /// "Try now": the next try of `id` starts at once (it counts like the others), also while offline.
    /// False when there are no retries or a try is under way.
    @discardableResult
    public func retryNow(_ id: String) -> Bool {
        guard unreachableRetries[id] != nil, !retryRunning.contains(id) else { return false }
        retryWaits.removeValue(forKey: id)?.cancel()
        retryGen[id, default: 0] += 1
        let gen = retryGen[id]!
        Task { await self.runRetry(id, gen: gen, anyNetwork: true) }
        return true
    }

    /// One try: a connect that never asks (`interactive: false`: a protected profile uses the secrets its
    /// session or the reuse window holds, else it stops with `confirmationRequired`) and sends a fresh
    /// code (the code of a try that never reached the server is given back, `noteFailure`).
    private func runRetry(_ id: String, gen: Int, anyNetwork: Bool = false) async {
        guard retryGen[id] == gen, var retry = unreachableRetries[id], !retryRunning.contains(id) else { return }
        if stoppedElsewhere(id) { return endRetry(id, .cancelled) }
        if state(id).isConnected { return endRetry(id, .connected) }
        retry.nextTryAt = nil
        retry.waitingForNetwork = !anyNetwork && networkStatus.online == false
        setRetry(id, retry)
        guard !retry.waitingForNetwork else { return }
        retryRunning.insert(id)
        do {
            try await performConnect(id, given: [:], interactive: false)
            retryRunning.remove(id)
            guard retryGen[id] == gen else { return }
            endRetry(id, state(id).isConnected ? .connected : .cancelled)
        } catch {
            retryRunning.remove(id)
            guard retryGen[id] == gen, var retry = unreachableRetries[id] else { return }
            if error is DestinationChangedError && retryAfterDrop.contains(id) {
                endRetry(id, .cancelled)
                return reportChangedDestination(id)
            }
            guard let failure = failures[id], failure.kind == .unreachable else { return endRetry(id, .failed) }
            retry.tries = failure.tries ?? retry.tries + 1
            retry.lastFailedAt = failure.at
            setRetry(id, retry)
            let restarted = retryNetworkChanged.remove(id) != nil
            scheduleRetry(id, after: restarted ? timing.networkSettleDelay : timing.unreachableRetryDelay)
        }
    }

    private enum RetryEnd { case connected, failed, cancelled }

    private func endRetry(_ id: String, _ end: RetryEnd) {
        guard unreachableRetries[id] != nil else { return }
        retryGen[id, default: 0] += 1
        retryWaits.removeValue(forKey: id)?.cancel()
        retryNetworkChanged.remove(id)
        setRetry(id, nil)
        guard retryAfterDrop.remove(id) != nil else { return }
        switch end {
        case .connected:
            events.send(.reconnected(profileID: id))
        case .failed:
            endSessionSecrets(id)
            events.send(.reconnectFailed(profileID: id, reason: lastError[id] ?? ""))
        case .cancelled:
            break
        }
    }

    /// A new network path (kept in `networkStatus`). Online again, or on another network, the retries
    /// start over: their count from zero, the next try after `networkSettleDelay`. Offline, they wait.
    func networkChanged(_ new: NetworkStatus) {
        let old = networkStatus
        guard new != old else { return }
        networkStatus = new
        guard old.online != nil else { return }  // the first answer, not a change
        for id in Array(unreachableRetries.keys) {
            guard var retry = unreachableRetries[id] else { continue }
            if new.online == false {
                guard !retryRunning.contains(id) else { continue }
                retryWaits.removeValue(forKey: id)?.cancel()
                retryGen[id, default: 0] += 1
                retry.nextTryAt = nil
                retry.waitingForNetwork = true
                setRetry(id, retry)
                continue
            }
            retry.tries = 0
            setRetry(id, retry)
            if retryRunning.contains(id) {
                retryNetworkChanged.insert(id)
            } else {
                scheduleRetry(id, after: timing.networkSettleDelay)
            }
        }
    }

    private func sharedRetryURL(_ id: String) -> URL { store.dir(id).appendingPathComponent(Self.sharedRetryFile) }

    /// Publishes the retries of `id` and shares them through its directory (nil: they ended).
    private func setRetry(_ id: String, _ retry: UnreachableRetry?) {
        if unreachableRetries[id] != retry { unreachableRetries[id] = retry }
        guard let retry else { return removeSharedRetry(id) }
        guard FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
        try? JSONCoding.write(SharedRetry(writer: getpid(), retry: retry), to: sharedRetryURL(id), mode: 0o600)
    }

    private func removeSharedRetry(_ id: String) {
        try? FileManager.default.removeItem(at: sharedRetryURL(id))
    }

    /// The retries of `id`: this manager's, else those another live process (the app) shares.
    public func unreachableRetry(_ id: String) -> UnreachableRetry? {
        if let own = unreachableRetries[id] { return own }
        guard let shared = try? JSONCoding.read(SharedRetry.self, from: sharedRetryURL(id)), shared.writer != getpid(),
            kill(shared.writer, 0) == 0 || errno == EPERM
        else { return nil }
        return shared.retry
    }

    /// "Copy details" of the last failure of `id`: a plain-text summary for the user's IT team (no
    /// password, code or user name; the tool's reason redacted as the log is). nil without a failure.
    public func failureDetails(_ id: String, app: AppInfo = .current) -> FailureDetails? {
        guard let p = try? store.get(id), let failure = failures[id] else { return nil }
        var server = serverAddress(p)
        if case let .connecting(_, _, transport) = connectingEvent(p), !server.isEmpty { server += " (\(transport.uppercased()))" }
        return FailureDetails(
            profileName: p.name, server: server, failure: AutomationService.redacted(failure, id: id),
            retry: unreachableRetry(id), network: networkStatus, app: app, at: clock.now())
    }

    // MARK: health

    /// Probes `healthHost` of every connected profile once.
    public func runHealthChecks() async {
        let candidates = store.list().filter {
            state($0.id).isConnected && !isBusy($0.id) && !$0.healthHost.trimmingCharacters(in: .whitespaces).isEmpty
        }
        for p in candidates { await checkHealth(p) }
    }

    private func checkHealth(_ p: Profile) async {
        let id = p.id
        let result = await healthProbe(p.healthHost)
        guard state(id).isConnected, !isBusy(id) else { return }
        if result.ok {
            healthFailures[id] = 0
            health[id] = .reachable(ms: result.ms)
            if outage.remove(id) != nil {
                forcedReconnectDone.remove(id)
                events.send(.reachableAgain(profileID: id))
            }
            return
        }
        let failures = (healthFailures[id] ?? 0) + 1
        healthFailures[id] = failures
        guard failures >= timing.healthFailuresForOutage else {
            if health[id] == nil { health[id] = .unknown }
            return
        }
        health[id] = .unreachable
        if outage.insert(id).inserted {
            events.send(.unreachable(profileID: id))
        }
        if canAutoReconnect(p), forcedReconnectDone.insert(id).inserted, !stopsForChangedDestination(p, stillConnected: true) {
            forceReconnect(id)
        }
    }

    /// Stop + connect once, not reported as a drop. Cancelled by any manual action.
    private func forceReconnect(_ id: String) {
        cancelReconnect(id)
        let gen = reconnectGen[id]!
        reconnectTasks[id] = Task { [weak self] in
            guard let self else { return }
            defer { if self.reconnectGen[id] == gen { self.reconnectTasks[id] = nil } }
            self.actionToken[id, default: 0] += 1
            self.sessionActive.remove(id)
            self.begin(id)
            _ = try? await self.helper.perform(.stop(profileID: id), timeout: self.timing.stopTimeout)
            self.end(id)
            guard self.reconnectGen[id] == gen else { return }
            self.setState(id, .disconnected)
            self.record(id, .reconnecting(attempt: 1, of: 1))
            do {
                try await self.performConnect(id, given: [:], interactive: false)
                guard self.reconnectGen[id] == gen else { return }
                self.events.send(.reconnected(profileID: id))
            } catch {
                guard self.reconnectGen[id] == gen else { return }
                if error is DestinationChangedError { return self.reportChangedDestination(id) }
                if self.beginRetryIfUnreachable(id, afterDrop: true) { return }
                self.endSessionSecrets(id)  // the session is over, as after a drop's last reconnect
                self.events.send(.reconnectFailed(profileID: id, reason: error.localizedDescription))
            }
        }
    }

    // MARK: sleep / wake

    /// Remembers what is connected and forgets every confirmation: whoever is at the Mac after it
    /// wakes up confirms again.
    public func handleWillSleep() {
        connectedBeforeSleep = Set(states.filter { $0.value.isConnected }.map(\.key))
        sleeping = true
        vault.reset()
    }

    /// Polls after `wakeDelay`, probes health and reconnects eligible profiles that were connected
    /// before sleep. Profiles that require a confirmation to connect are not reconnected: the user
    /// gets `droppedWhileAsleep` and reconnects (and confirms) from there.
    public func handleDidWake() async {
        try? await clock.sleep(timing.wakeDelay)
        sleeping = false
        let before = connectedBeforeSleep
        connectedBeforeSleep = []
        var asked = Set<String>()
        let sub = events.sink { event in
            if case .droppedWhileAsleep(let id) = event { asked.insert(id) }
        }
        await refresh(wakeIDs: before)
        sub.cancel()
        await runHealthChecks()
        for id in before where state(id) == .disconnected && reconnectTasks[id] == nil && !isBusy(id) {
            guard let p = try? store.get(id), canAutoReconnect(p), !hasUserStoppedMarker(id) else { continue }
            if vault.requiresConfirmation(p) {
                endSessionSecrets(id)
                if !asked.contains(id) { events.send(.droppedWhileAsleep(profileID: id)) }
                continue
            }
            scheduleReconnect(id, immediate: true)
        }
    }

    // MARK: session limit

    private func checkSessionLimit(_ p: Profile, start: Date) {
        guard p.sessionLimitMin > 0, sessionWarned[p.id] != start else { return }
        let notify = preferences().sessionNotifyMin
        guard notify > 0, notify < p.sessionLimitMin else { return }
        let remaining = Double(p.sessionLimitMin) - clock.now().timeIntervalSince(start) / 60
        guard remaining <= Double(notify), remaining > 0 else { return }
        sessionWarned[p.id] = start
        events.send(.sessionEnding(profileID: p.id, minutes: Int(remaining.rounded(.up))))
    }

    // MARK: clock

    /// `profiles/<id>/clock.json`: the profile's last clock measurement (`ClockOffset`), for the other
    /// processes (the app, the CLI's `diagnose`).
    static let clockFile = "clock.json"

    /// After a FortiGate rejected a sign-in this manager sent: one request to the gateway for its time
    /// (`ServerClock`), in the background. The result is kept for the profile (`clockOffsets`,
    /// `clock.json`) and added to the failure if that is still the profile's last one. Never at launch,
    /// never for OpenVPN (its servers tell no reliable time).
    private func checkGatewayClock(_ id: String, after failure: ConnectionFailure) {
        guard let p = try? store.get(id), p.type == .forti else { return }
        let host = p.host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard FortiConfig.isValidHost(host) else { return }
        let port = p.port
        let pin = TLSFingerprint.normalize(p.trustedCert)
        let checker = serverClock
        clockCheckSeq += 1
        let seq = clockCheckSeq
        clockChecks[id] = (
            seq,
            Task { [weak self] in
                let measured = try? await checker.gateway(host: host, port: port, trustedCert: pin, timeout: ServerClock.gatewayTimeout)
                guard let self else { return }
                if self.clockChecks[id]?.seq == seq { self.clockChecks[id] = nil }
                guard let measured else { return }
                self.noteClock(id, measured)
                if self.failures[id] == failure { self.failures[id]?.clock = measured }
            }
        )
    }

    /// Returns once the clock check started after `id`'s last rejected sign-in has finished (at most
    /// `ServerClock.gatewayTimeout`), so a failure reported right after it carries the measurement.
    public func clockCheckFinished(_ id: String) async {
        await clockChecks[id]?.task.value
    }

    /// On request only (the app's Check button, `diagnose --check-clock`): asks the time server
    /// (`ServerClock.timeServer`). The result is also added to each rejected sign-in's failure that has
    /// no newer measurement.
    public func checkClock() async throws -> ClockOffset {
        let measured = try await serverClock.timeServer(timeout: ServerClock.timeServerTimeout)
        timeServerClock = measured
        for (id, failure) in failures
        where failure.kind == .authRejected
            && (failure.clock?.checkedAt ?? .distantPast) <= measured.checkedAt
        {
            failures[id]?.clock = measured
        }
        return measured
    }

    /// The last clock measurement for `id`: the newer of this process's and the one in `clock.json`.
    public func lastClock(_ id: String) -> ClockOffset? {
        let saved = try? JSONCoding.read(ClockOffset.self, from: store.dir(id).appendingPathComponent(Self.clockFile))
        return [saved, clockOffsets[id]].compactMap { $0 }.max { $0.checkedAt < $1.checkedAt }
    }

    private func noteClock(_ id: String, _ measured: ClockOffset) {
        clockOffsets[id] = measured
        guard FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
        try? JSONCoding.write(measured, to: store.dir(id).appendingPathComponent(Self.clockFile), mode: 0o600)
    }

    // MARK: activity

    /// The profile's activity, oldest first, as every process recorded it (`ActivityLog`).
    public func activity(_ id: String) -> [ActivityEvent] {
        ActivityLog(url: store.activityURL(id)).read()
    }

    /// The last `sending` in the activity: when the credentials went to the VPN tool, and the code's seconds
    /// left then ("sent at 09:41:02", "Sent with 22 s left").
    public func lastSending(_ id: String) -> (at: Date, sending: ActivityEvent.Sending)? {
        ActivityEvent.lastSending(in: activity(id))
    }

    /// Appends to the profile's `activity.jsonl` (best effort: a log that cannot be written never fails a
    /// connection) and publishes it on `activity`.
    func record(_ id: String, _ kind: ActivityEvent.Kind) {
        let event = ActivityEvent(at: clock.now(), kind)
        try? ActivityLog(url: store.activityURL(id)).append(event)
        activity.send(ActivityRecord(profileID: id, event: event))
    }

    /// The most route events one preflight records (`repairServerRoutes`); more are counted in one `routeEventsOmitted`.
    static let maxRouteEvents = 8

    /// What a preflight found (`repairServerRoutes`), recorded once it has returned, in order, as every other event is
    /// (`record`): at most `maxRouteEvents`, the note that routes went unrecorded first, then one event counting the rest.
    /// The note's token (`RoutesNotRecordedNote`) is kept only once its event is in the activity, so a note the user was
    /// never shown is never acknowledged.
    func recordRouteEvents(_ id: String, _ events: [ActivityEvent.Kind], notRecordedToken: String?) {
        let shown = events.prefix(Self.maxRouteEvents)
        for kind in shown {
            let event = ActivityEvent(at: clock.now(), kind)
            let appended = (try? ActivityLog(url: store.activityURL(id)).append(event)) != nil
            activity.send(ActivityRecord(profileID: id, event: event))
            if kind == .routesNotRecorded, appended, let notRecordedToken {
                RoutesNotRecordedNote.write(notRecordedToken, for: id, store: store)
            }
        }
        if events.count > shown.count { record(id, .routeEventsOmitted(count: events.count - shown.count)) }
    }

    /// Where `p` connects: OpenVPN's first `remote` with its port and transport, FortiGate's host and port.
    private func connectingEvent(_ p: Profile) -> ActivityEvent.Kind {
        switch p.type {
        case .openvpn:
            let config = (try? FileIO.readText(store.ovpnURL(p.id), maxSize: ProfileStore.maxOVPNSize)) ?? ""
            guard let e = OVPNAnalyzer.endpoint(config) else { return .connecting(host: "", port: nil, transport: "udp") }
            return .connecting(host: ActivityEvent.clean(e.host, limit: 255), port: Int(e.port), transport: e.tcp ? "tcp" : "udp")
        case .forti, .anyconnect, .globalprotect, .code:
            return .connecting(host: ActivityEvent.clean(p.host, limit: 255), port: p.port, transport: "tcp")
        }
    }

    /// What was handed to the VPN tool, without the password; `codeTime` when the code came from the TOTP secret.
    private func sending(_ p: Profile, username: String, password: String, otp: String?, codeTime: Date?) -> ActivityEvent.Sending {
        let code = otp.map { !$0.isEmpty } ?? false
        var left: Int?
        if let codeTime {
            let period = TimeInterval(max(1, p.totp.period))
            let end = TimeInterval(TOTP.counter(params: p.totp, at: codeTime) + 1) * period
            left = Int(max(0, end - clock.now().timeIntervalSince1970).rounded(.down))
        }
        return ActivityEvent.Sending(
            username: ActivityEvent.clean(username, limit: 256), password: !password.isEmpty, code: code,
            codePrefix: code ? ActivityEvent.codePrefix(otp) : nil, secondsLeft: code ? left : nil,
            format: code ? (p.otpDelivery == .separate ? "separate" : p.otpTemplate) : nil)
    }

    /// Observes the helper's current sessions without running the normal poll, which can enforce session limits.
    func connectedProfilesForRouteLookup() async -> [RouteLookup.ConnectedProfile] {
        let profiles = store.list()
        guard !profiles.isEmpty, let reply = try? await helper.perform(.status, timeout: min(timing.helperTimeout, 4)),
            reply.ok, let running = reply.running
        else { return [] }

        return profiles.compactMap { profile in
            guard let pid = running[profile.id] else { return nil }
            let interface: String?
            switch profile.type {
            case .anyconnect, .globalprotect:
                guard let tunnel = reply.tunnels?[profile.id], tunnel.isUp else { return nil }
                interface = tunnel.interface
            case .openvpn, .forti:
                let url = store.logURL(profile.id)
                let log = VPNLog.read(url)
                if profile.type == .openvpn {
                    let state = sharedState(profile.id, pid: pid)
                    guard state.map({ Self.map($0).isConnected }) ?? VPNLog.openVPNIsUp(log) else { return nil }
                } else {
                    guard fortiIsConnected(profile, log: log) else { return nil }
                }
                interface =
                    VPNLog.tunnelInterface(log, latest: true)
                    ?? VPNLog.tunnelInterface(VPNLog.read(url, maxBytes: HelperCore.maxLogBytes), latest: true)
            case .code:
                return nil
            }
            let bypass = profile.type == .openvpn ? OpenVPNRouteSettings.entries(profile.bypassRoutes, outside: true) : []
            return RouteLookup.ConnectedProfile(id: profile.id, name: profile.name, interface: interface, bypassEntries: bypass)
        }
    }

    // MARK: tunnel traffic

    /// The bytes a connected profile's tunnel has sent and received; nil unless it is connected and its interface
    /// can be read. macOS only (nil elsewhere). Cheap enough for the menu bar panel's once-a-second refresh: the
    /// log is read once per connection state.
    public func tunnelTraffic(for profile: Profile) -> TunnelTraffic? {
        let state = states[profile.id] ?? .disconnected
        guard state.isConnected else {
            trafficInterfaces.removeValue(forKey: profile.id)
            return nil
        }

        if profile.type.usesOpenConnect {
            guard let tunnel = tunnelStates[profile.id], tunnel.isUp, let name = tunnel.interface, !name.isEmpty
            else { return nil }
            return Self.interfaceTraffic(name)
        }
        let name: String?
        if let cached = trafficInterfaces[profile.id], cached.state == state {
            name = cached.name
        } else {
            name = VPNLog.tunnelInterface(VPNLog.readHead(store.logURL(profile.id)))
            trafficInterfaces[profile.id] = (state, name)
        }
        return name.flatMap(Self.interfaceTraffic)
    }

    /// The byte counters of the interface `name` ("utun5", "ppp0"), from the routing socket's interface list
    /// (`NET_RT_IFLIST2`, 64-bit counters, no privileges needed); nil when there is no such interface or it is down.
    nonisolated static func interfaceTraffic(_ name: String) -> TunnelTraffic? {
        #if os(macOS)
        let index = if_nametoindex(name)
        guard index != 0 else { return nil }
        guard let index16 = UInt16(exactly: index) else { return nil }

        var mib: [Int32] = [CTL_NET, PF_ROUTE, 0, 0, NET_RT_IFLIST2, Int32(index)]
        let mibCount = UInt32(mib.count)
        var length = 0
        guard sysctl(&mib, mibCount, nil, &length, nil, 0) == 0, length > 0 else { return nil }
        var buffer = [UInt8](repeating: 0, count: length)
        guard sysctl(&mib, mibCount, &buffer, &length, nil, 0) == 0 else { return nil }

        var offset = 0
        while offset + MemoryLayout<if_msghdr2>.size <= length {
            let header = buffer.withUnsafeBytes { $0.loadUnaligned(fromByteOffset: offset, as: if_msghdr2.self) }
            let msglen = Int(header.ifm_msglen)
            guard msglen >= MemoryLayout<if_msghdr>.size, offset + msglen <= length else { break }
            if Int32(header.ifm_type) == RTM_IFINFO2, header.ifm_index == index16,
                msglen >= MemoryLayout<if_msghdr2>.size
            {
                guard header.ifm_flags & IFF_UP != 0 else { return nil }
                return TunnelTraffic(
                    sent: Int64(clamping: header.ifm_data.ifi_obytes),
                    received: Int64(clamping: header.ifm_data.ifi_ibytes))
            }
            offset += msglen
        }
        #endif
        return nil
    }

    // MARK: bookkeeping

    private func setState(_ id: String, _ s: ConnectionState) {
        if states[id] != s { states[id] = s }
    }

    private func endSession(_ id: String) {
        connectedAt[id] = nil
        trafficInterfaces[id] = nil
        warnings[id] = nil
        sessionWarned[id] = nil
        health[id] = nil
        healthFailures[id] = nil
        outage.remove(id)
        forcedReconnectDone.remove(id)
    }

    private func forget(_ id: String) {
        cancelReconnect(id)
        endSessionSecrets(id)
        changedDestinations.remove(id)
        vault.reset(id)
        endSession(id)
        sharedStates[id] = nil
        management.release(socketPath: mgmtSockets[id] ?? socketPath(id))
        states[id] = nil
        lastError[id] = nil
        lastErrorLog[id] = nil
        failures[id] = nil
        trustOffers[id] = nil
        gatewayChoices[id] = nil
        failedGateways[id] = nil
        clockOffsets[id] = nil
        sessionActive.remove(id)
        sessionPIDs[id] = nil
        userStopped.remove(id)
    }

    /// Marks the profile busy and makes in-flight polls stale.
    private func begin(_ id: String) {
        busy[id, default: 0] += 1
        appliedSeq = pollSeq
    }

    private func end(_ id: String) {
        let n = (busy[id] ?? 1) - 1
        busy[id] = n > 0 ? n : nil
        appliedSeq = pollSeq
    }

    private func isBusy(_ id: String) -> Bool { busy[id] != nil }

    func isBusyForTests(_ id: String) -> Bool { isBusy(id) }

    /// Where the helper puts our OpenVPN socket; used when no reply has named it (e.g. helper unreachable).
    private func socketPath(_ id: String) -> String {
        PT.mgmtSocketPath(uid: geteuid(), profileID: id, runRoot: helperRunRoot)
    }

    /// The helper's run root (`PT.helperRunRoot`), where a session's management socket is when the helper's reply
    /// names none. In debug builds `PASSTUNNEL_TEST_RUN_ROOT` replaces it: the tests set it, so that no test ever
    /// reaches the socket of a real session of the same profile ID (a release build never reads it).
    nonisolated static var defaultHelperRunRoot: String {
        #if DEBUG
        if let root = ProcessInfo.processInfo.environment["PASSTUNNEL_TEST_RUN_ROOT"], root.hasPrefix("/") { return root }
        #endif
        return PT.helperRunRoot
    }

    /// File marker so a disconnect made by another process (app ↔ CLI) is not seen as a drop.
    private func setUserStoppedMarker(_ id: String, _ on: Bool) {
        let url = store.dir(id).appendingPathComponent(Self.userStoppedMarker)
        if on {
            guard FileManager.default.fileExists(atPath: store.dir(id).path) else { return }
            try? FileIO.writeAtomically(Data(), to: url, mode: 0o600)
        } else {
            try? FileManager.default.removeItem(at: url)
        }
    }

    private func hasUserStoppedMarker(_ id: String) -> Bool {
        FileManager.default.fileExists(atPath: store.dir(id).appendingPathComponent(Self.userStoppedMarker).path)
    }
}
