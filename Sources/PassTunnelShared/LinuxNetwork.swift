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
    /// of a tunnel kind (`Netlink.Link.isTunnel`: tun and tap, ppp, WireGuard, OpenVPN's data channel offload, IPsec).
    public static func tunnels(addresses: [InterfaceAddress], links: [Netlink.Link]) -> Set<String> {
        Set(addresses.filter(\.pointToPoint).map(\.name)).union(links.filter(\.isTunnel).map(\.name))
    }

    #if os(Linux)
    /// `IFF_UP`, `IFF_LOOPBACK`, `IFF_POINTOPOINT` (`linux/if.h`).
    static let up: UInt32 = 0x1, loopback: UInt32 = 0x8, pointToPoint: UInt32 = 0x10

    /// Every IPv4 and IPv6 address of every interface (`getifaddrs`), with its prefix length and the
    /// interface's flags.
    public static func interfaceAddresses() -> [InterfaceAddress] {
        var first: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&first) == 0 else { return [] }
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

    /// The links (rtnetlink), for their kinds; empty when they cannot be read.
    public static func links() -> [Netlink.Link] {
        var links: [Netlink.Link] = []
        _ = Netlink.dump(Netlink.getLink) { type, body in
            if type == Netlink.newLink, links.count < maxRoutes, let link = Netlink.Link(body) { links.append(link) }
        }
        return links
    }

    /// The tunnel interfaces now (`tunnels(addresses:links:)`).
    public static func tunnelInterfaces() -> Set<String> {
        tunnels(addresses: interfaceAddresses(), links: links())
    }

    /// At most this many routes (and links) are read: a client's tables are far smaller.
    public static let maxRoutes = 100_000
    #endif
}
