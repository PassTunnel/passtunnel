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

    public init(address: String, gateway: String, interface: String, prefixLength: Int? = nil) {
        self.address = address
        self.gateway = gateway
        self.interface = interface
        self.prefixLength = prefixLength ?? IPAddress(address)?.family.bits ?? 32
    }

    enum CodingKeys: String, CodingKey { case address, gateway, interface, prefixLength = "prefix_length" }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.init(
            address: try c.decode(String.self, forKey: .address), gateway: try c.decode(String.self, forKey: .gateway),
            interface: try c.decode(String.self, forKey: .interface), prefixLength: try c.decodeIfPresent(Int.self, forKey: .prefixLength))
    }

    /// Whether the destination is one address (a server's).
    public var isHost: Bool { prefixLength == (IPAddress(address)?.family.bits ?? 32) }

    /// `203.0.113.10/32 via 192.168.1.1 on en0`, for logs.
    public var description: String { "\(address)/\(prefixLength) via \(gateway) on \(interface)" }

    /// The route as `SessionRoutes` keeps it; nil when a part is not one, or it is no route the records take.
    public var sessionRoute: SessionRoutes.Route? {
        guard let address = IPAddress(address), let gateway = IPAddress(gateway),
            let network = IPNetwork(address: address, prefixLength: prefixLength), network.address == address
        else { return nil }
        return SessionRoutes.Route(line: Substring("\(network) \(gateway) \(interface)"))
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

    /// Whether `route` (its entry `entry` of `table`) leads nowhere, as far as the kernel's own report establishes it:
    /// `states` were read and name the interface; the interface is no tunnel (by the kernel's report, or by name);
    /// the entry is not one of several next hops and not declared on-link; none of the interface's addresses has a
    /// full-length prefix (then its prefixes say nothing of its gateways); no prefix of the interface holds the gateway,
    /// nor any route of the table to the interface itself (on-link); and an IPv6 link-local gateway is not on an
    /// interface that is up. Anything that cannot be established is "not dead".
    public static func isDead(
        _ route: SessionRoutes.Route, entry: KernelRoute, table: [KernelRoute], states: [String: InterfaceState]?
    ) -> Bool {
        guard let states, let state = states[route.interface] else { return false }
        guard !state.pointToPoint, !state.tunnel, !isTunnelInterface(route.interface), !entry.multipath, !entry.onLink else {
            return false
        }
        guard !state.networks.contains(where: { $0.prefixLength == $0.family.bits }) else { return false }
        if state.networks.contains(where: { $0.contains(route.gateway) }) { return false }
        let onLink = table.contains { other in
            other.gateway == nil && !other.reject && other.interface == route.interface && other.network.prefixLength > 0
                && other.network.contains(route.gateway)
        }
        if onLink { return false }
        if route.gateway.isLinkLocal && state.up { return false }
        return true
    }

    /// Every route of `routes` that leads nowhere (`isDead`) among those the records take (`SessionRoutes.candidates`),
    /// host routes and networks: what `diagnose` reports. Whose it is says nothing here.
    public static func dead(routes: [KernelRoute], states: [String: InterfaceState]?) -> [ServerRoute] {
        var out: [ServerRoute] = []
        for (route, entry) in SessionRoutes.candidates(routes, tunnels: tunnels(states)) where isDead(route, entry: entry, table: routes, states: states) {
            out.append(route.serverRoute)
        }
        return out
    }

    /// `dead` on `system` now; nil when its routing table cannot be read.
    public static func dead(on system: OpenConnectSystem) -> [ServerRoute]? {
        guard let routes = system.routes() else { return nil }
        return dead(routes: routes, states: system.interfaceStates())
    }

    /// The interfaces `states` reports as tunnels or point-to-point links.
    public static func tunnels(_ states: [String: InterfaceState]?) -> Set<String> {
        Set((states ?? [:]).filter { $0.value.tunnel || $0.value.pointToPoint }.keys)
    }

    /// The tunnel interface through which a route that captures all traffic leaves (`default`, `0/1`, `128/1`, …): a
    /// VPN that takes every packet. nil when there is none.
    public static func fullTunnel(in routes: [KernelRoute], tunnels: Set<String> = []) -> String? {
        routes.first { route in
            route.holdsDestination && !route.reject && route.network.prefixLength <= 1
                && (isTunnelInterface(route.interface) || tunnels.contains(route.interface))
        }?.interface
    }

    /// The command that removes exactly `route`, every selector the platform's command takes: on the Mac `route -n
    /// delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1` (the gateway; a link-local IPv6 one with its
    /// interface); on Linux `ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev eth0 metric 100` (the metric when the
    /// table gave one). nil for a route the records do not take.
    public static func removal(_ route: SessionRoutes.Route, metric: UInt32? = nil, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        guard isEligible(network: route.network, gateway: route.gateway, interface: route.interface),
            let via = OpenConnectPlan.Gateway(address: route.gateway, interface: route.interface)
        else { return nil }
        let effect = OpenConnectCommand.Effect.deleteRoute(OpenConnectPlan.Route(route.network, via: .gateway(via)))
        switch tools {
        case .macOS:
            let gateway =
                route.gateway.isLinkLocal && route.gateway.family == .ipv6 ? "\(route.gateway)%\(route.interface)" : route.gateway.description
            return OpenConnectCommand(
                executable: OpenConnectCommand.route, arguments: ["-n", "delete"] + OpenConnectCommand.destination(route.network) + [gateway],
                effect: effect)
        case .linux(let ip):
            var arguments = [
                route.network.family == .ipv4 ? "-4" : "-6", "route", "del", route.network.description, "via", route.gateway.description,
                "dev", route.interface
            ]
            if let metric { arguments += ["metric", String(metric)] }
            return OpenConnectCommand(executable: ip, arguments: arguments, effect: effect)
        }
    }

    /// `removal` of a reported route.
    public static func removal(_ route: ServerRoute, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        route.sessionRoute.flatMap { removal($0, tools: tools) }
    }
}
