import Foundation
import PassTunnelVPNConfig

/// Remove a host route to a profile's server that an earlier session left behind (`ServerRoute`, protocol 6, #325).
/// `address` is the server's address the client is about to connect to; the helper trusts none of it: it reads the
/// profile's servers from the profile's own files, and removes only a route of `ServerRoutes.leftBehind` to an
/// address it established itself (`HelperCore.removeServerRoute`).
public struct ServerRouteRemoval: Codable, Equatable, Sendable {
    public var profileID: String
    public var profileDir: String
    public var address: String

    public init(profileID: String, profileDir: String, address: String) {
        self.profileID = profileID
        self.profileDir = profileDir
        self.address = address
    }

    enum CodingKeys: String, CodingKey { case profileID = "profile_id", profileDir = "profile_dir", address }
}

/// A session the helper runs, as `HelperCore.removeServerRoute` checks whether it may hold a route.
public struct ServerRouteSession: Equatable, Sendable {
    public var profileID: String
    public var uid: uid_t
    /// openconnect's sessions keep a record of the routes their hook made (`OpenConnectRecord`) in `runDir`.
    public var isOpenConnect: Bool
    public var runDir: String
    /// The profile directory the session was started from (`SessionState.profileDir`), for the others: whose
    /// servers they go to. nil when it is not known.
    public var profileDir: String?
    /// OpenVPN's sessions record the routes they put through the original gateway (`SessionRoutes`) in `runDir`.
    public var isOpenVPN: Bool

    public init(profileID: String, uid: uid_t, isOpenConnect: Bool, runDir: String, profileDir: String?, isOpenVPN: Bool = false) {
        self.profileID = profileID
        self.uid = uid
        self.isOpenConnect = isOpenConnect
        self.runDir = runDir
        self.profileDir = profileDir
        self.isOpenVPN = isOpenVPN
    }
}

extension HelperCore {
    /// Why a route was not removed. The texts name the profile and the route's addresses, never anything from the
    /// profile's files but its server's address.
    public enum ServerRouteRefusal: Error, Equatable, CustomStringConvertible {
        /// The address is not an IP address a server can have.
        case invalidAddress
        /// The profile's files name no server the helper could read.
        case noServer
        /// The address is none of the profile's servers' (by its address, or by what its name resolves to now).
        case notTheServer(String)
        /// The profile's own session runs: its tool owns the route.
        case sessionRunning
        /// Another session goes to that address, or the helper could not tell whether it does.
        case usedBySession(String)
        /// A VPN takes all traffic through that interface: the routing table is left to it.
        case fullTunnel(String)
        /// The routing table could not be read.
        case routesUnreadable
        /// The removal failed, or the route is still there afterwards.
        case removalFailed(String)

        public var description: String {
            switch self {
            case .invalidAddress: return "The server address is not an IP address a server can have."
            case .noServer: return "The profile names no server the helper could read."
            case .notTheServer(let address): return "\(address) is not the address of this profile's server."
            case .sessionRunning: return "A session of this profile is running; its route is left to it."
            case .usedBySession(let id): return "The session of “\(id)” may use a route to this server; the route is left to it."
            case .fullTunnel(let interface): return "A VPN takes all traffic through \(interface); the routing table is left to it."
            case .routesUnreadable: return "The routing table could not be read."
            case .removalFailed(let why): return "The route could not be removed (\(why))."
            }
        }

        /// The reply's `error_code`: `not_the_server` when the address could not be tied to the profile's servers
        /// (`notTheServer`, `noServer`), none otherwise.
        public var code: String? {
            switch self {
            case .notTheServer, .noServer: return HelperResponse.ErrorCode.notTheServer
            default: return nil
            }
        }
    }

    /// The most server names of one profile resolved for one check.
    public static let maxServerHosts = 16
    /// The largest `profile.json` read for its `host`.
    public static let maxProfileFileBytes = 1 << 20

    /// The address of `text` if a VPN server can have it: an IP address (`IPAddress`, strict), not special (unspecified,
    /// loopback, multicast, `0.0.0.0/8`), not link-local and not an IPv6 address that stands for an IPv4 one.
    public static func serverAddress(_ text: String) throws -> IPAddress {
        guard let address = IPAddress(text), !address.isSpecial, !address.isLinkLocal, !address.isIPv4Embedded else {
            throw ServerRouteRefusal.invalidAddress
        }
        return address
    }

    /// The hosts of the profile's servers as its own files in `dir` name them, read as a start reads them (regular,
    /// single-link files of the user, writable by nobody else, bounded): every `remote` of `config.ovpn` once it
    /// passes `OVPNSanitizer` (a config the helper would not run names no server it connects to), and the `host` of
    /// `profile.json` (FortiGate, Cisco AnyConnect, Palo Alto GlobalProtect's portal). A file that is not there or not
    /// readable that way adds nothing. Trimmed and lowercased, without brackets around an IPv6 address, each once.
    public func serverHosts(in dir: ProfileDirectory) -> [String] {
        var hosts: [String] = []
        func add(_ raw: String) {
            var host = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
            if !host.isEmpty, !hosts.contains(host) { hosts.append(host) }
        }
        if let data = try? dir.readFile(Self.configFileName, maxBytes: Self.maxConfigBytes),
            let text = String(data: data, encoding: .utf8), let sanitized = try? OVPNSanitizer.sanitize(text)
        {
            OVPNSanitizer.remoteHosts(of: sanitized).forEach(add)
        }
        if let data = try? dir.readFile("profile.json", maxBytes: Self.maxProfileFileBytes),
            let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let host = object["host"] as? String
        {
            add(host)
        }
        return hosts
    }

    /// Whether `address` is the address of one of `hosts`: an IP address among them, one of `known` (`ServerLedger`),
    /// or a name among them (a plain DNS name, `DomainName`) that `resolve` finds it for now; the names are looked up
    /// last, and at most `maxServerHosts` of them.
    public static func isAddress(
        _ address: IPAddress, of hosts: [String], known: [IPAddress] = [], resolve: (String) -> [IPAddress]
    ) -> Bool {
        if known.contains(address) || hosts.contains(where: { IPAddress($0) == address }) { return true }
        let names = hosts.filter { IPAddress($0) == nil }.compactMap(DomainName.normalize).prefix(maxServerHosts)
        return names.contains { resolve($0).contains(address) }
    }

    /// Removes the host route to `request.address` that an earlier session left behind (`ServerRoutes.leftBehind`),
    /// for user `uid`, when all of these hold, in this order:
    /// 1. the address is one a server can have (`serverAddress`) and the profile ID valid;
    /// 2. the profile's own session is not running (`sessions`): its tool owns its route;
    /// 3. the profile directory is the user's, as a start checks it (`openProfileDir`), and the address is one of the
    ///    profile's servers': its files name it (`serverHosts`, `isAddress`: the address itself, or a name `resolve`
    ///    finds it for now), or a tunnel of the profile came up through it since the computer started
    ///    (`ServerLedger`, which only root writes);
    /// 4. the routing table has such a route to it (else nothing is done: `nil`);
    /// 5. no other running session may hold it: an openconnect session whose record (`OpenConnectRecord`) holds a
    ///    route to the address, or cannot be read; any other session whose profile's servers include the address,
    ///    or whose profile cannot be read;
    /// 6. no VPN takes all traffic through a tunnel interface (`ServerRoutes.fullTunnel`, by name or
    ///    `OpenConnectSystem.tunnelInterfaces`);
    /// then the route is removed (`ServerRoutes.removal`, at most `timeout`) and the table read again: the route is
    /// returned once it is gone. The route found must still be of `leftBehind`'s shape, so a route through a gateway
    /// on a network the Mac is on, a route through a tunnel, a scoped or a default route is never touched.
    public func removeServerRoute(
        _ request: ServerRouteRemoval, uid: uid_t, sessions: [ServerRouteSession], system: OpenConnectSystem,
        resolve: (String) -> [IPAddress], timeout: TimeInterval = 5
    ) -> Result<ServerRoute?, ServerRouteRefusal> {
        let address: IPAddress
        do { address = try Self.serverAddress(request.address) } catch { return .failure(.invalidAddress) }
        guard Self.isValidProfileID(request.profileID) else { return .failure(.noServer) }
        if sessions.contains(where: { $0.uid == uid && $0.profileID == request.profileID }) { return .failure(.sessionRunning) }
        guard let dir = try? openProfileDir(request.profileDir, profileID: request.profileID, uid: uid) else { return .failure(.noServer) }
        let hosts = serverHosts(in: dir)
        let known = ServerLedger.addresses(runRoot: runRoot, uid: uid, profileID: request.profileID)
        guard !hosts.isEmpty || !known.isEmpty else { return .failure(.noServer) }
        guard Self.isAddress(address, of: hosts, known: known, resolve: resolve) else {
            return .failure(.notTheServer(address.description))
        }

        guard let routes = system.routes() else { return .failure(.routesUnreadable) }
        let tunnels = system.tunnelInterfaces()
        guard let route = ServerRoutes.leftBehind(to: address, routes: routes, attached: system.attachedNetworks(), tunnels: tunnels)
        else { return .success(nil) }

        for session in sessions where !(session.uid == uid && session.profileID == request.profileID) {
            if mayHold(address, session: session, resolve: resolve) { return .failure(.usedBySession(session.profileID)) }
        }
        if let tunnel = ServerRoutes.fullTunnel(in: routes, tunnels: tunnels) { return .failure(.fullTunnel(tunnel)) }

        guard let command = ServerRoutes.removal(route, tools: system.tools) else { return .failure(.removalFailed("not a route it removes")) }
        let result = system.run(command, timeout: timeout)
        guard let after = system.routes() else { return .failure(.routesUnreadable) }
        let stillThere = after.contains { $0.network == IPNetwork.host(address) && $0.holdsDestination && $0.gateway.map(\.description) == route.gateway }
        if stillThere { return .failure(.removalFailed(result.succeeded ? "still there" : result.summary)) }
        return .success(route)
    }

    /// Whether `session` may hold a route to `address` (`removeServerRoute`, step 5); true when that cannot be told.
    func mayHold(_ address: IPAddress, session: ServerRouteSession, resolve: (String) -> [IPAddress]) -> Bool {
        if session.isOpenConnect {
            let found: OpenConnectRecord?
            do { found = try OpenConnectJournal.read(OpenConnectJournal.path(runDir: session.runDir)) } catch { return true }
            // No record yet: its hook has changed nothing (it journals a change before it makes it).
            guard let record = found else { return false }
            // Any route to the address it made, began, shares or found there and uses, unless it failed or was reverted.
            return record.states.contains { change, state in
                guard case .route(let r) = change, r.network == IPNetwork.host(address) else { return false }
                return state != .failed && state != .reverted
            }
        }
        guard let path = session.profileDir, let dir = try? openProfileDir(path, profileID: session.profileID, uid: session.uid) else {
            return true
        }
        let hosts = serverHosts(in: dir)
        let known = ServerLedger.addresses(runRoot: runRoot, uid: session.uid, profileID: session.profileID)
        return (hosts.isEmpty && known.isEmpty) || Self.isAddress(address, of: hosts, known: known, resolve: resolve)
    }
}

/// Name lookups for the helper's checks (`HelperCore.removeServerRoute`): numeric results only, bounded in time.
public enum HostResolver {
    /// The addresses `name` resolves to now (IPv4 and IPv6), empty when it does not or not within `timeout`: the
    /// lookup runs on its own thread, which is left to finish on its own after the time limit.
    public static func addresses(of name: String, timeout: TimeInterval = 5) -> [IPAddress] {
        final class Box: @unchecked Sendable {
            let lock = NSLock()
            var value: [IPAddress] = []
        }
        let box = Box()
        let done = DispatchSemaphore(value: 0)
        let thread = Thread {
            let found = lookup(name)
            box.lock.lock()
            box.value = found
            box.lock.unlock()
            done.signal()
        }
        thread.start()
        guard done.wait(timeout: .now() + timeout) == .success else { return [] }
        box.lock.lock()
        defer { box.lock.unlock() }
        return box.value
    }

    static func lookup(_ name: String) -> [IPAddress] {
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        #if os(Linux)
        hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
        #else
        hints.ai_socktype = SOCK_STREAM
        #endif
        var first: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(name, nil, &hints, &first) == 0 else { return [] }
        defer { freeaddrinfo(first) }
        var out: [IPAddress] = []
        var cursor = first
        while let entry = cursor?.pointee {
            defer { cursor = entry.ai_next }
            guard let sa = entry.ai_addr else { continue }
            let length = Int(entry.ai_addrlen)
            let bytes = [UInt8](UnsafeRawBufferPointer(start: UnsafeRawPointer(sa), count: length))
            var address: IPAddress?
            switch Int32(sa.pointee.sa_family) {
            case AF_INET where bytes.count >= 8: address = IPAddress(bytes: Array(bytes[4..<8]))
            case AF_INET6 where bytes.count >= 24: address = IPAddress(bytes: Array(bytes[8..<24]))
            default: break
            }
            if let address, !out.contains(address) { out.append(address) }
        }
        return out
    }
}
