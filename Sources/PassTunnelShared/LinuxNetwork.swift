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

    /// The kernel's default rules, as priority and table: IPv4 `0 local`, `32766 main`, `32767 default`; IPv6
    /// `0 local`, `32766 main`.
    static let defaultRules: [UInt8: [[UInt32]]] = [
        Netlink.inet: [[0, 255], [32766, 254], [32767, 253]], Netlink.inet6: [[0, 255], [32766, 254]]
    ]

    /// Whether `rules` are exactly the kernel's defaults (#325): for IPv4 exactly `defaultRules` (each a lookup with no
    /// selector, not inverted, suppressing nothing), for IPv6 exactly its defaults or none at all (IPv6 off). Anything
    /// else (a VPN's own table, a mark, a source rule, another priority, a suppress attribute, an attribute this does
    /// not know) is policy routing: what a route of the main table carries can then not be told from the main table.
    public static func rulesArePlain(_ rules: [Netlink.Rule]) -> Bool {
        let plain = rules.allSatisfy { rule in
            rule.action == Netlink.toTable && rule.selectors.isEmpty && !rule.invert && rule.suppressPrefixLength == nil
                && !rule.suppressInterfaceGroup && !rule.malformed
        }
        guard plain else { return false }
        func set(_ family: UInt8) -> [[UInt32]] {
            rules.filter { $0.family == family }.map { [$0.priority, $0.table] }.sorted { ($0[0], $0[1]) < ($1[0], $1[1]) }
        }
        let v6 = set(Netlink.inet6)
        return set(Netlink.inet) == defaultRules[Netlink.inet] && (v6.isEmpty || v6 == defaultRules[Netlink.inet6])
    }

    /// A route no command can be sure of beside it (`kernelRoutesAndGate`): several next hops, a nexthop object, a
    /// forwarding attribute this reader does not model (`RTA_VIA`, …), a TOS or a source selector.
    public static func isIrregular(_ route: Netlink.Route) -> Bool {
        route.hasMultipath || route.nextHops.count > 1 || route.nexthopID != nil || route.unmodeled || route.tos != 0
            || route.sourceLength > 0 || !route.source.isEmpty
    }

    /// The interfaces that are tunnels whatever their name: the point-to-point ones among `addresses`, and the links
    /// of a tunnel or encapsulating kind (`Netlink.encapsulatingKinds`).
    public static func tunnels(addresses: [InterfaceAddress], links: [Netlink.Link]) -> Set<String> {
        Set(addresses.filter(\.pointToPoint).map(\.name)).union(links.filter(isEncapsulating).map(\.name))
    }

    static func isEncapsulating(_ link: Netlink.Link) -> Bool { link.kind.map(Netlink.encapsulatingKinds.contains) ?? false }

    /// Every interface as `InterfaceState`: the links (rtnetlink) with their kinds, and the addresses (`getifaddrs`)
    /// with their flags and prefixes; nil when either could not be read.
    public static func interfaceStates(addresses: [InterfaceAddress]?, links: [Netlink.Link]?) -> [String: InterfaceState]? {
        guard let addresses, let links else { return nil }
        var out: [String: InterfaceState] = [:]
        for link in links {
            out[link.name] = InterfaceState(up: link.flags & up != 0, running: link.flags & running != 0, tunnel: isEncapsulating(link))
        }
        for entry in addresses {
            // An address of an interface no link names: its flags from `getifaddrs`, never known to run.
            var state = out[entry.name] ?? InterfaceState(up: entry.up, running: false)
            state.pointToPoint = state.pointToPoint || entry.pointToPoint
            if let length = entry.prefixLength, let network = IPNetwork(address: entry.address.masked(length), prefixLength: length) {
                state.networks.append(network)
            } else {
                state.incomplete.insert(entry.address.family)
            }
            out[entry.name] = state
        }
        return out
    }

    /// `IFF_UP`, `IFF_LOOPBACK`, `IFF_POINTOPOINT`, `IFF_RUNNING` (`linux/if.h`).
    static let up: UInt32 = 0x1, loopback: UInt32 = 0x8, pointToPoint: UInt32 = 0x10, running: UInt32 = 0x40

    #if os(Linux)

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

    /// #325's reading of the routes of every table (`Netlink.strictDump`), the main table's as
    /// `KernelRoute.linuxDetailed` gives them; nil when the dump fails or is not over by `deadline` (on
    /// `SessionRoutes.bootClock`), holds more than `limit` messages (counted before any filtering: an incomplete
    /// reading is none), or a message or a main-table route in it cannot be read (`Netlink.Route.malformed`,
    /// `KernelRoute.isMalformed`). openconnect's hook keeps its own reader (`LinuxOpenConnectSystem`).
    public static func kernelRoutes(deadline: TimeInterval = SessionRoutes.bootClock() + 2, limit: Int = maxRoutes) -> [KernelRoute]? {
        kernelRoutesAndGate(deadline: deadline, limit: limit)?.routes
    }

    /// `kernelRoutes`, with `irregularElsewhere`: whether a route of another table than the main one came with several
    /// next hops (`RTA_MULTIPATH`), a nexthop object (`RTA_NH_ID`), a TOS or a source selector (the main table's own say
    /// so in their entries): the whole dump's gate for a printed command, taken before the main table is picked out.
    public static func kernelRoutesAndGate(
        deadline: TimeInterval = SessionRoutes.bootClock() + 2, limit: Int = maxRoutes
    ) -> (routes: [KernelRoute], irregularElsewhere: Bool)? {
        var routes: [Netlink.Route] = []
        var malformed = false
        let read = Netlink.strictDump(Netlink.getRoute, deadline: deadline, maxMessages: limit) { type, body in
            guard type == Netlink.newRoute else { return }
            if body.count < 12 { malformed = true }
            if let route = Netlink.Route(body) {
                if route.malformed { malformed = true }
                routes.append(route)
            }
        }
        guard read, !malformed, !routes.contains(where: KernelRoute.isMalformed), !routes.contains(where: KernelRoute.hasBadAddresses)
        else { return nil }
        let detailed = KernelRoute.linuxDetailed(routes) { index in
            var name = [CChar](repeating: 0, count: Int(IF_NAMESIZE) + 1)
            return if_indextoname(UInt32(bitPattern: index), &name) != nil ? String(cString: name) : nil
        }
        return (detailed, routes.contains { $0.table != Netlink.mainTable && Self.isIrregular($0) })
    }

    /// The routing rules of both families (rtnetlink, `Netlink.strictDump`); nil when the dump fails, or a rule
    /// message in it cannot be read whole (`Netlink.Rule.malformed`, a payload too short).
    public static func readRules(deadline: TimeInterval = SessionRoutes.bootClock() + 2) -> [Netlink.Rule]? {
        var rules: [Netlink.Rule] = []
        var malformed = false
        let read = Netlink.strictDump(Netlink.getRule, deadline: deadline, maxMessages: maxRoutes) { type, body in
            guard type == Netlink.newRule else { return }
            guard body.count >= 12 else { return malformed = true }
            if let rule = Netlink.Rule(body) {
                if rule.malformed { malformed = true }
                rules.append(rule)
            }
        }
        return read && !malformed ? rules : nil
    }

    /// The links (rtnetlink), for their kinds; empty when they cannot be read.
    public static func links() -> [Netlink.Link] { readLinks() ?? [] }

    /// `links`; nil when the dump fails.
    public static func readLinks(deadline: TimeInterval = SessionRoutes.bootClock() + 2) -> [Netlink.Link]? {
        var links: [Netlink.Link] = []
        let read = Netlink.strictDump(Netlink.getLink, deadline: deadline, maxMessages: maxRoutes) { type, body in
            if type == Netlink.newLink, let link = Netlink.Link(body) { links.append(link) }
        }
        return read ? links : nil
    }

    /// `interfaceStates` of this computer now.
    public static func interfaceStates(deadline: TimeInterval = SessionRoutes.bootClock() + 2) -> [String: InterfaceState]? {
        interfaceStates(addresses: readInterfaceAddresses(), links: readLinks(deadline: deadline))
    }

    /// The tunnel interfaces now (`tunnels(addresses:links:)`).
    public static func tunnelInterfaces() -> Set<String> {
        tunnels(addresses: interfaceAddresses(), links: links())
    }

    /// At most this many routes (and links) are read: a client's tables are far smaller.
    public static let maxRoutes = 100_000
    #endif
}
