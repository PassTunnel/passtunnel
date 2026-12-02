import Foundation
import PassTunnelKit
import PassTunnelShared
import PassTunnelVPNConfig

/// A route known to lead nowhere, through a router of a network the computer is no longer on (`ServerRoute`, #325): a
/// host route to a VPN server an earlier session left behind (every connection to that server fails on the computer
/// itself, "Can't assign requested address", until it is gone), or a route to a network (that network goes nowhere).
/// Before each try `ConnectionManager` has the helper remove those of the user's records (`repairServerRoutes`);
/// `diagnose` reports every one there is (`routes_left_behind`), with the command that removes exactly it when one
/// does, and a failure the server's route the helper did not remove.
public struct ServerRouteLeftBehind: Codable, Equatable, Sendable {
    /// The destination's address: the server's for a host route ("203.0.113.10"), the network's otherwise.
    public var address: String
    /// The destination's prefix length: 32 or 128 for a host route.
    public var prefixLength: Int
    /// The router it goes through, on a network the computer is not on ("192.168.1.1").
    public var gateway: String
    /// The interface it names ("en0").
    public var interface: String
    /// `diagnose`: the profiles whose server has that address now (by the address, or what the name resolves to); empty
    /// when it is none of theirs, and for a network.
    public var profiles: [String]?
    /// A failure: why the helper did not remove it before the try; nil when it was not asked.
    public var notRemoved: String?
    /// What removes exactly it by hand, every selector named (`sudo /sbin/route -n delete -inet -net 203.0.113.10 -netmask
    /// 255.255.255.255 192.168.1.1`, Linux `sudo ip -4 route del 203.0.113.10/32 via 192.168.1.1 dev eth0 metric 100`);
    /// nil when no command names exactly that route (`ServerRoute.ambiguous`, `noCommand`).
    public var command: String?
    /// The route as it was read, with its kind of entry and metric (never in JSON): what a failure matches the table
    /// with again.
    public private(set) var fullRoute: ServerRoute?

    enum CodingKeys: String, CodingKey { case address, prefixLength, gateway, interface, profiles, notRemoved, command }

    public static func == (a: Self, b: Self) -> Bool {
        a.address == b.address && a.prefixLength == b.prefixLength && a.gateway == b.gateway && a.interface == b.interface
            && a.profiles == b.profiles && a.notRemoved == b.notRemoved && a.command == b.command
    }

    public init(_ route: ServerRoute, profiles: [String]? = nil, notRemoved: String? = nil) {
        address = route.address
        prefixLength = route.prefixLength
        gateway = route.gateway
        interface = route.interface
        self.profiles = profiles
        self.notRemoved = notRemoved
        fullRoute = route
        command = Self.command(route)
    }

    public init(address: String, gateway: String, interface: String, profiles: [String]? = nil, notRemoved: String? = nil) {
        self.init(ServerRoute(address: address, gateway: gateway, interface: interface), profiles: profiles, notRemoved: notRemoved)
    }

    public var route: ServerRoute { ServerRoute(address: address, gateway: gateway, interface: interface, prefixLength: prefixLength) }

    public var isHost: Bool { route.isHost }

    /// The command that removes exactly `route` by hand, as root (`ServerRoutes.removal`); nil when none does.
    static func command(_ route: ServerRoute) -> String? {
        #if os(Linux)
        let tools = OpenConnectCommand.Tools.linux(ip: "ip")
        #else
        let tools = OpenConnectCommand.Tools.macOS
        #endif
        return ServerRoutes.removal(route, tools: tools).map { "sudo " + $0.line }
    }

    /// This computer's routes of that kind now, host routes and networks (`ServerRoutes.dead`, from the routing table,
    /// the interfaces and, on Linux, the links' kinds, all read only: `MacOpenConnectSystem` on the Mac, `LinuxNetwork`
    /// on Linux, within `timeout` seconds); nil when the routing table cannot be read whole, empty when there is none.
    public static func current(timeout: TimeInterval) async -> [ServerRoute]? {
        // Off the caller, which waits at most `timeout`: a reading that takes longer is none (it ends on its own).
        await within(timeout) { read(timeout: timeout) }
    }

    /// The reading itself, on the calling thread.
    static func read(timeout: TimeInterval) -> [ServerRoute]? {
        #if os(macOS)
        return ServerRoutes.dead(on: MacOpenConnectSystem())
        #elseif os(Linux)
        let deadline = SessionRoutes.bootClock() + timeout
        guard let reading = LinuxNetwork.kernelRoutesAndGate(deadline: deadline) else { return nil }
        let found = ServerRoutes.dead(routes: reading.routes, states: LinuxNetwork.interfaceStates(deadline: deadline))
        // Routing rules besides the defaults (or rules that cannot be read), or a route outside the main table that is no
        // plain route: no command names exactly the route; it is reported all the same.
        guard !found.isEmpty,
            reading.irregularElsewhere || LinuxNetwork.readRules(deadline: deadline).map(LinuxNetwork.rulesArePlain) != true
        else { return found }
        return found.map { route in
            var route = route
            route.noCommand = true
            return route
        }
        #else
        return nil
        #endif
    }

    /// Runs `work` on another thread and returns its result, or nil once `seconds` pass first (the work then ends on its
    /// own and its result is dropped).
    static func within<T: Sendable>(_ seconds: TimeInterval, _ work: @escaping @Sendable () -> T?) async -> T? {
        guard seconds > 0 else { return nil }
        return await withCheckedContinuation { (continuation: CheckedContinuation<T?, Never>) in
            let once = OnceContinuation(continuation)
            DispatchQueue.global(qos: .userInitiated).async { once.resume(work()) }
            DispatchQueue.global().asyncAfter(deadline: .now() + seconds) { once.resume(nil) }
        }
    }

    /// A server's route: "A route to the server (203.0.113.10) that an earlier VPN session left behind is still in the
    /// routing table. It goes through 192.168.1.1, a router of a network this Mac is no longer on, so nothing can reach
    /// the server from here." Then what happens to it, with the command when the helper did not remove it. A network's, or
    /// a host route `diagnose` found no profile's server for: what it does and the command. On Linux "this computer" in place of "this Mac".
    public var sentence: String {
        let network = "\(address)/\(prefixLength)"
        #if os(Linux)
        // PassTunnel removes no route on Linux: what the route does, and the command when one names exactly it; else
        // that it is to be checked by hand.
        let byHand = String(localized: "No command names exactly this route: check it by hand with ip route before removing it.")
        guard isHost, profiles?.isEmpty != true else {
            guard let command else {
                return String(
                    localized:
                        "A route to \(network) through \(gateway), a router of a network this computer is no longer on, is still in the routing table, so nothing reaches it from here. Restarting the computer removes it."
                ) + " " + byHand
            }
            return String(
                localized:
                    "A route to \(network) through \(gateway), a router of a network this computer is no longer on, is still in the routing table, so nothing reaches it from here. Restarting the computer removes it, and so does this command: \(command)"
            )
        }
        let what = String(
            localized:
                "A route to the server (\(address)) that an earlier VPN session left behind is still in the routing table. It goes through \(gateway), a router of a network this computer is no longer on, so nothing can reach the server from here."
        )
        let notRemoved = String(localized: "PassTunnel does not remove routes on this computer.")
        guard let command else { return what + " " + notRemoved + " " + String(localized: "Restarting the computer removes it.") + " " + byHand }
        return what + " " + notRemoved + " " + String(localized: "Restarting the computer removes it, and so does this command: \(command)")
        #else
        let why = notRemoved.map { $0.isEmpty ? "" : " (\($0))" }
        // A network's, or a host route no profile's server has (`diagnose`): what it does and what removes it.
        guard isHost, profiles?.isEmpty != true else {
            guard let command else {
                return String(
                    localized:
                        "A route to \(network) through \(gateway), a router of a network this Mac is no longer on, is still in the routing table, so nothing reaches it from here. Restarting the Mac removes it."
                )
            }
            return String(
                localized:
                    "A route to \(network) through \(gateway), a router of a network this Mac is no longer on, is still in the routing table, so nothing reaches it from here. Restarting the Mac removes it, and so does this command in Terminal: \(command)"
            ) + " " + Self.disconnectFirst
        }
        let what = String(
            localized:
                "A route to the server (\(address)) that an earlier VPN session left behind is still in the routing table. It goes through \(gateway), a router of a network this Mac is no longer on, so nothing can reach the server from here."
        )
        if let why {
            guard let command else { return what + " " + String(localized: "PassTunnel did not remove it\(why). Restarting the Mac removes it.") }
            return what + " "
                + String(
                    localized: "PassTunnel did not remove it\(why). Restarting the Mac removes it, and so does this command in Terminal: \(command)")
                + " " + Self.disconnectFirst
        }
        // `diagnose`: whose it is cannot be told here, only what PassTunnel does with such a route.
        guard let command else {
            return what + " "
                + String(
                    localized:
                        "PassTunnel removes such a route before it connects only when one of its own sessions added it and it leads nowhere. Restarting the Mac removes it."
                )
        }
        return what + " "
            + String(
                localized:
                    "PassTunnel removes such a route before it connects only when one of its own sessions added it and it leads nowhere. Restarting the Mac removes it, and so does this command in Terminal: \(command)"
            ) + " " + Self.disconnectFirst
        #endif
    }

    #if os(macOS)
    /// After a printed command (the Mac): `route delete` picks the entry by its destination and mask only; the router it
    /// names does not restrict it, so it would remove a working route to that destination as well.
    static var disconnectFirst: String {
        String(
            localized:
                "If a VPN to it is connected or connecting, disconnect it first: the command removes the route to that destination whichever router it names."
        )
    }
    #endif
}

/// The servers of a profile as `ConnectionManager` and `diagnose` look for routes to them, for reports only: every
/// `remote` of an OpenVPN profile's config (`OVPNSanitizer.remoteHosts`), the `host` of the others (FortiGate, Cisco
/// AnyConnect, Palo Alto GlobalProtect's portal).
enum ServerHosts {
    static func of(_ p: Profile, store: ProfileStore) -> [String] {
        var hosts: [String] = []
        func add(_ raw: String) {
            var host = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if host.hasPrefix("["), host.hasSuffix("]") { host = String(host.dropFirst().dropLast()) }
            if !host.isEmpty, !hosts.contains(host) { hosts.append(host) }
        }
        if p.type == .openvpn, let data = try? FileIO.read(store.ovpnURL(p.id), maxSize: ProfileStore.maxOVPNSize) {
            OVPNSanitizer.remoteHosts(of: String(decoding: data, as: UTF8.self)).forEach(add)
        }
        if p.type != .code { add(p.host) }
        return hosts
    }

    /// The most names of one profile looked up.
    static let maxServerHosts = 16

    /// The longest one lookup takes, and the least time left one is started with.
    static let maxLookup: TimeInterval = 3
    static let minLookup: TimeInterval = 0.25

    /// The routes of `routes` to an address of `hosts`: the address itself, or a name `resolve` finds it for (only
    /// looked up when there are routes, at most `maxServerHosts` names, each given at most the time `remaining` says is
    /// left and none started with less than `minLookup`). For reports only: root never decides anything from a name.
    static func matching(
        _ routes: [ServerRoute], hosts: [String], resolve: (String, TimeInterval) async -> [IPAddress],
        remaining: () -> TimeInterval = { maxLookup }
    ) async -> [ServerRoute] {
        guard !routes.isEmpty, !hosts.isEmpty else { return [] }
        var addresses = Set(hosts.compactMap(IPAddress.init))
        for name in hosts.filter({ IPAddress($0) == nil }).compactMap(DomainName.normalize).prefix(maxServerHosts) {
            let left = remaining()
            guard left >= minLookup else { break }
            addresses.formUnion(await resolve(name, min(maxLookup, left)))
        }
        return routes.filter { IPAddress($0.address).map(addresses.contains) ?? false }
    }
}

/// A continuation resumed by whichever of several racers comes first; the others are ignored.
final class OnceContinuation<T, E: Error>: @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: CheckedContinuation<T, E>?

    init(_ continuation: CheckedContinuation<T, E>) { self.continuation = continuation }

    func resume(_ result: Result<T, E>) {
        lock.lock()
        let taken = continuation
        continuation = nil
        lock.unlock()
        taken?.resume(with: result)
    }
}

extension OnceContinuation where E == Never {
    func resume(_ value: T) { resume(.success(value)) }
}

/// A value handed to another thread that only reads it there (a profile, its store's paths).
struct Unchecked<Value>: @unchecked Sendable {
    let value: Value
    init(_ value: Value) { self.value = value }
}

/// A value one thread hands another, behind a lock.
final class Box<Value>: @unchecked Sendable {
    private let lock = NSLock()
    private var _value: Value?
    var value: Value? {
        get { lock.lock(); defer { lock.unlock() }; return _value }
        set { lock.lock(); _value = newValue; lock.unlock() }
    }
}

/// The helper's note that routes went unrecorded (`HelperResponse.routesNotRecorded`, #325) as the client last recorded
/// it for a profile: a token, kept beside the profile (0600, the user's own), never in the activity or any JSON, so that
/// every process of the user (the app, the CLI) acknowledges it to the helper and records it in the activity once.
enum RoutesNotRecordedNote {
    static let fileName = "routes-not-recorded"
    static let maxSize = 64

    static func url(_ id: String, store: ProfileStore) -> URL { store.dir(id).appendingPathComponent(fileName) }

    /// The token last recorded for profile `id`; nil when there is none, or the file is not the user's own or no token.
    static func read(_ id: String, store: ProfileStore) -> String? {
        guard let data = ProfileNetwork.readOwned(url(id, store: store)), data.count <= maxSize else { return nil }
        let token = String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        return !token.isEmpty && token.allSatisfy(\.isHexDigit) ? token : nil
    }

    /// Keeps `token` as recorded for profile `id` (atomically, 0600); nothing when the profile has no directory or the
    /// token is no token. A failure only means it is recorded once more.
    static func write(_ token: String, for id: String, store: ProfileStore) {
        guard !token.isEmpty, token.count <= maxSize, token.allSatisfy(\.isHexDigit),
            FileManager.default.fileExists(atPath: store.dir(id).path)
        else { return }
        try? FileIO.writeAtomically(Data((token + "\n").utf8), to: url(id, store: store), mode: 0o600)
    }
}
