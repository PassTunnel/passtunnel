import Foundation

#if canImport(Glibc)
import Glibc
#endif

/// Linux's network as the client and passtunneld read it, without privileges or programs: the interfaces' addresses
/// (`getifaddrs`), the main table's routes and the tunnel devices (rtnetlink dumps, `Netlink`). openconnect's hook
/// (`LinuxOpenConnectSystem`, which reads through this) and the routes left behind (#325, `ServerRoutes`) see the same.
public enum LinuxNetwork {
    /// An address on an interface, with what `getifaddrs` says of the interface.
    public struct InterfaceAddress: Equatable {
        public var name: String
        public var address: IPAddress
        public var prefixLength: Int?
        public var up: Bool
        public var loopback: Bool
        public var pointToPoint: Bool

        public init(name: String, address: IPAddress, prefixLength: Int?, up: Bool, loopback: Bool = false, pointToPoint: Bool = false) {
            self.name = name
            self.address = address
            self.prefixLength = prefixLength
            self.up = up
            self.loopback = loopback
            self.pointToPoint = pointToPoint
        }
    }

    /// The networks of the addresses of every interface that is up, but loopback and point-to-point links
    /// (tunnels, whose address is no network this computer is on): the prefixes the kernel puts on-link for them,
    /// from the interfaces' own addresses, not from the routing table, which another session's routes into its
    /// tunnel could mimic.
    public static func attached(_ addresses: [InterfaceAddress]) -> [OpenConnectPlan.Attached] {
        var out: [OpenConnectPlan.Attached] = []
        for entry in addresses where entry.up && !entry.loopback && !entry.pointToPoint {
            guard let length = entry.prefixLength, length > 0, length < entry.address.family.bits,
                let network = IPNetwork(address: entry.address.masked(length), prefixLength: length)
            else { continue }
            let attached = OpenConnectPlan.Attached(network, interface: entry.name)
            if !out.contains(attached) { out.append(attached) }
        }
        return out
    }

    /// The interfaces that are tunnels whatever their name: the point-to-point ones among `addresses`, and the links
    /// of a tunnel or encapsulating kind (`Netlink.encapsulatingKinds`).
    /// The tables of the default rules: `local` (255), `main` (254), `default` (253).
    static let defaultTables: Set<UInt32> = [255, 254, 253]

    /// Whether `rules` are the kernel's defaults only (#325): each sends every packet to `local`, `main` or `default`,
    /// with no selector, not inverted and suppressing nothing. Anything else (a VPN's own table, a mark, a source rule)
    /// is policy routing: what a route of the main table carries can then not be told from the main table.
    public static func rulesArePlain(_ rules: [Netlink.Rule]) -> Bool {
        rules.allSatisfy { rule in
            rule.action == Netlink.toTable && defaultTables.contains(rule.table) && rule.selectors.isEmpty && !rule.invert
                && rule.suppressPrefixLength == nil
        }
    }

    public static func tunnels(addresses: [InterfaceAddress], links: [Netlink.Link]) -> Set<String> {
        Set(addresses.filter(\.pointToPoint).map(\.name)).union(links.filter(isEncapsulating).map(\.name))
    }

    static func isEncapsulating(_ link: Netlink.Link) -> Bool { link.kind.map(Netlink.encapsulatingKinds.contains) ?? false }

    /// Every interface as `InterfaceState`: the links (rtnetlink) with their kinds, and the addresses (`getifaddrs`)
    /// with their flags and prefixes; nil when either could not be read.
    public static func interfaceStates(addresses: [InterfaceAddress]?, links: [Netlink.Link]?) -> [String: InterfaceState]? {
        guard let addresses, let links else { return nil }
        var out: [String: InterfaceState] = [:]
        for link in links { out[link.name] = InterfaceState(up: false, tunnel: isEncapsulating(link)) }
        for entry in addresses {
            var state = out[entry.name] ?? InterfaceState(up: false)
            state.up = state.up || entry.up
            state.pointToPoint = state.pointToPoint || entry.pointToPoint
            if let length = entry.prefixLength, let network = IPNetwork(address: entry.address.masked(length), prefixLength: length) {
                state.networks.append(network)
            }
            out[entry.name] = state
        }
        return out
    }

    #if os(Linux)
    /// `IFF_UP`, `IFF_LOOPBACK`, `IFF_POINTOPOINT` (`linux/if.h`).
    static let up: UInt32 = 0x1, loopback: UInt32 = 0x8, pointToPoint: UInt32 = 0x10

    /// Every IPv4 and IPv6 address of every interface (`getifaddrs`), with its prefix length and the
    /// interface's flags.
    public static func interfaceAddresses() -> [InterfaceAddress] { readInterfaceAddresses() ?? [] }

    /// `interfaceAddresses`; nil when `getifaddrs` fails.
    public static func readInterfaceAddresses() -> [InterfaceAddress]? {
        var first: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&first) == 0 else { return nil }
        defer { freeifaddrs(first) }
        var out: [InterfaceAddress] = []
        var cursor = first
        while let entry = cursor?.pointee {
            defer { cursor = entry.ifa_next }
            guard let name = entry.ifa_name, let sa = entry.ifa_addr, let address = address(sa) else { continue }
            let flags = entry.ifa_flags
            out.append(
                InterfaceAddress(
                    name: String(cString: name), address: address,
                    prefixLength: entry.ifa_netmask.flatMap { Self.address($0)?.maskLength },
                    up: flags & Self.up != 0, loopback: flags & Self.loopback != 0,
                    pointToPoint: flags & Self.pointToPoint != 0))
        }
        return out
    }

    /// The address of a `sockaddr_in` or `sockaddr_in6`; nil for another family.
    public static func address(_ sa: UnsafeMutablePointer<sockaddr>) -> IPAddress? {
        switch Int32(sa.pointee.sa_family) {
        case AF_INET:
            return sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { pointer in
                withUnsafeBytes(of: pointer.pointee.sin_addr) { IPAddress(bytes: Array($0)) }
            }
        case AF_INET6:
            return sa.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { pointer in
                withUnsafeBytes(of: pointer.pointee.sin6_addr) { IPAddress(bytes: Array($0)) }
            }
        default:
            return nil
        }
    }

    /// The routes of every table (`Netlink.dump`), the main table's as `KernelRoute.linux` gives them; nil when
    /// the dump fails.
    public static func kernelRoutes() -> [KernelRoute]? {
        var routes: [Netlink.Route] = []
        let read = Netlink.dump(Netlink.getRoute) { type, body in
            if type == Netlink.newRoute, routes.count < maxRoutes, let route = Netlink.Route(body) { routes.append(route) }
        }
        guard read else { return nil }
        return KernelRoute.linux(routes) { index in
            var name = [CChar](repeating: 0, count: Int(IF_NAMESIZE) + 1)
            return if_indextoname(UInt32(bitPattern: index), &name) != nil ? String(cString: name) : nil
        }
    }

    /// The routing rules of both families (rtnetlink); nil when the dump fails.
    public static func readRules() -> [Netlink.Rule]? {
        var rules: [Netlink.Rule] = []
        let read = Netlink.dump(Netlink.getRule) { type, body in
            if type == Netlink.newRule, rules.count < maxRoutes, let rule = Netlink.Rule(body) { rules.append(rule) }
        }
        return read ? rules : nil
    }

    /// The links (rtnetlink), for their kinds; empty when they cannot be read.
    public static func links() -> [Netlink.Link] { readLinks() ?? [] }

    /// `links`; nil when the dump fails.
    public static func readLinks() -> [Netlink.Link]? {
        var links: [Netlink.Link] = []
        let read = Netlink.dump(Netlink.getLink) { type, body in
            if type == Netlink.newLink, links.count < maxRoutes, let link = Netlink.Link(body) { links.append(link) }
        }
        return read ? links : nil
    }

    /// `interfaceStates` of this computer now.
    public static func interfaceStates() -> [String: InterfaceState]? {
        interfaceStates(addresses: readInterfaceAddresses(), links: readLinks())
    }

    /// The tunnel interfaces now (`tunnels(addresses:links:)`).
    public static func tunnelInterfaces() -> Set<String> {
        tunnels(addresses: interfaceAddresses(), links: links())
    }

    /// At most this many routes (and links) are read: a client's tables are far smaller.
    public static let maxRoutes = 100_000
    #endif
}
