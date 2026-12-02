import Foundation

/// A route through a gateway that a session may have left behind (#325), as replies and reports carry it.
///
/// OpenVPN with `redirect-gateway`, its `route … net_gateway` lines, and openfortivpn put routes through the computer's
/// own gateway rather than their tunnel: the server's host route (`/32`, `/128`) and routes to networks. The tool
/// removes them when it ends normally; a tool that is killed or crashes leaves them. On another network the gateway is
/// on no network the computer is attached to: a host route to a server makes every connection to it fail on the
/// computer itself (`EADDRNOTAVAIL`), a network's sends that network nowhere, until the computer restarts.
public struct ServerRoute: Codable, Equatable, Hashable, Sendable {
    /// The destination's address: the server's for a host route ("203.0.113.10"), the network's otherwise.
    public var address: String
    /// The gateway it goes through ("192.168.1.1").
    public var gateway: String
    /// The interface it names ("en0").
    public var interface: String
    /// The destination's prefix length: 32 or 128 for a host route. In JSON always (`prefix_length`).
    public var prefixLength: Int
    /// The Mac: a host entry (`RTF_HOST`) rather than a network entry of a full-length prefix (`host_entry`, only when
    /// true). The two are different keys of the routing table; a delete must name the right one.
    public var hostEntry = false
    /// Linux: the route's metric (`metric`), which a delete names.
    public var metric: UInt32?
    /// The table holds more than one route to that destination, or this one is not a plain route (several next hops, a
    /// source or TOS selector, a nexthop object): no command names exactly this one, and no failure is put down to it.
    /// Never in JSON.
    public var ambiguous = false
    /// Linux: something of the whole table or the rules keeps any command from naming exactly one route (a multipath,
    /// TOS-, source-specific or nexthop-object route anywhere, rules besides the kernel's defaults or rules that cannot be
    /// read): the route is reported, and a failure put down to it, without a command. Never in JSON.
    public var noCommand = false

    public init(address: String, gateway: String, interface: String, prefixLength: Int? = nil) {
        self.address = address
        self.gateway = gateway
        self.interface = interface
        self.prefixLength = prefixLength ?? IPAddress(address)?.family.bits ?? 32
    }

    enum CodingKeys: String, CodingKey {
        case address, gateway, interface, prefixLength = "prefix_length", hostEntry = "host_entry", metric
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.init(
            address: try c.decode(String.self, forKey: .address), gateway: try c.decode(String.self, forKey: .gateway),
            interface: try c.decode(String.self, forKey: .interface), prefixLength: try c.decodeIfPresent(Int.self, forKey: .prefixLength))
        hostEntry = try c.decodeIfPresent(Bool.self, forKey: .hostEntry) ?? false
        metric = try c.decodeIfPresent(UInt32.self, forKey: .metric)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(address, forKey: .address)
        try c.encode(gateway, forKey: .gateway)
        try c.encode(interface, forKey: .interface)
        try c.encode(prefixLength, forKey: .prefixLength)
        if hostEntry { try c.encode(true, forKey: .hostEntry) }
        try c.encodeIfPresent(metric, forKey: .metric)
    }

    /// Whether the destination is one address (a server's).
    public var isHost: Bool { prefixLength == (IPAddress(address)?.family.bits ?? 32) }

    /// `203.0.113.10/32 via 192.168.1.1 on en0`, for logs.
    public var description: String { "\(address)/\(prefixLength) via \(gateway) on \(interface)" }

    /// The destination, gateway and interface: the same route whatever else a report or reply carries.
    public var place: String { "\(address)/\(prefixLength) \(gateway) \(interface)" }

    /// The route's full identity: `place`, its kind of entry and its metric, as a delete names it.
    public var identity: String { place + (hostEntry ? " host" : "") + (metric.map { " metric=\($0)" } ?? "") }

    /// The route as `SessionRoutes` keeps it; nil when a part is not one, or it is no route the records take.
    public var sessionRoute: SessionRoutes.Route? {
        guard let address = IPAddress(address), let gateway = IPAddress(gateway),
            let network = IPNetwork(address: address, prefixLength: prefixLength), network.address == address,
            ServerRoutes.isEligible(network: network, gateway: gateway, interface: interface)
        else { return nil }
        return SessionRoutes.Route(network: network, gateway: gateway, interface: interface, hostEntry: hostEntry, metric: metric)
    }
}

/// A route of the user's records the helper did not remove before a try (`remove_session_routes`, `kept_routes`), and
/// why, as a code (`Reason`).
public struct KeptRoute: Codable, Equatable, Sendable {
    public var route: ServerRoute
    /// One of `Reason`; another is read as "failed".
    public var reason: String

    public enum Reason {
        /// It may still carry traffic (`ServerRoutes.isDead` said no, or the interfaces could not be read).
        public static let notDead = "not_dead"
        /// The table holds more than one route to that destination.
        public static let ambiguous = "ambiguous"
        /// Linux: PassTunnel removes no route there (it records and reports).
        public static let notSupportedHere = "not_supported_here"
        /// The command failed, or the route was still there after it.
        public static let failed = "failed"
        /// The routing table could not be read.
        public static let unreadable = "unreadable"
        /// The request's time was up.
        public static let outOfTime = "out_of_time"
        /// A session of that profile runs or starts: its record is not looked at.
        public static let sessionRunning = "session_running"
    }

    public init(route: ServerRoute, reason: String) {
        self.route = route
        self.reason = reason
    }
}

/// Which routes through a gateway lead nowhere now, and the exact command that removes one. Pure: the routing table and
/// the interfaces come from an `OpenConnectSystem` (`MacOpenConnectSystem`, `LinuxOpenConnectSystem`), a fake in tests.
public enum ServerRoutes {
    /// Names of tunnel interfaces. Only ever a reason to leave a route alone, never to take one for a physical
    /// network's: whether an interface is a tunnel comes from the kernel (`InterfaceState`).
    static let tunnelPrefixes = ["utun", "ipsec", "ppp", "tun", "tap", "gif", "stf", "wg", "tailscale", "zt"]

    public static func isTunnelInterface(_ name: String) -> Bool {
        tunnelPrefixes.contains { name.hasPrefix($0) && name.dropFirst($0.count).allSatisfy(\.isNumber) }
    }

    /// Destinations no route of these may lead to: `0.0.0.0/8`, loopback, link-local, multicast and above, and their
    /// IPv6 counterparts with the IPv4-mapped range.
    static let reserved = [
        "0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "224.0.0.0/3", "::/127", "::ffff:0:0/96", "fe80::/10", "ff00::/8"
    ].compactMap(IPNetwork.init)

    /// The one rule for every route the records, the removals and `diagnose` deal with: longer than `/1` (never
    /// `default`, `0/1`, `128/1`), a destination inside none of `reserved`, through a gateway address of its family that
    /// no route may lead to otherwise (not special, not IPv4-embedded), on an interface name an interface can have.
    public static func isEligible(network: IPNetwork, gateway: IPAddress, interface: String) -> Bool {
        network.prefixLength > 1 && gateway.family == network.family && !gateway.isSpecial && !gateway.isIPv4Embedded
            && !reserved.contains { $0.family == network.family && $0.contains(network) }
            && OpenConnectPlan.Gateway.isInterfaceName(interface)
    }

    /// Whether `route` (its entry `entry` of `table`) is known to lead nowhere, from positive evidence only, all of it
    /// from the kernel's own report (`states` and `table` read just now):
    /// - its interface is there, up and running (`IFF_UP`, `IFF_RUNNING`), no tunnel (by the kernel's report or by name)
    ///   and no point-to-point link, and holds an address of the route's family that is not link-local, with a prefix
    ///   shorter than full length, and none of that family of full length (then its prefixes would say nothing of its
    ///   gateways; one of the other family changes nothing), and no
    ///   address of that family whose prefix could not be read (`InterfaceState.incomplete`);
    /// - the entry is not one of several next hops nor declared on-link, and its gateway is no link-local address;
    /// - no prefix of the interface holds the gateway, nor any route of the table to the interface itself (on-link);
    /// - the computer is on another working network: a default route of the family through another gateway, on an
    ///   interface that is up, running and no tunnel, whose own prefixes hold that gateway.
    /// A link that is down, without an address, changing (no default route yet), or anything unreadable: "not dead".
    public static func isDead(
        _ route: SessionRoutes.Route, entry: KernelRoute, table: [KernelRoute], states: [String: InterfaceState]?
    ) -> Bool {
        guard let states, let state = states[route.interface], isWorking(state, name: route.interface) else { return false }
        guard !entry.multipath, !entry.onLink, !route.gateway.isLinkLocal else { return false }
        let family = route.gateway.family
        // An address of the family whose prefix could not be read: the gateway may be on it.
        guard !state.incomplete.contains(family),
            state.networks.contains(where: { $0.family == family && !$0.address.isLinkLocal && $0.prefixLength < family.bits }),
            !state.networks.contains(where: { $0.family == family && $0.prefixLength == family.bits }),
            !state.networks.contains(where: { $0.contains(route.gateway) })
        else { return false }
        // A route to the interface itself that covers the gateway, a device-only `default dev eth0` (any scope) or
        // the Mac's link default included: every gateway it covers is reachable there.
        let onLink = table.contains { other in
            other.gateway == nil && !other.reject && other.interface == route.interface && other.network.family == family
                && other.network.contains(route.gateway)
        }
        if onLink { return false }
        return table.contains { other in
            guard other.network.prefixLength == 0, other.network.family == family, other.holdsDestination, !other.reject, !other.multipath,
                let gateway = other.gateway, gateway != route.gateway, let next = states[other.interface], isWorking(next, name: other.interface),
                !next.incomplete.contains(family)
            else { return false }
            return next.networks.contains { $0.prefixLength < family.bits && $0.contains(gateway) }
        }
    }

    /// An interface that is up, running, and neither a tunnel nor a point-to-point link.
    static func isWorking(_ state: InterfaceState, name: String) -> Bool {
        state.up && state.running && !state.pointToPoint && !state.tunnel && !isTunnelInterface(name)
    }

    /// The entries of `table` a route to `network` has to be told apart from: every one of that destination but the
    /// Mac's cache entries, which the kernel marks as clones (`RTF_WASCLONED`, `RTF_LLINFO`). A reject, a source- or
    /// TOS-specific route, and any route scoped to an interface that is no clone count.
    public static func competitors(of network: IPNetwork, in table: [KernelRoute]) -> [KernelRoute] {
        table.filter { $0.network == network && !$0.cloned }
    }

    /// Every route of `routes` known to lead nowhere (`isDead`) among those the records take (`SessionRoutes.candidates`),
    /// host routes and networks: what `diagnose` reports. Whose it is says nothing here. One with a competitor
    /// (`competitors`) is `ambiguous`: no command names exactly it.
    public static func dead(routes: [KernelRoute], states: [String: InterfaceState]?) -> [ServerRoute] {
        var out: [ServerRoute] = []
        let candidates = SessionRoutes.candidates(routes, tunnels: tunnels(states))
        for (route, entry) in candidates where isDead(route, entry: entry, table: routes, states: states) {
            var report = route.serverRoute
            // Anything else of that destination competes, or the route cannot be read as it is: no command, no failure put
            // down to it. Anything of the table that is no plain route: no command (Linux; the Mac has none such).
            let same = competitors(of: route.network, in: routes)
            report.ambiguous = same.count > 1 || same.contains { $0.multipath || $0.sourceSpecific || $0.opaque }
            report.noCommand = routes.contains { $0.multipath || $0.sourceSpecific || $0.opaque }
            out.append(report)
        }
        return out
    }

    /// `dead` on `system` now; nil when its routing table cannot be read.
    public static func dead(on system: OpenConnectSystem) -> [ServerRoute]? {
        guard let routes = system.sessionRoutes(limit: SessionRoutes.maxTableRoutes) else { return nil }
        return dead(routes: routes, states: system.interfaceStates())
    }

    /// The interfaces `states` reports as tunnels or point-to-point links.
    public static func tunnels(_ states: [String: InterfaceState]?) -> Set<String> {
        Set((states ?? [:]).filter { $0.value.tunnel || $0.value.pointToPoint }.keys)
    }

    /// The command that removes `route`. On the Mac the key of the entry and its gateway (a link-local IPv6 one with its
    /// interface): a network entry `route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1`
    /// (`-inet6 -net … -prefixlen 128` for IPv6), a host entry `route -n delete -inet -host 203.0.113.10 192.168.1.1`
    /// (the `-net … -netmask` form was confirmed by hand on a Mac to remove OpenVPN's static full-mask entry). On Linux
    /// `ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev eth0 metric 100` (the metric when the route has one). nil for a
    /// route the records do not take.
    ///
    /// Safety never rests on this command: on the Mac `route delete` picks the entry by destination and mask (and host or
    /// network) only, and the gateway it names does not restrict it, so it would remove a working route to that
    /// destination through another router just as well. What makes a delete safe is the reading right before it
    /// (`HelperCore.removeExactly`): exactly one entry of that destination, the recorded one with its gateway and
    /// interface, no competitor, known dead, no session of the profile running or starting, the table read last; and
    /// for a printed command, no competitor (`ambiguous`) and the sentence telling the user to disconnect first.
    public static func removal(_ route: SessionRoutes.Route, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        guard isEligible(network: route.network, gateway: route.gateway, interface: route.interface),
            let via = OpenConnectPlan.Gateway(address: route.gateway, interface: route.interface)
        else { return nil }
        let effect = OpenConnectCommand.Effect.deleteRoute(OpenConnectPlan.Route(route.network, via: .gateway(via)))
        switch tools {
        case .macOS:
            let gateway =
                route.gateway.isLinkLocal && route.gateway.family == .ipv6 ? "\(route.gateway)%\(route.interface)" : route.gateway.description
            return OpenConnectCommand(
                executable: OpenConnectCommand.route, arguments: ["-n", "delete"] + macKey(route.network, hostEntry: route.hostEntry) + [gateway],
                effect: effect)
        case .linux(let ip):
            var arguments = [
                route.network.family == .ipv4 ? "-4" : "-6", "route", "del", route.network.description, "via", route.gateway.description,
                "dev", route.interface
            ]
            if let metric = route.metric { arguments += ["metric", String(metric)] }
            return OpenConnectCommand(executable: ip, arguments: arguments, effect: effect)
        }
    }

    /// The key of a Mac routing-table entry as `route` takes it: `-host <address>` only for a host entry; a network
    /// entry always by its mask (`-net <address> -netmask <mask>`, IPv6 `-prefixlen <length>`), a full-length one too.
    static func macKey(_ network: IPNetwork, hostEntry: Bool) -> [String] {
        let family = network.family == .ipv4 ? "-inet" : "-inet6"
        if hostEntry && network.prefixLength == network.family.bits { return [family, "-host", network.address.description] }
        if network.family == .ipv4 {
            return [family, "-net", network.address.description, "-netmask", IPAddress.mask(family: .ipv4, length: network.prefixLength).description]
        }
        return [family, "-net", network.address.description, "-prefixlen", String(network.prefixLength)]
    }

    /// `removal` of a reported route; nil also when it is `ambiguous` or `noCommand`.
    public static func removal(_ route: ServerRoute, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        guard !route.ambiguous, !route.noCommand else { return nil }
        return route.sessionRoute.flatMap { removal($0, tools: tools) }
    }
}
