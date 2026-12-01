import Foundation

/// A host route to a VPN server that an earlier session left behind and that can no longer work (#325).
///
/// OpenVPN with `redirect-gateway`, openfortivpn and openconnect's hook pin the server to the network the Mac is on
/// when they connect: a host route (`/32`, `/128`) to the server's address through the gateway of that moment. The
/// tool removes it when it ends normally; a tool that is killed (the helper's `SIGKILL` after `stopGrace`, an
/// interrupted launch) or crashes leaves it in the routing table. While the Mac stays on that network it does no
/// harm (the next OpenVPN finds it there, "File exists", and uses it). Once the Mac is on another network, its
/// gateway is on no network the Mac is attached to, every connection to the server fails before a packet leaves
/// (`connect()`: `EADDRNOTAVAIL`, "Can't assign requested address"), and it stays until the Mac restarts. This is
/// such a route as it is reported (`diagnose`, a failure) and removed (`HelperRequest.removeServerRoute`).
public struct ServerRoute: Codable, Equatable, Hashable, Sendable {
    /// The destination's address: the server's for a host route ("203.0.113.10"), the network's otherwise.
    public var address: String
    /// The gateway it goes through, of a network the Mac is not on ("192.168.1.1").
    public var gateway: String
    /// The interface it names ("en0").
    public var interface: String
    /// The destination's prefix length: 32 or 128 for a host route (a server's), less for a network a session routed
    /// around its tunnel (`SessionRoutes`). In JSON always (`prefix_length`); a reply without it is a host route.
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

    /// The route as `SessionRoutes` keeps it; nil when a part is not one.
    public var sessionRoute: SessionRoutes.Route? {
        guard let address = IPAddress(address), let gateway = IPAddress(gateway),
            let network = IPNetwork(address: address, prefixLength: prefixLength), network.address == address
        else { return nil }
        return SessionRoutes.Route(line: Substring("\(network) \(gateway) \(interface)"))
    }
}

/// Finds and removes such routes (`ServerRoute`). Pure: the routing table and the attached networks come from an
/// `OpenConnectSystem` (`MacOpenConnectSystem` on the Mac), a fake in the tests.
public enum ServerRoutes {
    /// Names of tunnel interfaces (and the Mac's own tunnelling pseudo-interfaces): a route through one belongs to a
    /// tunnel, PassTunnel's or another VPN product's, and is never one of these.
    static let tunnelPrefixes = ["utun", "ipsec", "ppp", "tun", "tap", "gif", "stf", "wg", "tailscale", "zt"]

    /// Whether `name` is a tunnel interface (`tunnelPrefixes` and a unit number, or nothing after it).
    public static func isTunnelInterface(_ name: String) -> Bool {
        tunnelPrefixes.contains { name.hasPrefix($0) && name.dropFirst($0.count).allSatisfy(\.isNumber) }
    }

    /// Every host route in `routes` that cannot work, whatever its destination: a host route (`/32`, `/128`) that
    /// holds its destination (unscoped, not made by the kernel, not source-specific), is no reject route, goes
    /// through a gateway address of its own family on an interface that is no tunnel (`isTunnelInterface`), and whose
    /// gateway is on none of the networks attached to that interface now (`attached`, the interfaces that are up).
    /// A route to a server on a network the Mac is on keeps working and is never one of them, nor is a route through
    /// a link-local IPv6 gateway on an interface that is up (`fe80::/64` is attached there). `tunnels`: further
    /// interfaces that are tunnels whatever their name (`OpenConnectSystem.tunnelInterfaces`: point-to-point links,
    /// and on Linux the kernel's tunnel devices, which OpenVPN may give a name of the config's).
    public static func leftBehind(
        routes: [KernelRoute], attached: [OpenConnectPlan.Attached], tunnels: Set<String> = []
    ) -> [ServerRoute] {
        var out: [ServerRoute] = []
        for route in routes {
            let family = route.network.family
            guard route.network.prefixLength == family.bits, route.holdsDestination, !route.reject,
                let gateway = route.gateway, gateway.family == family, !gateway.isSpecial, !gateway.isIPv4Embedded,
                !route.network.address.isSpecial, !route.network.address.isLinkLocal,
                OpenConnectPlan.Gateway.isInterfaceName(route.interface), !isTunnelInterface(route.interface),
                !tunnels.contains(route.interface)
            else { continue }
            let reachable = attached.contains { $0.interface == route.interface && $0.network.contains(gateway) }
            guard !reachable else { continue }
            let found = ServerRoute(address: route.network.address.description, gateway: gateway.description, interface: route.interface)
            if !out.contains(found) { out.append(found) }
        }
        return out
    }

    /// Every route through a gateway that can no longer work, a host route or a network's (`diagnose`): what
    /// `leftBehind` takes for a host route, for any prefix but those that capture all traffic (`default`, `0/1`,
    /// `128/1`). Whose it is says nothing here; removing one needs a record (`SessionRoutes`) or, for a host route, the
    /// profile's server (`HelperCore.removeServerRoute`).
    public static func dead(routes: [KernelRoute], attached: [OpenConnectPlan.Attached], tunnels: Set<String> = []) -> [ServerRoute] {
        SessionRoutes.throughGateways(routes, tunnels: tunnels).filter { route in
            !route.network.address.isSpecial && !route.network.address.isLinkLocal && !route.gateway.isSpecial
                && !route.gateway.isIPv4Embedded && !isAttached(route.gateway, on: route.interface, attached)
        }.map(\.serverRoute)
    }

    /// Whether `gateway` is on a network attached to `interface` now.
    public static func isAttached(_ gateway: IPAddress, on interface: String, _ attached: [OpenConnectPlan.Attached]) -> Bool {
        attached.contains { $0.interface == interface && $0.network.contains(gateway) }
    }

    /// `dead` on `system` now; nil when its routing table cannot be read.
    public static func dead(on system: OpenConnectSystem) -> [ServerRoute]? {
        guard let routes = system.routes() else { return nil }
        return dead(routes: routes, attached: system.attachedNetworks(), tunnels: system.tunnelInterfaces())
    }

    /// The route of `leftBehind` to `address`; nil when there is none.
    public static func leftBehind(
        to address: IPAddress, routes: [KernelRoute], attached: [OpenConnectPlan.Attached], tunnels: Set<String> = []
    ) -> ServerRoute? {
        leftBehind(routes: routes, attached: attached, tunnels: tunnels).first { IPAddress($0.address) == address }
    }

    /// The routes of `leftBehind` on `system` now; nil when its routing table cannot be read.
    public static func leftBehind(on system: OpenConnectSystem) -> [ServerRoute]? {
        guard let routes = system.routes() else { return nil }
        return leftBehind(routes: routes, attached: system.attachedNetworks(), tunnels: system.tunnelInterfaces())
    }

    /// The tunnel interface through which a route that captures all traffic leaves (`default`, `0/1` and `128/1`,
    /// `::/1` and `8000::/1`): a VPN that takes every packet. nil when there is none.
    public static func fullTunnel(in routes: [KernelRoute], tunnels: Set<String> = []) -> String? {
        routes.first { route in
            route.holdsDestination && !route.reject && route.network.prefixLength <= 1
                && (isTunnelInterface(route.interface) || tunnels.contains(route.interface))
        }?.interface
    }

    /// The command that removes `route` (`route -n delete -inet -host 203.0.113.10` on the Mac, `ip -4 route del
    /// 203.0.113.10/32 via 192.168.1.1 dev eth0` on Linux); nil for a route that is not one of `leftBehind`'s
    /// shape.
    public static func removal(_ route: ServerRoute, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        guard let recorded = route.sessionRoute else { return nil }
        return removal(recorded, tools: tools)
    }

    /// The command that removes a route through a gateway (`route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0`;
    /// `ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev eth0`); nil for a next hop no route can have.
    public static func removal(_ route: SessionRoutes.Route, tools: OpenConnectCommand.Tools) -> OpenConnectCommand? {
        guard let via = OpenConnectPlan.Gateway(address: route.gateway, interface: route.interface) else { return nil }
        return OpenConnectCommand(.deleteRoute(OpenConnectPlan.Route(route.network, via: .gateway(via))), tools: tools)
    }
}
