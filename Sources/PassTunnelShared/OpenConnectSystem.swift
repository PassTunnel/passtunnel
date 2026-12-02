import Foundation

/// What the hook reads from and changes on the system, behind a protocol: the hook's logic (`OpenConnectHook`)
/// runs against a fake in the tests, which records every command and every DNS write, and against
/// `MacOpenConnectSystem` in the Mac's hook and helper and `LinuxOpenConnectSystem` in passtunneld
/// (docs/ARCHITECTURE.md, "The hook", steps 4 and 7). The changes are the plan's (`OpenConnectPlan.Change`);
/// how each one is made is `OpenConnectCommand`'s argument lists (for the platform's `tools`) and, on the Mac,
/// `OpenConnectDNSSettings`' keys, both pure and tested to the byte.
public protocol OpenConnectSystem: AnyObject {
    /// The programs the changes are made with: the Mac's `ifconfig` and `route`, or Linux's `ip`.
    var tools: OpenConnectCommand.Tools { get }
    /// The interface's index; nil when there is no such interface.
    func interfaceIndex(_ name: String) -> UInt32?
    /// An interface's MTU and whether it is up (`IFF_UP`); nil when there is no such interface.
    func interfaceLink(_ name: String) -> (mtu: Int, up: Bool)?
    /// The addresses on an interface (empty when there is none).
    func interfaceAddresses(_ name: String) -> [IPAddress]
    /// The networks attached to the Mac's interfaces (`OpenConnectPlan.Underlay.attached`).
    func attachedNetworks() -> [OpenConnectPlan.Attached]
    /// Every IPv4 and IPv6 route of the routing table; nil when it cannot be read.
    func routes() -> [KernelRoute]?
    /// #325's reading of the table, for a session's routes only (openconnect's hook keeps `routes`, as it was): the
    /// same routes with what #325 tells apart (`KernelRoute.hostEntry`, `metric`, `multipath`, `opaque`), nil when the
    /// table cannot be read whole and checked or holds more than `limit` entries, counted before any filtering (a
    /// snapshot of part of a table is none).
    func sessionRoutes(limit: Int) -> [KernelRoute]?
    /// The interfaces that are tunnels whatever their name: point-to-point links, and on Linux the kernel's tunnel
    /// devices (never a route left behind goes through one).
    func tunnelInterfaces() -> Set<String>
    /// Every interface as the kernel reports it now (`InterfaceState`), by name; nil when that could not be read, which
    /// is never taken for interfaces without addresses (#325: a route is known dead only from a successful reading).
    func interfaceStates() -> [String: InterfaceState]?
    /// Runs one program from its fixed path with its argument list, for at most `timeout` seconds.
    func run(_ command: OpenConnectCommand, timeout: TimeInterval) -> OpenConnectCommand.Result
    /// #325's removal: `run` until `deadline` on `clock` (monotonic), a clock step making it no longer nor shorter.
    func run(_ command: OpenConnectCommand, until deadline: TimeInterval, clock: @escaping () -> TimeInterval) -> OpenConnectCommand.Result
    /// Writes a session's dynamic DNS keys (and removes those `settings` leaves out), all at once.
    func setDNS(_ settings: OpenConnectDNSSettings) -> Bool
    /// Whether the system has a session's dynamic DNS keys as `settings` writes them.
    func hasDNS(_ settings: OpenConnectDNSSettings) -> Bool
    /// Removes a session's dynamic DNS keys; true also when there were none.
    func removeDNS(service: String) -> Bool
    /// Why the last `setDNS` failed, when the system can say (Linux: `DNSApplier`'s reason); nil otherwise.
    var dnsFailure: String? { get }
}

extension OpenConnectCommand {
    /// The output of a command `run(_:until:clock:)` never spawned: its deadline was over (#325).
    public static let noTimeLeft = "no time left"
}

extension OpenConnectSystem {
    public var tools: OpenConnectCommand.Tools { .macOS }
    public func tunnelInterfaces() -> Set<String> { [] }
    public func interfaceStates() -> [String: InterfaceState]? { nil }
    public func sessionRoutes(limit: Int) -> [KernelRoute]? { routes().flatMap { $0.count <= limit ? $0 : nil } }
    public func run(_ command: OpenConnectCommand, until deadline: TimeInterval, clock: @escaping () -> TimeInterval) -> OpenConnectCommand.Result {
        guard deadline - clock() > 0 else { return .init(status: nil, output: OpenConnectCommand.noTimeLeft) }
        return run(command, timeout: deadline - clock())
    }
    public var dnsFailure: String? { nil }
}

/// An interface as the kernel reports it (`OpenConnectSystem.interfaceStates`).
public struct InterfaceState: Equatable, Sendable {
    /// `IFF_UP`.
    public var up: Bool
    /// `IFF_RUNNING`: the link is up as well (carrier, association).
    public var running: Bool
    /// `IFF_POINTOPOINT`: a link to one peer (a tunnel, or a serial link), whose own prefixes say nothing of its gateways.
    public var pointToPoint: Bool
    /// Linux: a link of a tunnel kind (`Netlink.tunnelKinds`).
    public var tunnel: Bool
    /// Its addresses, each with its prefix length (a full-length one included).
    public var networks: [IPNetwork]
    /// The families of which an address had a netmask that could not be read (or an address that could not): what its
    /// prefixes hold is then unknown, so no route on it is ever known dead (#325).
    public var incomplete: Set<IPAddress.Family> = []

    public init(up: Bool, running: Bool? = nil, pointToPoint: Bool = false, tunnel: Bool = false, networks: [IPNetwork] = []) {
        self.up = up
        self.running = running ?? up
        self.pointToPoint = pointToPoint
        self.tunnel = tunnel
        self.networks = networks
    }
}

/// A route of the routing table, as the hook compares it with the routes it adds.
public struct KernelRoute: Equatable, Sendable {
    public var network: IPNetwork
    /// The next hop's address (`RTF_GATEWAY`); nil for a route to an interface.
    public var gateway: IPAddress?
    /// The interface the route leaves through (`lo0` for a reject route).
    public var interface: String
    /// `RTF_REJECT` or `RTF_BLACKHOLE`.
    public var reject: Bool
    /// `RTF_IFSCOPE`: only for traffic bound to the interface; an unscoped route of the same destination is
    /// another entry.
    public var scoped: Bool
    /// Made by the kernel for a destination in use or a neighbour (`RTF_WASCLONED`, `RTF_LLINFO`): an added
    /// route replaces it, so it never stands in the way.
    public var cloned: Bool
    /// Linux: a source-specific route (`from <prefix>`): only for traffic from that prefix, another entry than
    /// a route of the same destination for all traffic. In #325's view (`KernelRoute.linuxDetailed`) a route for one TOS
    /// only as well.
    public var sourceSpecific: Bool
    /// Linux, #325's view only: one of several next hops of a route, or a route that came with `RTA_MULTIPATH` (however
    /// many hops it held). The fields below are #325's view only as well; openconnect's (`KernelRoute.linux`,
    /// `parseDump`) leaves them at their defaults, so its comparisons are as they were.
    public var multipath: Bool = false
    /// Linux: the next hop is declared on-link (`RTNH_F_ONLINK`), whatever the interface's prefixes say.
    public var onLink: Bool = false
    /// Linux: the route's metric (`RTA_PRIORITY`), which a delete names; nil on the Mac.
    public var metric: UInt32? = nil
    /// The Mac: a host entry (`RTF_HOST`, `route add -host`), another key than a network entry of the same full-length
    /// prefix (`route add -net … -netmask 255.255.255.255`, which OpenVPN's server route is); a delete names the one it
    /// means. Always false on Linux.
    public var hostEntry: Bool = false
    /// Linux: the route uses a nexthop object (`RTA_NH_ID`), with or without its interface and gateway expanded into the
    /// route: what the object holds is not read here, so no command can name exactly a route beside it.
    public var opaque: Bool = false

    public init(
        network: IPNetwork, gateway: IPAddress? = nil, interface: String, reject: Bool = false, scoped: Bool = false, cloned: Bool = false,
        sourceSpecific: Bool = false
    ) {
        self.network = network
        self.gateway = gateway
        self.interface = interface
        self.reject = reject
        self.scoped = scoped
        self.cloned = cloned
        self.sourceSpecific = sourceSpecific
    }

    /// The entry a `route add` of `route` makes.
    public init(_ route: OpenConnectPlan.Route) {
        switch route.via {
        case .interface(let name): self.init(network: route.network, interface: name)
        case .gateway(let gateway): self.init(network: route.network, gateway: gateway.address, interface: gateway.interface)
        case .reject:
            let loopback = route.network.family == .ipv4 ? IPAddress("127.0.0.1") : IPAddress("::1")
            self.init(network: route.network, gateway: loopback, interface: "lo0", reject: true)
        }
    }

    /// Whether a `route add` of this destination would find this entry in its way: an unscoped route for all
    /// traffic (not source-specific) the kernel does not replace by itself. `is` and the default gateway
    /// (`Underlay`) only ever see such routes.
    public var holdsDestination: Bool { !scoped && !cloned && !sourceSpecific }

    /// Whether this entry is `route` as the hook adds it: the same destination and the same next hop (the
    /// interface, the gateway on its interface, or a reject route).
    public func `is`(_ route: OpenConnectPlan.Route) -> Bool {
        guard network == route.network, holdsDestination else { return false }
        switch route.via {
        case .interface(let name): return gateway == nil && !reject && interface == name
        case .gateway(let next): return gateway == next.address && !reject && interface == next.interface
        case .reject: return reject
        }
    }
}

/// One program the hook runs: a fixed absolute path and an argument list, never a shell. `effect` says what
/// it changes, for the tests' fake system; the real system runs `executable` with `arguments` and nothing else.
public struct OpenConnectCommand: Equatable, Sendable {
    public static let ifconfig = "/sbin/ifconfig"
    public static let route = "/sbin/route"

    /// The programs a platform's changes are made with.
    public enum Tools: Equatable, Sendable {
        /// `/sbin/ifconfig` and `/sbin/route`.
        case macOS
        /// iproute2's `ip`, at the path the system checked (`LinuxOpenConnectSystem`: the first of the fixed
        /// paths that passes `TrustedPath`).
        case linux(ip: String)
    }

    public enum Effect: Equatable, Sendable {
        case link(interface: String, mtu: Int)
        case linkDown(interface: String)
        case addAddress(interface: String, IPAddress)
        case deleteAddress(interface: String, IPAddress)
        case addRoute(OpenConnectPlan.Route)
        case deleteRoute(OpenConnectPlan.Route)
    }

    /// How a run ended: the exit status (nil: it did not start, or was killed at its time limit) and the
    /// start of what it printed, as one line (`VPNHook.oneLine`).
    public struct Result: Equatable, Sendable {
        public var status: Int32?
        public var output: String

        public init(status: Int32?, output: String = "") {
            self.status = status
            self.output = output
        }

        public var succeeded: Bool { status == 0 }

        /// `exit status 1: <output>`, `timed out`.
        public var summary: String {
            let head = status.map { "exit status \($0)" } ?? "did not finish"
            return output.isEmpty ? head : head + ": " + output
        }
    }

    public let executable: String
    public let arguments: [String]
    public let effect: Effect

    /// The command as one line, for the golden tests and the failure reasons.
    public var line: String { ([executable] + arguments).joined(separator: " ") }

    public init(executable: String, arguments: [String], effect: Effect) {
        self.executable = executable
        self.arguments = arguments
        self.effect = effect
    }

    /// The command that makes `effect` with `tools`.
    public init(_ effect: Effect, tools: Tools) {
        switch tools {
        case .macOS:
            switch effect {
            case .link(let interface, let mtu): self = .link(interface, mtu: mtu)
            case .linkDown(let interface): self = .linkDown(interface)
            case .addAddress(let interface, let address): self = .addAddress(interface, address)
            case .deleteAddress(let interface, let address): self = .deleteAddress(interface, address)
            case .addRoute(let route): self = .addRoute(route)
            case .deleteRoute(let route): self = .deleteRoute(route)
            }
        case .linux(let ip):
            self.init(executable: ip, arguments: Self.ipArguments(effect), effect: effect)
        }
    }

    /// `ifconfig utun5 mtu 1406 up`.
    public static func link(_ interface: String, mtu: Int) -> OpenConnectCommand {
        OpenConnectCommand(executable: ifconfig, arguments: [interface, "mtu", String(mtu), "up"], effect: .link(interface: interface, mtu: mtu))
    }

    /// `ifconfig utun5 down`: the tunnel carries nothing more before openconnect closes it.
    public static func linkDown(_ interface: String) -> OpenConnectCommand {
        OpenConnectCommand(executable: ifconfig, arguments: [interface, "down"], effect: .linkDown(interface: interface))
    }

    /// A host address: `ifconfig utun5 inet 10.0.0.2 10.0.0.2 netmask 255.255.255.255` (a point-to-point
    /// link to itself) or `ifconfig utun5 inet6 2001:db8::2 prefixlen 128`.
    public static func addAddress(_ interface: String, _ address: IPAddress) -> OpenConnectCommand {
        let a = address.description
        let arguments =
            address.family == .ipv4
            ? [interface, "inet", a, a, "netmask", "255.255.255.255"] : [interface, "inet6", a, "prefixlen", "128"]
        return OpenConnectCommand(executable: ifconfig, arguments: arguments, effect: .addAddress(interface: interface, address))
    }

    /// `ifconfig utun5 inet 10.0.0.2 delete`, `ifconfig utun5 inet6 2001:db8::2 delete`.
    public static func deleteAddress(_ interface: String, _ address: IPAddress) -> OpenConnectCommand {
        OpenConnectCommand(
            executable: ifconfig, arguments: [interface, address.family == .ipv4 ? "inet" : "inet6", address.description, "delete"],
            effect: .deleteAddress(interface: interface, address))
    }

    /// `route -n add <destination> <next hop>`:
    ///
    ///     route -n add -inet -net 0.0.0.0 -netmask 128.0.0.0 -interface utun5
    ///     route -n add -inet -host 192.0.2.10 198.51.100.1
    ///     route -n add -inet -host 192.0.2.10 -interface ppp0                       (a gateway link without an address)
    ///     route -n add -inet6 -net 2001:db8:: -prefixlen 32 fe80::1%en0             (a link-local next hop names its interface)
    ///     route -n add -inet6 -net :: -prefixlen 1 ::1 -reject
    public static func addRoute(_ route: OpenConnectPlan.Route) -> OpenConnectCommand {
        var arguments = ["-n", "add"] + destination(route.network)
        switch route.via {
        case .interface(let name):
            arguments += ["-interface", name]
        case .gateway(let gateway):
            if let address = gateway.address {
                arguments.append(address.isLinkLocal && address.family == .ipv6 ? "\(address)%\(gateway.interface)" : address.description)
            } else {
                arguments += ["-interface", gateway.interface]
            }
        case .reject:
            arguments += [route.network.family == .ipv4 ? "127.0.0.1" : "::1", "-reject"]
        }
        return OpenConnectCommand(executable: Self.route, arguments: arguments, effect: .addRoute(route))
    }

    /// `route -n delete <destination>`: the hook checks the routing table first that the entry there is
    /// still the one it added (`KernelRoute.is`), so the next hop is left out.
    public static func deleteRoute(_ route: OpenConnectPlan.Route) -> OpenConnectCommand {
        OpenConnectCommand(executable: Self.route, arguments: ["-n", "delete"] + destination(route.network), effect: .deleteRoute(route))
    }

    /// Linux: `ip`'s argument list for `effect`, every address family and prefix length spelled out, never a
    /// name `ip` would look up:
    ///
    ///     ip link set dev tun0 up mtu 1406                              revert: ip link set dev tun0 down
    ///     ip -4 addr add 10.11.0.2/32 peer 10.11.0.2 dev tun0           revert: ip -4 addr del … (the same)
    ///     ip -6 addr add 2001:db8:1::2/128 dev tun0                     revert: ip -6 addr del … (the same)
    ///     ip -4 route add 0.0.0.0/1 dev tun0
    ///     ip -4 route add 192.0.2.10/32 via 198.51.100.1 dev eth0
    ///     ip -4 route add 192.0.2.10/32 dev ppp0                       (a gateway link without an address)
    ///     ip -6 route add 2001:db8:5::/48 via fe80::1 dev eth0         (a link-local next hop with its interface)
    ///     ip -6 route add unreachable ::/1
    ///
    /// A route's revert is `route del` with the same destination and next hop (and type), so the kernel deletes
    /// only that route, never another one of the destination.
    static func ipArguments(_ effect: Effect) -> [String] {
        func family(_ f: IPAddress.Family) -> String { f == .ipv4 ? "-4" : "-6" }
        func address(_ verb: String, _ interface: String, _ a: IPAddress) -> [String] {
            a.family == .ipv4
                ? ["-4", "addr", verb, "\(a)/32", "peer", a.description, "dev", interface]
                : ["-6", "addr", verb, "\(a)/128", "dev", interface]
        }
        func route(_ verb: String, _ r: OpenConnectPlan.Route) -> [String] {
            let head = [family(r.network.family), "route", verb]
            switch r.via {
            case .interface(let name): return head + [r.network.description, "dev", name]
            case .gateway(let gateway):
                let via = gateway.address.map { ["via", $0.description] } ?? []
                return head + [r.network.description] + via + ["dev", gateway.interface]
            case .reject: return head + ["unreachable", r.network.description]
            }
        }
        switch effect {
        case .link(let interface, let mtu): return ["link", "set", "dev", interface, "up", "mtu", String(mtu)]
        case .linkDown(let interface): return ["link", "set", "dev", interface, "down"]
        case .addAddress(let interface, let a): return address("add", interface, a)
        case .deleteAddress(let interface, let a): return address("del", interface, a)
        case .addRoute(let r): return route("add", r)
        case .deleteRoute(let r): return route("del", r)
        }
    }

    /// `-inet -host A`, `-inet -net A -netmask M`, `-inet6 -host A`, `-inet6 -net A -prefixlen L`: always
    /// the family and the length spelled out, never a class or a name.
    static func destination(_ network: IPNetwork) -> [String] {
        let family = network.family == .ipv4 ? "-inet" : "-inet6"
        if network.prefixLength == network.family.bits { return [family, "-host", network.address.description] }
        if network.family == .ipv4 {
            return [family, "-net", network.address.description, "-netmask", IPAddress.mask(family: .ipv4, length: network.prefixLength).description]
        }
        return [family, "-net", network.address.description, "-prefixlen", String(network.prefixLength)]
    }
}

/// A session's DNS as dynamic keys of the system configuration (`SCDynamicStore`), never a `Setup:` key:
/// `State:/Network/Service/passtunnel-<uid>-<profile id>/DNS`, and for a full tunnel `/IPv4` and `/IPv6` (for
/// the families the tunnel has an address of). They disappear on restart and are removed by the revert.
///
/// How the DNS wins (configd's IPMonitor builds the resolver configuration from the `State:` services):
/// - **Split tunnel:** the `DNS` entity alone, with `SupplementalMatchDomains`: a resolver for those domains,
///   whatever the primary service is (what OpenVPN's own macOS `dns-updown` writes for its split DNS).
/// - **Split tunnel without domains** (the server named DNS servers only): the `DNS` entity alone, with
///   `SupplementalMatchDomains` = `("")`, so the primary service, and with it the default route, stays as it
///   was. What configd's source (`dns-configuration.c`) shows: `add_supplemental` makes a resolver of each
///   match domain and leaves out the domain name of the empty one, and gives it a search order of half the
///   default one (`DEFAULT_SEARCH_ORDER` / 2, plus a step per service and per domain), where the primary
///   service's resolver gets `DEFAULT_SEARCH_ORDER` unless it has its own. `compareDomain` sorts resolvers
///   without a domain ahead of those with one, but between two without a domain it decides nothing (it answers
///   "less than" both ways and never reaches the order), so which of the two `scutil --dns` lists first is not
///   fixed by configd; `dns_configuration_set` does expect a supplemental resolver without a domain as the
///   default one. That the system's resolver then asks this one for every name rests on its lower order and is
///   to be confirmed on a Mac. A lookup scoped to an interface (to the Wi-Fi's, say) uses that interface's
///   scoped resolver, so its DNS, never this one.
/// - **Full tunnel:** the service is made the primary one, whose `DNS` entity becomes the default resolver
///   (`State:/Network/Global/DNS`, resolver #1 of `scutil --dns`). IPMonitor elects the primary service among
///   those with a router: `OverridePrimary` = 1 ranks a service first, but a service without `Router` is not
///   eligible and keeps only scoped settings (as the system's own `utun` services, which carry
///   `PrimaryRank Scoped`, show in `scutil`). So the `IPv4`/`IPv6` entities name the tunnel as the router: the
///   tunnel's own address on its point-to-point link (`Router`), with `Addresses`, the host mask and
///   `InterfaceName`. OpenVPN's `dns-updown` gets the same result by rewriting the primary service's `Setup:`
///   DNS, which PassTunnel never does: a crash would leave it changed for good.
public struct OpenConnectDNSSettings: Equatable, Sendable {
    /// A property list value, as the keys hold them.
    public enum Value: Equatable, Sendable {
        case string(String)
        case strings([String])
        case number(Int)
        case numbers([Int])
    }

    public let service: String
    /// Every key and its dictionary.
    public let values: [String: [String: Value]]
    /// The plan's DNS these keys are made from: what Linux applies through `DNSApplier` instead.
    public let dns: OpenConnectPlan.DNS

    public static func key(service: String, entity: String) -> String { "State:/Network/Service/\(service)/\(entity)" }

    /// The keys of a service, all of which a revert removes.
    public static func keys(service: String) -> [String] { ["IPv4", "IPv6", "DNS"].map { key(service: service, entity: $0) } }

    /// The keys `keys(service:)` holds that this set-up leaves out, removed when it is written.
    public var removedKeys: [String] { Self.keys(service: service).filter { values[$0] == nil } }

    /// For `dns` on a tunnel with `addresses`:
    /// - `DNS`: `ServerAddresses`; `SearchDomains` when there are any; `SupplementalMatchDomains` when the DNS is
    ///   not primary (the names resolved through the tunnel; `("")`, every name, when there are none).
    /// - only when the DNS is primary (a full tunnel): `IPv4` with `Addresses`, `SubnetMasks`
    ///   (`255.255.255.255`), `Router` (the tunnel's address), `InterfaceName` and `OverridePrimary` = 1, and
    ///   `IPv6` likewise with `PrefixLength` (128), for each family the tunnel has an address of.
    public init(_ dns: OpenConnectPlan.DNS, addresses: [IPAddress]) {
        self.dns = dns
        service = dns.service
        var values: [String: [String: Value]] = [:]
        if dns.primary {
            for family in [IPAddress.Family.ipv4, .ipv6] {
                let own = addresses.filter { $0.family == family }
                guard let first = own.first else { continue }
                var entity: [String: Value] = [
                    "Addresses": .strings(own.map(\.description)), "Router": .string(first.description),
                    "InterfaceName": .string(dns.interface), "OverridePrimary": .number(1)
                ]
                if family == .ipv4 {
                    entity["SubnetMasks"] = .strings(own.map { _ in "255.255.255.255" })
                } else {
                    entity["PrefixLength"] = .numbers(own.map { _ in 128 })
                }
                values[Self.key(service: dns.service, entity: family == .ipv4 ? "IPv4" : "IPv6")] = entity
            }
        }
        var entity: [String: Value] = ["ServerAddresses": .strings(dns.servers.map(\.description))]
        if !dns.searchDomains.isEmpty { entity["SearchDomains"] = .strings(dns.searchDomains) }
        if !dns.primary { entity["SupplementalMatchDomains"] = .strings(dns.matchDomains.isEmpty ? [""] : dns.matchDomains) }
        values[Self.key(service: dns.service, entity: "DNS")] = entity
        self.values = values
    }
}

extension OpenConnectPlan.Underlay {
    /// The underlay the routing table and the interfaces give, for a tunnel on `tunnel`: per family the
    /// unscoped default route, unless it leaves through the tunnel itself (a service the system made primary
    /// for a full tunnel's DNS); then the one scoped default route (`RTF_IFSCOPE`) of another interface that is
    /// no tunnel, if there is exactly one. The attached networks come from the interfaces' own addresses.
    public init(routes: [KernelRoute], attached: [OpenConnectPlan.Attached], tunnel: String) {
        func defaultGateway(_ family: IPAddress.Family) -> OpenConnectPlan.Gateway? {
            let defaults = routes.filter {
                $0.network.family == family && $0.network.prefixLength == 0 && !$0.reject && !$0.cloned && !$0.sourceSpecific
            }
            if let main = defaults.first(where: { !$0.scoped }), main.interface != tunnel {
                return OpenConnectPlan.Gateway(address: main.gateway, interface: main.interface)
            }
            let others = defaults.filter {
                $0.scoped && $0.interface != tunnel && !$0.interface.hasPrefix("utun") && !$0.interface.hasPrefix("ipsec")
            }
            guard let only = others.first, others.allSatisfy({ $0.gateway == only.gateway && $0.interface == only.interface }) else {
                return nil
            }
            return OpenConnectPlan.Gateway(address: only.gateway, interface: only.interface)
        }
        self.init(ipv4: defaultGateway(.ipv4), ipv6: defaultGateway(.ipv6), attached: attached)
    }
}
