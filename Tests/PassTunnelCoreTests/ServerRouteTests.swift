import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared
@testable import PassTunnelVPNConfig

/// Routes through a gateway that lead nowhere (#325): when one is known dead (`ServerRoutes.isDead`, only from what the
/// kernel reported), the exact command that removes one, the request, and how a failure tells a local error. Every
/// routing table here is a fixture; nothing reads or changes the real one.
final class ServerRouteTests: XCTestCase {
    static func route(
        _ network: String, via gateway: String? = nil, _ interface: String = "en0", reject: Bool = false, scoped: Bool = false,
        cloned: Bool = false
    ) -> KernelRoute {
        KernelRoute(
            network: IPNetwork(network)!, gateway: gateway.flatMap(IPAddress.init), interface: interface, reject: reject, scoped: scoped,
            cloned: cloned)
    }

    static func state(_ networks: [String], up: Bool = true, pointToPoint: Bool = false, tunnel: Bool = false) -> InterfaceState {
        // An interface's address with its prefix length, as the system gives them ("192.168.1.5/24").
        let parsed = networks.map { text -> IPNetwork in
            let parts = text.split(separator: "/")
            return IPNetwork(address: IPAddress(String(parts[0]))!, prefixLength: Int(parts[1])!)!
        }
        return InterfaceState(up: up, pointToPoint: pointToPoint, tunnel: tunnel, networks: parsed)
    }

    /// The Mac of #325: on 172.30.1.0/24 now, with the route an earlier session added on 192.168.1.0/24.
    static let issueTable = [
        route("0.0.0.0/0", via: "172.30.1.1"),
        route("172.30.1.0/24"),
        route("203.0.113.10/32", via: "192.168.1.1")
    ]
    static let issueStates = ["en0": state(["172.30.1.5/24", "fe80::5/64"]), "utun4": state(["10.8.0.6/32"], pointToPoint: true)]
    static let issueRoute = ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
    static let issueRecord = SessionRoutes.Route(network: IPNetwork("203.0.113.10/32")!, gateway: IPAddress("192.168.1.1")!, interface: "en0")
    /// How the messages name this computer.
    #if os(Linux)
    static let thisMachine = "this computer", theMachine = "the computer", ThisMachine = "This computer"
    static let thisCommand = "this command", command = "sudo ip -4 route del 203.0.113.10/32 via 192.168.1.1 dev en0"
    #else
    static let thisMachine = "this Mac", theMachine = "the Mac", ThisMachine = "This Mac"
    static let thisCommand = "this command in Terminal",
        command = "sudo /sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1"
    #endif

    func dead(_ table: [KernelRoute], _ states: [String: InterfaceState]?) -> [ServerRoute] {
        ServerRoutes.dead(routes: table, states: states)
    }

    // MARK: known dead, or not

    func testTheRouteOfTheIssueIsDead() {
        XCTAssertEqual(dead(Self.issueTable, Self.issueStates), [Self.issueRoute])
        XCTAssertEqual(Self.issueRoute.description, "203.0.113.10/32 via 192.168.1.1 on en0")
    }

    /// What cannot be established is never "dead".
    func testWhatCannotBeEstablishedIsNotDead() {
        XCTAssertEqual(dead(Self.issueTable, nil), [], "the interfaces could not be read")
        XCTAssertEqual(dead(Self.issueTable, ["en1": Self.state(["172.30.1.5/24"])]), [], "the interface is gone")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["172.30.1.5/32"])]), [], "a full-length prefix")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["172.30.1.5/24"], pointToPoint: true)]), [], "point-to-point")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["172.30.1.5/24"], tunnel: true)]), [], "a tunnel by the kernel's word")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["192.168.1.5/24"])]), [], "the router's network is attached")
        // A gateway outside the prefix that the table makes on-link through the interface.
        XCTAssertEqual(dead(Self.issueTable + [Self.route("192.168.1.1/32")], Self.issueStates), [], "on-link")
        var multipath = Self.issueTable[2]
        multipath.multipath = true
        XCTAssertEqual(dead([multipath], Self.issueStates), [], "one of several next hops")
        var onLink = Self.issueTable[2]
        onLink.onLink = true
        XCTAssertEqual(dead([onLink], Self.issueStates), [], "declared on-link")
        // Never by name in the other direction: a physical interface with a tunnel's name is left alone.
        XCTAssertEqual(dead([Self.route("203.0.113.10/32", via: "192.168.1.1", "wg0")], ["wg0": Self.state(["172.30.1.5/24"])]), [])
        // An IPv6 link-local router.
        XCTAssertEqual(dead([Self.route("2001:db8:5::11/128", via: "fe80::1")], Self.issueStates), [])
        // Wi-Fi off, reassociating, or waiting for DHCP: a link that is down, not running, or without an address of the
        // family (a link-local one does not count) may be back on the old network a moment later.
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state([], up: false)]), [], "down")
        XCTAssertEqual(
            dead(Self.issueTable, ["en0": InterfaceState(up: true, running: false, networks: [IPNetwork("172.30.1.0/24")!])]), [], "not running")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state([])]), [], "no address")
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["169.254.7.1/16", "fe80::5/64"])]), [], "link-local only")
        // No sign of another working network: no default route, one through the old gateway, or one into a tunnel.
        XCTAssertEqual(dead(Array(Self.issueTable.dropFirst()), Self.issueStates), [], "no default route")
        XCTAssertEqual(
            dead([Self.route("0.0.0.0/0", via: "192.168.1.1")] + Self.issueTable.dropFirst(), Self.issueStates), [], "the old gateway as default")
        XCTAssertEqual(
            dead([Self.route("0.0.0.0/0", via: "10.8.0.1", "utun4")] + Self.issueTable.dropFirst(), Self.issueStates), [], "into a tunnel")
        XCTAssertEqual(
            dead([Self.route("0.0.0.0/0", via: "198.51.100.1")] + Self.issueTable.dropFirst(), Self.issueStates), [],
            "a default gateway on no network of its interface")
    }

    /// The edges of the positive evidence: a device-only (on-link) default makes every gateway on the interface
    /// reachable; a reject route is neither on-link nor a default; an IPv6 default says nothing of IPv4; a full-length
    /// address beside a shorter one; and a dead IPv6 route is told as such.
    func testTheDeadChecksEdges() throws {
        XCTAssertEqual(dead(Self.issueTable + [Self.route("0.0.0.0/0", "en0")], Self.issueStates), [], "default dev en0 scope link")
        XCTAssertEqual(dead(Self.issueTable + [Self.route("192.168.0.0/16", "en0", reject: true)], Self.issueStates), [Self.issueRoute])
        let rejectDefault = [Self.route("0.0.0.0/0", "en0", reject: true), Self.issueTable[1], Self.issueTable[2]]
        XCTAssertEqual(dead(rejectDefault, Self.issueStates), [], "a reject default is no working network")
        let v6Default = [Self.route("::/0", via: "2001:db8:1::1"), Self.issueTable[1], Self.issueTable[2]]
        XCTAssertEqual(dead(v6Default, ["en0": Self.state(["172.30.1.5/24", "2001:db8:1::5/64"])]), [], "an IPv6 default only")
        // A full-length address of the gateway's family: its prefixes say nothing of the gateway. One of the other family
        // (the dual-stack #325 case: en0 with an IPv6 /128 beside its IPv4 /24) changes nothing for an IPv4 route.
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state(["172.30.1.5/24", "172.30.9.9/32"])]), [], "a full-length address too")
        XCTAssertEqual(
            dead(Self.issueTable, ["en0": Self.state(["172.30.1.5/24", "2001:db8:1::5/128", "fe80::1/64"])]).map(\.place),
            ["203.0.113.10/32 192.168.1.1 en0"], "an IPv6 /128 keeps no IPv4 route")
        let v6Table = [
            Self.route("::/0", via: "2001:db8:1::1"), Self.route("2001:db8:1::/64"), Self.route("2001:db8:5::11/128", via: "2001:db8:9::1")
        ]
        XCTAssertEqual(
            dead(v6Table, ["en0": Self.state(["2001:db8:1::5/64"])]).map(\.place), ["2001:db8:5::11/128 2001:db8:9::1 en0"], "IPv6, dead")
        // A scoped route is a competitor unless the kernel marks it a clone (the cache entry of a connection).
        XCTAssertEqual(
            dead(Self.issueTable + [Self.route("203.0.113.10/32", via: "172.30.1.1", scoped: true)], Self.issueStates).first?.ambiguous, true)
        XCTAssertEqual(
            dead(Self.issueTable + [Self.route("203.0.113.10/32", via: "192.168.1.1", scoped: true, cloned: true)], Self.issueStates).first?
                .ambiguous, false)
        // Anything of the whole table that is no plain route (a nexthop object, several next hops, a TOS selector): no
        // command, but the route is no competitor's, so a failure may still be put down to it.
        for mark in [\KernelRoute.opaque, \KernelRoute.multipath, \KernelRoute.sourceSpecific] {
            var other = Self.route("10.9.0.0/16", "")
            other[keyPath: mark] = true
            let found = try XCTUnwrap(dead(Self.issueTable + [other], Self.issueStates).first)
            XCTAssertFalse(found.ambiguous)
            XCTAssertTrue(found.noCommand)
            XCTAssertNil(ServerRoutes.removal(found, tools: .linux(ip: "/usr/sbin/ip")))
            XCTAssertNil(ServerRouteLeftBehind(found).command)
        }
        // An address of the interface whose netmask could not be read: never dead.
        var incomplete = Self.issueStates
        incomplete["en0"]?.incomplete = [.ipv4]
        XCTAssertEqual(dead(Self.issueTable, incomplete), [])
    }

    /// The one rule for every route the records, the removals and `diagnose` deal with.
    func testTheEligibleRoutes() {
        func eligible(_ network: String, _ gateway: String, _ interface: String = "en0") -> Bool {
            ServerRoutes.isEligible(network: IPNetwork(network)!, gateway: IPAddress(gateway)!, interface: interface)
        }
        XCTAssertTrue(eligible("203.0.113.10/32", "192.168.1.1"))
        XCTAssertTrue(eligible("10.1.0.0/16", "192.168.1.1"))
        XCTAssertTrue(eligible("0.0.0.0/2", "192.168.1.1"), "a /2 is no default route")
        XCTAssertFalse(eligible("0.0.0.0/1", "192.168.1.1"))
        XCTAssertFalse(eligible("0.0.0.0/0", "192.168.1.1"))
        XCTAssertFalse(eligible("127.0.0.0/8", "192.168.1.1"))
        XCTAssertFalse(eligible("224.0.0.0/4", "192.168.1.1"))
        XCTAssertFalse(eligible("169.254.1.0/24", "192.168.1.1"))
        XCTAssertFalse(eligible("10.1.0.0/16", "0.0.0.0"))
        XCTAssertFalse(eligible("10.1.0.0/16", "2001:db8::1"))
        XCTAssertFalse(eligible("10.1.0.0/16", "192.168.1.1", "-x"))
        XCTAssertNil(SessionRoutes.Route(line: "0.0.0.0/1 192.168.1.1 en0"), "a record cannot hold what the rule refuses")
        XCTAssertEqual(
            dead(Array(Self.issueTable.prefix(2)) + [Self.route("0.0.0.0/2", via: "192.168.1.1")], Self.issueStates),
            [ServerRoute(address: "0.0.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 2)], "diagnose shows what may be removed")
    }

    /// Every selector the platform's command takes. The Mac: the entry's own key, a network entry of a full-length prefix
    /// (OpenVPN's server route, `-net … -netmask 255.255.255.255`) by its mask, only a host entry (`RTF_HOST`) by `-host`,
    /// and the gateway. Linux: gateway, device and metric.
    func testTheRemovalCommand() throws {
        func line(_ route: SessionRoutes.Route, _ tools: OpenConnectCommand.Tools = .macOS) throws -> String {
            try XCTUnwrap(ServerRoutes.removal(route, tools: tools)).line
        }
        func record(_ network: String, _ gateway: String = "192.168.1.1", host: Bool = false, metric: UInt32? = nil) -> SessionRoutes.Route {
            SessionRoutes.Route(network: IPNetwork(network)!, gateway: IPAddress(gateway)!, interface: "en0", hostEntry: host, metric: metric)
        }
        XCTAssertEqual(try line(Self.issueRecord), "/sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1")
        XCTAssertEqual(try line(record("203.0.113.10/32", host: true)), "/sbin/route -n delete -inet -host 203.0.113.10 192.168.1.1")
        XCTAssertEqual(try line(record("10.1.0.0/16")), "/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1")
        XCTAssertEqual(
            try line(record("10.1.0.0/16", host: true)), "/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1",
            "only a full length can be a host entry")
        XCTAssertEqual(
            try line(record("2001:db8:5::11/128", "2001:db8:1::1")), "/sbin/route -n delete -inet6 -net 2001:db8:5::11 -prefixlen 128 2001:db8:1::1")
        XCTAssertEqual(
            try line(record("2001:db8:5::11/128", "2001:db8:1::1", host: true)), "/sbin/route -n delete -inet6 -host 2001:db8:5::11 2001:db8:1::1")
        XCTAssertEqual(try line(record("2001:db8:5::/48", "fe80::1")), "/sbin/route -n delete -inet6 -net 2001:db8:5:: -prefixlen 48 fe80::1%en0")
        XCTAssertEqual(
            try line(record("10.1.0.0/16", metric: 100), .linux(ip: "/usr/sbin/ip")),
            "/usr/sbin/ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev en0 metric 100")
        XCTAssertEqual(
            try line(record("203.0.113.10/32"), .linux(ip: "/usr/sbin/ip")), "/usr/sbin/ip -4 route del 203.0.113.10/32 via 192.168.1.1 dev en0")
        XCTAssertNil(ServerRoutes.removal(ServerRoute(address: "vpn.example.com", gateway: "192.168.1.1", interface: "en0"), tools: .macOS))
        var ambiguous = Self.issueRoute
        ambiguous.ambiguous = true
        XCTAssertNil(ServerRoutes.removal(ambiguous, tools: .macOS), "no command when it would not name one route")
        XCTAssertNil(ServerRouteLeftBehind(ambiguous, profiles: []).command)
    }

    /// The kind of entry and the metric are part of a record and of a report.
    func testTheRecordKeepsTheEntrysKey() throws {
        let host = try XCTUnwrap(SessionRoutes.Route(line: "203.0.113.10/32 192.168.1.1 en0 host"))
        XCTAssertTrue(host.hostEntry)
        XCTAssertEqual(host.description, "203.0.113.10/32 192.168.1.1 en0 host")
        XCTAssertEqual(try XCTUnwrap(SessionRoutes.Route(line: "10.1.0.0/16 192.168.1.1 eth0 metric=100")).metric, 100)
        for bad in [
            "10.1.0.0/16 192.168.1.1 en0 host", "203.0.113.10/32 192.168.1.1 en0 host host", "10.1.0.0/16 192.168.1.1 en0 metric=01",
            "10.1.0.0/16 192.168.1.1 en0 metric=", "10.1.0.0/16 192.168.1.1 en0 other"
        ] {
            XCTAssertNil(SessionRoutes.Route(line: Substring(bad)), bad)
        }
        var entry = Self.issueTable[2]
        XCTAssertTrue(Self.issueRecord.matches(entry))
        entry.hostEntry = true
        XCTAssertFalse(Self.issueRecord.matches(entry), "a host entry is another key")
        entry.hostEntry = false
        entry.metric = 50
        XCTAssertFalse(Self.issueRecord.matches(entry), "another metric is another route")
        let report = host.serverRoute
        XCTAssertEqual(String(decoding: try JSONEncoder().encode(report), as: UTF8.self).contains(#""host_entry":true"#), true)
        XCTAssertEqual(try JSONDecoder().decode(ServerRoute.self, from: JSONEncoder().encode(report)), report)
        XCTAssertEqual(report.sessionRoute, host)
    }

    /// Linux's routing rules: only the kernel's defaults let a route of the main table be removed.
    func testPlainRoutingRules() {
        func rule(_ priority: UInt32, _ table: UInt32, family: UInt8 = Netlink.inet, selectors: [Netlink.Rule.Selector] = []) -> Netlink.Rule {
            Netlink.Rule(family: family, priority: priority, table: table, action: Netlink.toTable, selectors: selectors)
        }
        let defaults = [
            rule(0, 255), rule(32766, 254), rule(32767, 253), rule(0, 255, family: Netlink.inet6), rule(32766, 254, family: Netlink.inet6)
        ]
        XCTAssertTrue(LinuxNetwork.rulesArePlain(defaults))
        XCTAssertFalse(LinuxNetwork.rulesArePlain(defaults + [rule(32765, 51820)]), "a VPN's own table")
        XCTAssertFalse(LinuxNetwork.rulesArePlain(defaults + [rule(100, 254, selectors: [.mark(0xca6c, mask: .max)])]), "a mark")
        var suppress = rule(32764, 254)
        suppress.suppressPrefixLength = 0
        XCTAssertFalse(LinuxNetwork.rulesArePlain(defaults + [suppress]))
        var group = rule(32766, 254)
        group.suppressInterfaceGroup = true
        XCTAssertFalse(LinuxNetwork.rulesArePlain(Array(defaults.dropFirst(2)) + [rule(0, 255), group]), "lookup main suppress_ifgroup")
        XCTAssertFalse(LinuxNetwork.rulesArePlain([]), "no rules at all is no reading of the defaults")
        XCTAssertFalse(LinuxNetwork.rulesArePlain([rule(0, 255), rule(100, 254), rule(32767, 253)]), "another priority")
        XCTAssertFalse(LinuxNetwork.rulesArePlain(defaults + [rule(32766, 254)]), "twice")
        XCTAssertFalse(LinuxNetwork.rulesArePlain(defaults + [rule(500, 254, selectors: [.other(99)])]), "an attribute not known")
        XCTAssertTrue(LinuxNetwork.rulesArePlain(Array(defaults.prefix(3))), "IPv6 off")
        // The parser keeps suppress_ifgroup (FRA_SUPPRESS_IFGROUP, 13); -1 is none.
        func body(_ attributes: [(UInt16, UInt32)]) -> ArraySlice<UInt8> {
            var bytes: [UInt8] = [Netlink.inet, 0, 0, 0, 254, 0, 0, Netlink.toTable, 0, 0, 0, 0]
            for (type, value) in attributes {
                bytes += [8, 0, UInt8(type & 0xFF), UInt8(type >> 8)] + withUnsafeBytes(of: value.littleEndian) { Array($0) }
            }
            return bytes[...]
        }
        XCTAssertEqual(Netlink.Rule(body([(6, 32766), (13, 7)]))?.suppressInterfaceGroup, true)
        XCTAssertEqual(Netlink.Rule(body([(6, 32766), (13, 0xFFFF_FFFF)]))?.suppressInterfaceGroup, false)
    }

    /// A dump the kernel marks interrupted, or one that does not end on a message's end, is no reading at all.
    func testInterruptedAndTruncatedDumps() {
        func message(type: UInt16, flags: UInt16, payload: [UInt8] = [0, 0, 0, 0]) -> [UInt8] {
            let length = UInt32(Netlink.headerSize + payload.count)
            return withUnsafeBytes(of: length.littleEndian) { Array($0) } + withUnsafeBytes(of: type.littleEndian) { Array($0) }
                + withUnsafeBytes(of: flags.littleEndian) { Array($0) } + [UInt8](repeating: 0, count: 8) + payload
        }
        let whole = message(type: Netlink.newRoute, flags: 2) + message(type: Netlink.done, flags: 2)
        XCTAssertTrue(Netlink.isWhole(whole))
        XCTAssertFalse(Netlink.isWhole(message(type: Netlink.newRoute, flags: 2 | Netlink.dumpInterrupted)), "NLM_F_DUMP_INTR")
        XCTAssertFalse(Netlink.isWhole(Array(whole.dropLast(2))), "truncated")
    }

    /// Two routes to one destination: `diagnose` lists the dead one without a command.
    func testAnAmbiguousDestinationHasNoCommand() {
        var other = Self.route("203.0.113.10/32", via: "172.30.1.1")
        other.metric = 5
        let found = dead(Self.issueTable + [other], Self.issueStates)
        XCTAssertEqual(found.map(\.place), [Self.issueRoute.place])
        XCTAssertEqual(found.first?.ambiguous, true)
        XCTAssertNil(ServerRouteLeftBehind(found[0], profiles: []).command)
        XCTAssertFalse(ServerRouteLeftBehind(found[0], profiles: []).sentence.contains("sudo"))
        // A reject or a source- or TOS-specific route of the destination is a competitor too; a clone is not.
        var blackhole = Self.route("203.0.113.10/32", "lo0", reject: true)
        blackhole.gateway = nil
        XCTAssertEqual(dead(Self.issueTable + [blackhole], Self.issueStates).first?.ambiguous, true)
        var qualified = Self.route("203.0.113.10/32", via: "192.168.1.1")
        qualified.sourceSpecific = true
        XCTAssertEqual(dead(Self.issueTable + [qualified], Self.issueStates).first?.ambiguous, true)
        XCTAssertEqual(
            dead(Self.issueTable + [Self.route("203.0.113.10/32", via: "192.168.1.1", cloned: true)], Self.issueStates).first?.ambiguous, false)
    }

    #if os(macOS)
    /// A `NET_RT_DUMP` record as the kernel writes it: `rt_msghdr`, then the destination, gateway and (without
    /// `RTF_HOST`) mask as `sockaddr_in`.
    static func dumpRecord(
        _ destination: [UInt8], gateway: [UInt8], mask: [UInt8]?, flags: Int32, index: UInt16 = 1, addresses advertised: Int32? = nil,
        addresses raw: [UInt8]? = nil, version: Int32 = RTM_VERSION
    ) -> [UInt8] {
        func sin(_ address: [UInt8]) -> [UInt8] { [16, UInt8(AF_INET), 0, 0] + address + [UInt8](repeating: 0, count: 8) }
        let addresses = raw ?? (sin(destination) + sin(gateway) + (mask.map(sin) ?? []))
        var header = rt_msghdr()
        header.rtm_version = UInt8(version)
        header.rtm_type = UInt8(RTM_GET)
        header.rtm_index = index
        header.rtm_flags = flags
        header.rtm_addrs = advertised ?? (RTA_DST | RTA_GATEWAY | (mask == nil ? 0 : RTA_NETMASK))
        header.rtm_msglen = UInt16(MemoryLayout<rt_msghdr>.size + addresses.count)
        return withUnsafeBytes(of: header) { Array($0) } + addresses
    }

    /// Opt-in (`PASSTUNNEL_LIVE_TABLE_TESTS=1`, read only): this Mac's own table reads strictly, with the routes
    /// openconnect's reader sees.
    func testTheLiveTableReadsStrictly() throws {
        guard ProcessInfo.processInfo.environment["PASSTUNNEL_LIVE_TABLE_TESTS"] == "1" else { throw XCTSkip("reads this Mac's table: opt-in") }
        let system = MacOpenConnectSystem()
        let strict = try XCTUnwrap(system.sessionRoutes(limit: SessionRoutes.maxTableRoutes), "the strict reading failed on a real table")
        let legacy = try XCTUnwrap(system.routes())
        XCTAssertEqual(Set(strict.map(\.network)), Set(legacy.map(\.network)))
    }

    func strict(_ buffer: [UInt8], limit: Int = 100) -> [KernelRoute]? {
        KernelRoute.parseDumpStrictly(buffer, family: AF_INET, limit: limit)?.routes
    }

    /// #325's parse of the Mac's dump (`KernelRoute.parseDumpStrictly`) fails as a whole on any record it cannot read
    /// exactly: a socket address advertised and missing or cut short, a destination, netmask or gateway it cannot
    /// decode, another family, a mask that is no mask, host bits, another version, a buffer that ends inside a record,
    /// more records than the limit. openconnect's parse (`parseDump`) is as it was.
    func testTheStrictParseOfTheMacsDump() throws {
        let server: [UInt8] = [203, 0, 113, 0], router: [UInt8] = [192, 168, 1, 1]
        let flags = RTF_UP | RTF_GATEWAY | RTF_STATIC
        let good = Self.dumpRecord(server, gateway: router, mask: [255, 255, 255, 0], flags: flags)
        XCTAssertEqual(strict(good)?.map(\.network), [IPNetwork("203.0.113.0/24")!])
        XCTAssertEqual(strict(good + good)?.count, 2)
        XCTAssertEqual(strict([]), [])
        func sin(_ address: [UInt8], family: Int32 = AF_INET) -> [UInt8] { [16, UInt8(family), 0, 0] + address + [UInt8](repeating: 0, count: 8) }
        let bad: [(String, [UInt8])] = [
            (
                "the netmask advertised, not there",
                Self.dumpRecord(server, gateway: router, mask: nil, flags: flags, addresses: RTA_DST | RTA_GATEWAY | RTA_NETMASK)
            ),
            (
                "the netmask cut short",
                Self.dumpRecord(
                    server, gateway: router, mask: nil, flags: flags, addresses: RTA_DST | RTA_GATEWAY | RTA_NETMASK,
                    addresses: sin(server) + sin(router) + [16, UInt8(AF_INET), 0, 0])
            ),
            ("no mask", Self.dumpRecord(server, gateway: router, mask: [255, 0, 255, 0], flags: flags)),
            ("host bits", Self.dumpRecord([203, 0, 113, 7], gateway: router, mask: [255, 255, 255, 0], flags: flags)),
            (
                "the gateway of another family",
                Self.dumpRecord(
                    server, gateway: router, mask: nil, flags: flags, addresses: RTA_DST | RTA_GATEWAY,
                    addresses: sin(server) + [20, UInt8(AF_LINK), 1, 0] + [UInt8](repeating: 0, count: 16))
            ),
            ("the gateway missing", Self.dumpRecord(server, gateway: router, mask: nil, flags: flags, addresses: RTA_DST, addresses: sin(server))),
            (
                "the destination of another family",
                Self.dumpRecord(
                    server, gateway: router, mask: nil, flags: flags, addresses: RTA_DST | RTA_GATEWAY,
                    addresses: sin(server, family: AF_INET6) + sin(router))
            ),
            ("no destination", Self.dumpRecord(server, gateway: router, mask: nil, flags: flags, addresses: RTA_GATEWAY, addresses: sin(router))),
            ("another version", Self.dumpRecord(server, gateway: router, mask: [255, 255, 255, 0], flags: flags, version: RTM_VERSION + 1)),
            ("cut short", Array(good.dropLast(3))),
            ("a header cut short", good + [1, 2, 3])
        ]
        for (what, buffer) in bad {
            XCTAssertNil(strict(buffer), what)
            XCTAssertNil(strict(good + buffer), what)
            _ = KernelRoute.parseDump(good + buffer)  // and openconnect's parse does not trap
        }
        XCTAssertNil(strict(good + good, limit: 1), "more records than the limit")
        XCTAssertEqual(KernelRoute.parseDump(good + Array(good.dropLast(3))).count, 1, "openconnect's parse keeps what it read, as before")
    }

    /// The two full-width forms the Mac's table holds for one server, as `netstat -rn` and `route -n get` show them:
    /// OpenVPN's static network entry (`203.0.113.10/32 192.168.1.1 UGSc`, flags UP, GATEWAY, DONE, STATIC, PRCLONING,
    /// mask 255.255.255.255) and the kernel's clone for a connection (HOST, WASCLONED, IFSCOPE, IFREF). Only the first
    /// is a candidate, keyed by its mask; a static host entry (`route add -host`) is keyed by `-host`.
    func testTheMacsFullWidthEntries() throws {
        let server: [UInt8] = [203, 0, 113, 10], router: [UInt8] = [192, 168, 1, 1]
        let ifRef: Int32 = 0x400_0000
        let network = Self.dumpRecord(
            server, gateway: router, mask: [255, 255, 255, 255], flags: RTF_UP | RTF_GATEWAY | RTF_DONE | RTF_STATIC | RTF_PRCLONING)
        let clone = Self.dumpRecord(
            server, gateway: router, mask: nil, flags: RTF_UP | RTF_GATEWAY | RTF_HOST | RTF_DONE | RTF_WASCLONED | RTF_IFSCOPE | ifRef)
        let host = Self.dumpRecord(server, gateway: router, mask: nil, flags: RTF_UP | RTF_GATEWAY | RTF_HOST | RTF_STATIC)
        let parsed = try XCTUnwrap(strict(network + clone))
        XCTAssertEqual(parsed.count, 2)
        XCTAssertEqual(parsed.map(\.network), [IPNetwork("203.0.113.10/32")!, IPNetwork("203.0.113.10/32")!])
        XCTAssertEqual(parsed.map(\.hostEntry), [false, true])
        XCTAssertEqual(parsed.map(\.holdsDestination), [true, false], "the clone is never a candidate")
        let candidates = SessionRoutes.candidates(parsed)
        XCTAssertEqual(candidates.count, 1)
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(candidates[0].route, tools: .macOS)).line,
            "/sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1")
        let hostEntry = try XCTUnwrap(SessionRoutes.candidates(XCTUnwrap(strict(host))).first)
        XCTAssertTrue(hostEntry.route.hostEntry)
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(hostEntry.route, tools: .macOS)).line, "/sbin/route -n delete -inet -host 203.0.113.10 192.168.1.1")
    }
    #endif

    // MARK: the request (protocol 6)

    func testTheRequestDecodes() throws {
        let request = HelperRequest.removeSessionRoutes(profileID: "acme", timeout: 2.5)
        let data = try request.jsonData()
        XCTAssertEqual(
            String(decoding: data, as: UTF8.self), #"{"profile_id":"acme","protocol_version":6,"timeout_ms":2500,"type":"remove_session_routes"}"#)
        XCTAssertEqual(try HelperCore.decodeRequest(data), request)
        let long = Data(#"{"profile_id":"acme","protocol_version":6,"timeout_ms":60000,"type":"remove_session_routes"}"#.utf8)
        XCTAssertEqual(try HelperCore.decodeRequest(long), .removeSessionRoutes(profileID: "acme", timeout: HelperRequest.maxRouteRepairTimeout))
        XCTAssertThrowsError(
            try HelperCore.decodeRequest(Data(#"{"type":"remove_server_route","protocol_version":6,"address":"203.0.113.10"}"#.utf8))
        ) {
            XCTAssertEqual($0 as? HelperCore.RequestError, .unknownType("remove_server_route"), "no request names an address any more")
        }
        var response = HelperResponse.success()
        response.removedRoutes = [Self.issueRoute]
        response.keptRoutes = [KeptRoute(route: Self.issueRoute, reason: KeptRoute.Reason.notDead)]
        response.routesNotRecorded = "a1"
        let json = String(decoding: try response.jsonData(), as: UTF8.self)
        XCTAssertTrue(
            json.contains(#""removed_routes":[{"address":"203.0.113.10","gateway":"192.168.1.1","interface":"en0","prefix_length":32}]"#), json)
        XCTAssertTrue(json.contains(#""reason":"not_dead""#), json)
        XCTAssertTrue(json.contains(#""routes_not_recorded":"a1""#), json)
        let acknowledging = HelperRequest.removeSessionRoutes(profileID: "acme", timeout: 1, acknowledged: "a1")
        XCTAssertTrue(String(decoding: try acknowledging.jsonData(), as: UTF8.self).contains(#""acknowledged":"a1""#))
        XCTAssertEqual(try HelperCore.decodeRequest(acknowledging.jsonData()), acknowledging)
        XCTAssertEqual(try HelperResponse(jsonData: response.jsonData()), response)
    }

    func testRemoteHostsOfAConfig() {
        let config = """
            client
            remote vpn.example.com 1194 udp
            remote 203.0.113.10
            setenv opt remote backup.example.com 443 tcp
            <connection>
            remote conn.example.com 443 tcp
            </connection>
            <ca>
            remote not-a-remote.example.com
            </ca>
            remote too many words here x
            """
        XCTAssertEqual(
            OVPNSanitizer.remoteHosts(of: config), ["vpn.example.com", "203.0.113.10", "backup.example.com", "conn.example.com"])
    }

    // MARK: telling a local error

    static let tcpLog = """
        2026-11-30 09:41:00 Attempting to establish TCP connection with [AF_INET]203.0.113.10:443
        2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.10:443 failed: Can't assign requested address
        """
    static let udpLog = """
        2026-11-30 09:41:00 UDPv4 link remote: [AF_INET]203.0.113.10:1194
        2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)
        2026-11-30 09:41:10 Server poll timeout, restarting
        """

    /// The reason told (`localReason`) is the local error; the verdict, which decides retries, is as it always was.
    func testTheLogSaysTheErrorIsLocal() {
        XCTAssertEqual(VPNLog.verdict(Self.tcpLog), VPNLog.Verdict(kind: .unreachable, reason: "Can't assign requested address"))
        XCTAssertEqual(VPNLog.localReason(Self.tcpLog), "Can't assign requested address")
        XCTAssertEqual(VPNLog.verdict(Self.udpLog), VPNLog.Verdict(kind: .unreachable, reason: "Server poll timeout"))
        XCTAssertEqual(VPNLog.localReason(Self.udpLog), "Can't assign requested address")
        XCTAssertEqual(
            VPNLog.verdict("2026-11-30 09:41:10 Server poll timeout, restarting"), VPNLog.Verdict(kind: .unreachable, reason: "Server poll timeout"))
        XCTAssertTrue(PTError.isLocalConnectError("Can't assign requested address"))
        XCTAssertTrue(PTError.isLocalConnectError("Cannot assign requested address"))
        XCTAssertFalse(PTError.isLocalConnectError("Connection refused"))
    }

    /// A local error is the reason of its own try only: a later try's failure at another address wins over it.
    func testALaterRemoteFailureWinsOverAnEarlierLocalOne() {
        let log = """
            2026-11-30 09:41:00 UDPv4 link remote: [AF_INET]203.0.113.10:1194
            2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)
            2026-11-30 09:41:05 Attempting to establish TCP connection with [AF_INET]203.0.113.11:443
            2026-11-30 09:41:05 TCP: connect to [AF_INET]203.0.113.11:443 failed: Connection refused
            """
        XCTAssertEqual(VPNLog.verdict(log), VPNLog.Verdict(kind: .unreachable, reason: "Connection refused"))
        XCTAssertNil(VPNLog.localReason(log))
        let laterTry =
            Self.udpLog + "\n2026-11-30 09:41:20 UDPv4 link remote: [AF_INET]203.0.113.10:1194\n2026-11-30 09:41:30 Server poll timeout, restarting\n"
        XCTAssertEqual(VPNLog.verdict(laterTry), VPNLog.Verdict(kind: .unreachable, reason: "Server poll timeout"), "another try's timeout")
        XCTAssertNil(VPNLog.localReason(laterTry), "another try's timeout")
    }

    /// A UDP write that could not leave, and no poll timeout after it (OpenVPN ended first): the verdict, and so the
    /// retry decision, is what it always was (none: a failure, not retried); only the reason told says it was local.
    func testALocalErrorChangesNoRetryDecision() {
        let log =
            "2026-11-30 09:41:00 UDPv4 link remote: [AF_INET]203.0.113.10:1194\n"
            + "2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"
        XCTAssertNil(VPNLog.verdict(log), "as before #325")
        XCTAssertEqual(VPNLog.localReason(log), "Can't assign requested address")
        let failure = ConnectionFailure.of(PTError.connectFailed(VPNLog.tail(log)), log: log, handed: nil, at: Date(timeIntervalSince1970: 0))
        XCTAssertEqual(failure.kind, .failed, "not unreachable: no retry")
        XCTAssertEqual(failure.reason, "Can't assign requested address")
        XCTAssertTrue(failure.isLocal)
    }

    /// Only the address whose connection failed on this computer is the one a route left behind is matched with.
    func testTheAddressThatFailedLocally() {
        XCTAssertEqual(VPNLog.locallyFailedAddresses(Self.tcpLog), ["203.0.113.10"])
        XCTAssertEqual(VPNLog.locallyFailedAddresses(Self.udpLog), ["203.0.113.10"])
        let two = """
            2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.11:443 failed: Connection refused
            2026-11-30 09:41:05 UDPv4 link remote: [AF_INET]203.0.113.12:1194
            2026-11-30 09:41:05 write UDPv4 []: Can't assign requested address (fd=5,code=49)
            """
        XCTAssertEqual(VPNLog.locallyFailedAddresses(two), ["203.0.113.12"], "not the address that refused")
        XCTAssertEqual(VPNLog.locallyFailedAddresses("2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"), [])
    }

    /// openfortivpn's and openconnect's lines say the same, and openconnect keeps a local reason over what follows it.
    func testTheOtherToolsSayTheErrorIsLocal() {
        let forti = "2026-11-30 09:41:00 ERROR:  connect: Can't assign requested address\n"
        XCTAssertEqual(VPNLog.verdict(forti), VPNLog.Verdict(kind: .unreachable, reason: "Can't assign requested address"))
        let openConnect: [Substring] = [
            "Failed to connect to 203.0.113.10:443: Can't assign requested address",
            "Failed to connect to 203.0.113.10:443: Network is unreachable",
            "SSL connection failure: Connection reset by peer"
        ]
        XCTAssertEqual(VPNLog.openConnectUnreached(openConnect), VPNLog.Verdict(kind: .unreachable, reason: "Can't assign requested address"))
        XCTAssertEqual(
            VPNLog.openConnectUnreached(["Failed to connect to 203.0.113.10:443: Connection refused"]),
            VPNLog.Verdict(kind: .unreachable, reason: "Connection refused"))
    }

    func testTheMessageDoesNotBlameTheServer() {
        let local = PTError.serverUnreachable(server: "203.0.113.10:443", reason: "Can't assign requested address", log: "")
        let text = local.localizedDescription
        XCTAssertTrue(text.hasPrefix("\(Self.ThisMachine) could not reach out to the server 203.0.113.10:443"), text)
        XCTAssertFalse(text.contains("could not be reached"), text)
        XCTAssertTrue(text.contains("your sign-in was not sent"), text)
        let remote = PTError.serverUnreachable(server: "203.0.113.10:443", reason: "Connection refused", log: "")
        XCTAssertEqual(
            remote.localizedDescription, "The server 203.0.113.10:443 could not be reached: Connection refused. Your sign-in was not sent.")
    }

    func testAFailureIsLocal() {
        let at = Date(timeIntervalSince1970: 0)
        var f = ConnectionFailure(kind: .unreachable, at: at, reason: "Can't assign requested address")
        XCTAssertTrue(f.isLocal)
        XCTAssertEqual(f.details, "The connection failed on \(Self.thisMachine) before anything was sent; the server was not asked.")
        f.reason = "Network is unreachable"
        XCTAssertFalse(f.isLocal, "the network may be the server's")
        f.serverRouteLeftBehind = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "the routing table could not be read")
        XCTAssertFalse(f.isLocal, "a route left behind alone proves nothing")
        f.reason = "Connection refused"
        XCTAssertFalse(f.isLocal, "a server that refused was reached")
        f.reason = nil
        XCTAssertFalse(f.isLocal)
        f.reason = "Can't assign requested address"
        f.kind = .authRejected
        XCTAssertFalse(f.isLocal)
        // The name was not found and the try at its last known address failed on this machine.
        var known = ConnectionFailure.of(
            PTError.knownAddressFailed(
                server: "vpn.example.com:1194",
                tried: KnownAddressTry(address: "203.0.113.10", confirmedAt: at, outcome: .unreachable, reason: "Can't assign requested address"),
                log: ""),
            log: nil, handed: nil, at: at, credentialsSent: false)
        XCTAssertEqual(known.kind, .hostNotFound)
        XCTAssertTrue(known.isLocal)
        known.lastKnownAddress?.reason = "Connection refused"
        known.reason = "Connection refused"
        XCTAssertFalse(known.isLocal)
        XCTAssertFalse(ConnectionFailure(kind: .hostNotFound, at: at, reason: "Can't assign requested address").isLocal, "no address was tried")
    }

    func testTheSentenceNamesTheRoute() {
        #if os(Linux)
        let what =
            "A route to the server (203.0.113.10) that an earlier VPN session left behind is still in the routing table. It goes through "
            + "192.168.1.1, a router of a network this computer is no longer on, so nothing can reach the server from here. "
        XCTAssertEqual(
            ServerRouteLeftBehind(Self.issueRoute).sentence,
            what + "PassTunnel does not remove routes on this computer. Restarting the computer removes it, and so does this command: " + Self.command
        )
        var ambiguousRoute = Self.issueRoute
        ambiguousRoute.ambiguous = true
        XCTAssertEqual(
            ServerRouteLeftBehind(ambiguousRoute, notRemoved: "x").sentence,
            what + "PassTunnel does not remove routes on this computer. Restarting the computer removes it. "
                + "No command names exactly this route: check it by hand with ip route before removing it.")
        #else
        let removable = ServerRouteLeftBehind(Self.issueRoute)
        XCTAssertEqual(
            removable.sentence,
            "A route to the server (203.0.113.10) that an earlier VPN session left behind is still in the routing table. It goes through "
                + "192.168.1.1, a router of a network \(Self.thisMachine) is no longer on, so nothing can reach the server from here. PassTunnel "
                + "removes such a route before it connects only when one of its own sessions added it and it leads nowhere. Restarting "
                + "\(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command) "
                + "If a VPN to it is connected or connecting, disconnect it first: the command removes the route to that destination "
                + "whichever router it names.")
        let kept = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "the routing table could not be read")
        XCTAssertTrue(
            kept.sentence.contains(
                "PassTunnel did not remove it (the routing table could not be read). Restarting \(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command)"
            ),
            kept.sentence)
        XCTAssertTrue(kept.sentence.hasSuffix(ServerRouteLeftBehind.disconnectFirst), kept.sentence)
        var ambiguous = Self.issueRoute
        ambiguous.ambiguous = true
        XCTAssertTrue(
            ServerRouteLeftBehind(ambiguous, notRemoved: "x").sentence.hasSuffix(
                "PassTunnel did not remove it (x). Restarting \(Self.theMachine) removes it."))
        #endif
    }

    func testTheActivityEvents() throws {
        let at = Date(timeIntervalSince1970: 1_790_000_000)
        let removed = ActivityEvent(at: at, .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0"))
        let left = ActivityEvent(
            at: at,
            .serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: "the routing table could not be read"))
        let full = ActivityEvent(at: at, .routesNotRecorded)
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        for event in [removed, left, full] {
            XCTAssertEqual(try decoder.decode(ActivityEvent.self, from: encoder.encode(event)), event)
            XCTAssertTrue(ActivityEvent.names.contains(event.name))
        }
        XCTAssertEqual(
            String(decoding: try encoder.encode(removed), as: UTF8.self),
            #"{"at":"2026-09-21T14:13:20Z","event":"server_route_removed","gateway":"192.168.1.1","interface":"en0","server_address":"203.0.113.10"}"#
        )
        XCTAssertEqual(removed.tone, .neutral)
        XCTAssertEqual(left.tone, .error)
        XCTAssertEqual(
            removed.sentence(),
            "Removed a route to the server (203.0.113.10) that an earlier session left behind through 192.168.1.1, a router of another network")
        XCTAssertEqual(
            left.sentence(),
            "A route to the server (203.0.113.10) that an earlier session left behind through 192.168.1.1, a router of another network, "
                + "was not removed (the routing table could not be read)")
        XCTAssertEqual(full.tone, .error)
        XCTAssertEqual(
            String(decoding: try encoder.encode(full), as: UTF8.self), #"{"at":"2026-09-21T14:13:20Z","event":"routes_not_recorded"}"#,
            "the helper's token is never in the activity's JSON")
        // An activity line an earlier build wrote with the token still reads.
        XCTAssertEqual(
            try decoder.decode(ActivityEvent.self, from: Data(#"{"at":"2026-09-21T14:13:20Z","event":"routes_not_recorded","token":"a1"}"#.utf8)),
            full)
    }

    func testCopyDetailsSayTheMacCouldNotReachOut() {
        var failure = ConnectionFailure(kind: .unreachable, at: Date(timeIntervalSince1970: 0), reason: "Can't assign requested address")
        failure.serverRouteLeftBehind = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "")
        let text = FailureDetails(
            profileName: "Acme", server: "203.0.113.10:443 (TCP)", failure: failure, network: NetworkStatus(online: true, interface: .wifi),
            app: AppInfo(version: "9.9.9", build: "99", appPath: "/Applications/PassTunnel.app"), at: Date(timeIntervalSince1970: 0)
        ).text(timeZone: TimeZone(identifier: "UTC")!)
        XCTAssertTrue(text.contains("Result: \(Self.ThisMachine) could not reach out to the server (Can't assign requested address)"), text)
        XCTAssertFalse(text.contains("did not answer"), text)
        XCTAssertTrue(text.contains("A route to the server (203.0.113.10) that an earlier VPN session left behind"), text)
        #if os(Linux)
        XCTAssertTrue(
            text.contains(
                "PassTunnel does not remove routes on this computer. Restarting the computer removes it, and so does this command: \(Self.command)"),
            text)
        #else
        XCTAssertTrue(
            text.contains(
                "PassTunnel did not remove it. Restarting \(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command)"), text)
        #endif
    }
}
