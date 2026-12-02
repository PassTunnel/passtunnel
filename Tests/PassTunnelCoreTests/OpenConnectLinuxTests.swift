import Foundation
import PassTunnelKit
import PassTunnelVPNConfig
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelShared

/// The Linux side of openconnect's hook as far as it is shared (#187): `ip`'s argument lists to the byte, the
/// hook's run against a fake Linux (`FakeOpenConnectSystem` with `ip`) for a set-up, its revert, a failure, two
/// sessions sharing a route and a hook killed in the middle of a change, the routing table read from rtnetlink
/// (`KernelRoute.linux`), and the distribution tool's version and options (`ToolSpec.openconnect`). Runs on every
/// platform; nothing here touches the real network.
final class OpenConnectLinuxTests: XCTestCase {
    var root: String!
    var runDir: String { root + "/1000/acme" }
    var otherDir: String { root + "/1000/other" }
    var system: FakeOpenConnectSystem!
    let clock = Date(timeIntervalSince1970: 1_000_000)
    static let ip = "/usr/sbin/ip"

    static let policy = OpenConnectPolicy(uid: 1000, profileID: "acme", setRoutes: true, setDNS: true)
    static let otherPolicy = OpenConnectPolicy(uid: 1000, profileID: "other", setRoutes: true, setDNS: true)

    /// IPv4 only, no includes: a full tunnel, IPv6 blocked.
    static let full = OpenConnectNetwork(
        interface: "tun0", gateway: IPAddress("192.0.2.10")!,
        ipv4: .init(address: IPAddress("10.11.0.2")!, network: IPNetwork("10.11.0.0/24")), ipv6: nil, mtu: 1406,
        dnsServers: [IPAddress("10.11.0.53")!], defaultDomains: ["example.com"])

    /// Both families, split includes and an exclude, split DNS.
    static let split = OpenConnectNetwork(
        interface: "tun0", gateway: IPAddress("192.0.2.10")!,
        ipv4: .init(address: IPAddress("10.11.0.2")!, network: IPNetwork("10.11.0.0/24")),
        ipv6: .init(address: IPAddress("2001:db8:1::2")!, network: IPNetwork("2001:db8:1::/64")), mtu: 1400,
        dnsServers: [IPAddress("172.16.0.53")!], defaultDomains: ["example.com"], splitDNSDomains: ["corp.example.com"],
        ipv4Includes: [IPNetwork("10.0.0.0/8")!], ipv4Excludes: [IPNetwork("10.99.0.0/16")!], ipv6Includes: [IPNetwork("2001:db8::/32")!])

    /// A second session to the same server (another profile, another tunnel).
    static let second = OpenConnectNetwork(
        interface: "tun1", gateway: IPAddress("192.0.2.10")!, ipv4: .init(address: IPAddress("10.12.0.2")!, network: nil), ipv6: nil,
        mtu: 1406, ipv4Includes: [IPNetwork("192.0.2.0/24")!])

    /// A laptop on Wi-Fi as rtnetlink shows it: default routes of both families through wlan0, its subnet.
    static let table = [
        KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("198.51.100.1"), interface: "wlan0"),
        KernelRoute(network: IPNetwork("198.51.100.0/24")!, interface: "wlan0"),
        KernelRoute(network: IPNetwork("::/0")!, gateway: IPAddress("fe80::1"), interface: "wlan0"),
        KernelRoute(network: IPNetwork("fe80::/64")!, interface: "wlan0")
    ]

    override func setUpWithError() throws {
        var template = Array("/tmp/pt-linux-hook-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        root = String(cString: made)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(atPath: otherDir, withIntermediateDirectories: true)
        system = FakeOpenConnectSystem()
        system.tools = .linux(ip: Self.ip)
        system.interfaces = ["tun0": 30, "tun1": 31, "wlan0": 3]
        system.attached = [OpenConnectPlan.Attached(IPNetwork("198.51.100.0/24")!, interface: "wlan0")]
        system.table = Self.table
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: root)
    }

    @discardableResult
    func run(_ event: OpenConnectNetwork.Event, policy: OpenConnectPolicy = policy, dir: String? = nil) -> OpenConnectHook.Outcome {
        var hook = OpenConnectHook(
            runRoot: root, runDir: dir ?? runDir, system: system, deadline: clock.addingTimeInterval(OpenConnectHook.runLimit),
            identity: (4242, ProcessStart(seconds: 12_345, microseconds: 670_000)))
        let clock = clock
        hook.now = { clock }
        return hook.run(event: { event }, policy: { policy })
    }

    func restore(dir: String? = nil) -> OpenConnectHook.Restore {
        let clock = clock
        return OpenConnectHook.restoreAfterExit(runRoot: root, runDir: dir ?? runDir, system: system, killHook: {}, now: { clock })
    }

    func recordText(_ dir: String? = nil) throws -> String {
        try String(contentsOfFile: OpenConnectJournal.path(runDir: dir ?? runDir), encoding: .utf8)
    }

    func ip(_ arguments: String) -> String { Self.ip + " " + arguments }

    // MARK: - ip, to the byte

    func testIPArgumentLists() {
        func route(_ network: String, _ via: OpenConnectPlan.Via) -> OpenConnectPlan.Route { .init(IPNetwork(network)!, via: via) }
        let v4 = OpenConnectPlan.Gateway(address: IPAddress("198.51.100.1"), interface: "wlan0")!
        let v6 = OpenConnectPlan.Gateway(address: IPAddress("fe80::1"), interface: "wlan0")!
        let link = OpenConnectPlan.Gateway(address: nil, interface: "ppp0")!
        let tools = OpenConnectCommand.Tools.linux(ip: Self.ip)
        let cases: [(OpenConnectCommand.Effect, String)] = [
            (.link(interface: "tun0", mtu: 1406), "link set dev tun0 up mtu 1406"),
            (.linkDown(interface: "tun0"), "link set dev tun0 down"),
            (.addAddress(interface: "tun0", IPAddress("10.11.0.2")!), "-4 addr add 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
            (.deleteAddress(interface: "tun0", IPAddress("10.11.0.2")!), "-4 addr del 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
            (.addAddress(interface: "tun0", IPAddress("2001:db8:1::2")!), "-6 addr add 2001:db8:1::2/128 dev tun0"),
            (.deleteAddress(interface: "tun0", IPAddress("2001:db8:1::2")!), "-6 addr del 2001:db8:1::2/128 dev tun0"),
            (.addRoute(route("0.0.0.0/1", .interface("tun0"))), "-4 route add 0.0.0.0/1 dev tun0"),
            (.addRoute(route("128.0.0.0/1", .interface("tun0"))), "-4 route add 128.0.0.0/1 dev tun0"),
            (.addRoute(route("10.11.0.53/32", .interface("tun0"))), "-4 route add 10.11.0.53/32 dev tun0"),
            (.addRoute(route("192.0.2.10/32", .gateway(v4))), "-4 route add 192.0.2.10/32 via 198.51.100.1 dev wlan0"),
            (.addRoute(route("10.99.0.0/16", .gateway(v4))), "-4 route add 10.99.0.0/16 via 198.51.100.1 dev wlan0"),
            (.addRoute(route("192.0.2.10/32", .gateway(link))), "-4 route add 192.0.2.10/32 dev ppp0"),
            (.addRoute(route("2001:db8:5::/48", .gateway(v6))), "-6 route add 2001:db8:5::/48 via fe80::1 dev wlan0"),
            (.addRoute(route("::/1", .interface("tun0"))), "-6 route add ::/1 dev tun0"),
            (.addRoute(route("8000::/1", .interface("tun0"))), "-6 route add 8000::/1 dev tun0"),
            (.addRoute(route("::/1", .reject)), "-6 route add unreachable ::/1"),
            (.addRoute(route("8000::/1", .reject)), "-6 route add unreachable 8000::/1"),
            (.addRoute(route("0.0.0.0/1", .reject)), "-4 route add unreachable 0.0.0.0/1"),
            // A revert names the route's next hop (and type): the kernel deletes that route and no other.
            (.deleteRoute(route("0.0.0.0/1", .interface("tun0"))), "-4 route del 0.0.0.0/1 dev tun0"),
            (.deleteRoute(route("192.0.2.10/32", .gateway(v4))), "-4 route del 192.0.2.10/32 via 198.51.100.1 dev wlan0"),
            (.deleteRoute(route("::/1", .reject)), "-6 route del unreachable ::/1"),
            (.deleteRoute(route("2001:db8:5::/48", .gateway(v6))), "-6 route del 2001:db8:5::/48 via fe80::1 dev wlan0")
        ]
        for (effect, arguments) in cases {
            let command = OpenConnectCommand(effect, tools: tools)
            XCTAssertEqual(command.line, ip(arguments))
            XCTAssertEqual(command.executable, Self.ip)
            XCTAssertEqual(command.effect, effect)
            // An argument list: no word holds a blank or anything a shell would read.
            XCTAssertTrue(command.arguments.allSatisfy { !$0.isEmpty && $0.utf8.allSatisfy { $0 > 0x20 && $0 < 0x7F && $0 != 0x24 && $0 != 0x60 } })
        }
        // The Mac's tools are unchanged by the platform switch.
        XCTAssertEqual(
            OpenConnectCommand(.link(interface: "utun5", mtu: 1406), tools: .macOS), OpenConnectCommand.link("utun5", mtu: 1406))
    }

    // MARK: - The hook on Linux

    func testConnectFullTunnelThenDisconnect() throws {
        XCTAssertEqual(
            run(.connect(Self.full)),
            OpenConnectHook.Outcome(
                lines: ["passtunnel vpn-hook: tun0 up: 10.11.0.2, 2 routes, full tunnel, IPv6 blocked, DNS 10.11.0.53, search example.com\n"]))
        XCTAssertEqual(
            system.log,
            [
                ip("link set dev tun0 up mtu 1406"),
                ip("-4 addr add 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
                ip("-4 route add 192.0.2.10/32 via 198.51.100.1 dev wlan0"),
                ip("-6 route add unreachable ::/1"),
                ip("-6 route add unreachable 8000::/1"),
                ip("-4 route add 0.0.0.0/1 dev tun0"),
                ip("-4 route add 128.0.0.0/1 dev tun0"),
                "dns set passtunnel-1000-acme"
            ])
        XCTAssertTrue(
            try recordText().hasSuffix("= dns passtunnel-1000-acme tun0 primary servers=10.11.0.53 search=example.com match=-\nstatus up\n"))
        XCTAssertEqual(HelperCore.tunnelStatus(runDir: runDir), TunnelStatus(state: .up, interface: "tun0"))

        system.log = []
        XCTAssertEqual(run(.disconnect), OpenConnectHook.Outcome())
        XCTAssertEqual(
            system.log,
            [
                "dns remove passtunnel-1000-acme",
                ip("-4 route del 128.0.0.0/1 dev tun0"),
                ip("-4 route del 0.0.0.0/1 dev tun0"),
                ip("-6 route del unreachable 8000::/1"),
                ip("-6 route del unreachable ::/1"),
                ip("-4 route del 192.0.2.10/32 via 198.51.100.1 dev wlan0"),
                ip("-4 addr del 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
                ip("link set dev tun0 down")
            ])
        XCTAssertEqual(system.table, Self.table)
        XCTAssertEqual(system.dns, [:])
    }

    func testConnectSplitTunnel() throws {
        XCTAssertFalse(run(.connect(Self.split)).stopTool)
        XCTAssertEqual(
            system.log,
            [
                ip("link set dev tun0 up mtu 1400"),
                ip("-4 addr add 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
                ip("-6 addr add 2001:db8:1::2/128 dev tun0"),
                ip("-4 route add 10.99.0.0/16 via 198.51.100.1 dev wlan0"),
                ip("-4 route add 10.0.0.0/8 dev tun0"),
                ip("-4 route add 172.16.0.53/32 dev tun0"),
                ip("-6 route add 2001:db8::/32 dev tun0"),
                "dns set passtunnel-1000-acme"
            ])
        XCTAssertTrue(
            try recordText().contains(
                "= dns passtunnel-1000-acme tun0 split servers=172.16.0.53 search=example.com match=corp.example.com,example.com\n"))
    }

    func testAFailedChangeRevertsEverythingAndStops() throws {
        system.failing = {
            $0.line == self.ip("-4 route add 128.0.0.0/1 dev tun0") ? .init(status: 2, output: "RTNETLINK answers: Network is unreachable") : nil
        }
        let outcome = run(.connect(Self.full))
        let reason = ip("-4 route add 128.0.0.0/1 dev tun0") + " failed (exit status 2: RTNETLINK answers: Network is unreachable)"
        XCTAssertEqual(outcome, OpenConnectHook.Outcome(lines: [VPNHook.failureLine(reason)], stopTool: true))
        XCTAssertEqual(
            Array(system.log.suffix(6)),
            [
                ip("-4 route del 0.0.0.0/1 dev tun0"),
                ip("-6 route del unreachable 8000::/1"),
                ip("-6 route del unreachable ::/1"),
                ip("-4 route del 192.0.2.10/32 via 198.51.100.1 dev wlan0"),
                ip("-4 addr del 10.11.0.2/32 peer 10.11.0.2 dev tun0"),
                ip("link set dev tun0 down")
            ])
        XCTAssertEqual(system.table, Self.table)
        XCTAssertTrue(try recordText().hasSuffix("status failed " + reason + "\n"))
        XCTAssertEqual(HelperCore.tunnelStatus(runDir: runDir).state, .failed)
    }

    /// `DNSApplier`'s reason reaches the failure line (Linux's `dnsFailure`), and the routes are reverted.
    func testADNSFailureSaysWhy() throws {
        system.dnsWritable = false
        system.dnsFailure = "setting DNS failed: /etc/resolv.conf is not a regular file owned by root"
        let outcome = run(.connect(Self.full))
        XCTAssertEqual(outcome.lines.last, VPNHook.failureLine("setting DNS failed: /etc/resolv.conf is not a regular file owned by root"))
        XCTAssertTrue(outcome.stopTool)
        XCTAssertEqual(system.table, Self.table)
    }

    /// Two sessions to one server: the second finds the server's route the first made and shares it (`&`); the
    /// first to end spares it, the last removes it.
    func testASharedRouteOutlivesTheFirstSession() throws {
        XCTAssertFalse(run(.connect(Self.full)).stopTool)
        system.log = []
        XCTAssertFalse(run(.connect(Self.second), policy: Self.otherPolicy, dir: otherDir).stopTool)
        XCTAssertFalse(system.log.contains { $0.contains("192.0.2.10/32") })
        XCTAssertTrue(try recordText(otherDir).contains("& route 192.0.2.10/32 gateway 198.51.100.1 wlan0\n"))

        system.log = []
        XCTAssertEqual(run(.disconnect), OpenConnectHook.Outcome())
        XCTAssertFalse(system.log.contains { $0.contains("192.0.2.10/32") }, "\(system.log)")
        XCTAssertTrue(try recordText().contains("? route 192.0.2.10/32 gateway 198.51.100.1 wlan0\n"))
        system.log = []
        XCTAssertEqual(run(.disconnect, policy: Self.otherPolicy, dir: otherDir), OpenConnectHook.Outcome())
        XCTAssertEqual(system.log.filter { $0.contains("192.0.2.10/32") }, [ip("-4 route del 192.0.2.10/32 via 198.51.100.1 dev wlan0")])
        XCTAssertEqual(system.table, Self.table)
    }

    /// The hook was killed while it added the block (begun, no outcome) and openconnect with it: the daemon's
    /// revert removes what may have been made, but not what went with the tunnel interface.
    func testAHookKilledInTheMiddleOfAChange() throws {
        // The record stops at the begun change, which the system has made.
        let reject = OpenConnectPlan.Change.route(.init(IPNetwork("::/1")!, via: .reject))
        let server = OpenConnectPlan.Change.route(
            .init(IPNetwork("192.0.2.10/32")!, via: .gateway(OpenConnectPlan.Gateway(address: IPAddress("198.51.100.1"), interface: "wlan0")!)))
        var record = try XCTUnwrap(OpenConnectRecord(interface: "tun0"))
        try record.append(.begin(.link(interface: "tun0", mtu: 1406)))
        try record.append(.owned(.link(interface: "tun0", mtu: 1406)))
        try record.append(.begin(server))
        try record.append(.owned(server))
        try record.append(.begin(reject))
        try record.text().write(toFile: OpenConnectJournal.path(runDir: runDir), atomically: false, encoding: .utf8)
        system.table.append(KernelRoute(network: IPNetwork("192.0.2.10/32")!, gateway: IPAddress("198.51.100.1"), interface: "wlan0"))
        system.table.append(KernelRoute(OpenConnectPlan.Route(IPNetwork("::/1")!, via: .reject)))
        // openconnect was killed: tun0 went with it (another tun0 may be someone else's now).
        system.interfaces["tun0"] = 40
        XCTAssertEqual(restore(), .done)
        XCTAssertEqual(system.log, [ip("-6 route del unreachable ::/1"), ip("-4 route del 192.0.2.10/32 via 198.51.100.1 dev wlan0")])
        XCTAssertEqual(system.table, Self.table)
        XCTAssertTrue(OpenConnectMarks.isStopping(runDir: runDir))
    }

    // MARK: - The routing table from rtnetlink

    func le16(_ v: UInt16) -> [UInt8] { [UInt8(v & 0xFF), UInt8(v >> 8)] }
    func le32(_ v: UInt32) -> [UInt8] { (0..<4).map { UInt8(truncatingIfNeeded: v >> (8 * $0)) } }
    func attribute(_ type: UInt16, _ value: [UInt8]) -> [UInt8] {
        let length = 4 + value.count
        return le16(UInt16(length)) + le16(type) + value + [UInt8](repeating: 0, count: Netlink.align(length) - length)
    }

    /// An RTM_NEWROUTE payload: `struct rtmsg`, then RTA_DST, RTA_SRC, RTA_OIF, RTA_GATEWAY, RTA_PRIORITY,
    /// RTA_MULTIPATH.
    func route(
        _ destination: [UInt8], _ length: UInt8, family: UInt8 = 2, table: UInt8 = 254, type: UInt8 = 1, oif: UInt32? = nil,
        gateway: [UInt8]? = nil, priority: UInt32? = nil, hops: [(UInt32, [UInt8])] = [], source: ([UInt8], UInt8)? = nil
    ) -> Netlink.Route? {
        var body: [UInt8] = [family, length, source?.1 ?? 0, 0, table, 3, 0, type] + le32(0)
        if !destination.isEmpty { body += attribute(1, destination) }
        if let source { body += attribute(2, source.0) }
        if let oif { body += attribute(4, le32(oif)) }
        if let gateway { body += attribute(5, gateway) }
        if let priority { body += attribute(6, le32(priority)) }
        if !hops.isEmpty {
            var multipath: [UInt8] = []
            for (index, address) in hops {
                let inner = attribute(5, address)
                multipath += le16(UInt16(8 + inner.count)) + [0, 0] + le32(index) + inner
            }
            body += attribute(9, multipath)
        }
        return Netlink.Route(ArraySlice(body))
    }

    func with(_ route: KernelRoute, metric: UInt32, multipath: Bool = false) -> KernelRoute {
        var route = route
        route.metric = metric
        route.multipath = multipath
        return route
    }

    /// A payload with a broken attribute or next hop is marked malformed (the reading then fails, #325); a route through
    /// a nexthop object without its interface and gateway is opaque.
    func testMalformedAndOpaqueRoutes() throws {
        let good = try XCTUnwrap(route([203, 0, 113, 0], 24, hops: [(2, [192, 168, 1, 1]), (3, [198, 51, 100, 1])]))
        XCTAssertFalse(good.malformed)
        // The second hop cut short inside RTA_MULTIPATH.
        let header: [UInt8] = [2, 24, 0, 0, 254, 3, 0, 1, 0, 0, 0, 0]
        var body = header
        body += attribute(1, [203, 0, 113, 0])
        let hop1 = attribute(5, [192, 168, 1, 1])
        var multipath = le16(UInt16(8 + hop1.count))
        multipath += [0, 0]
        multipath += le32(2)
        multipath += hop1
        multipath += le16(40)
        multipath += [0, 0]
        multipath += le32(3)
        body += attribute(9, multipath)
        XCTAssertEqual(Netlink.Route(ArraySlice(body))?.malformed, true)
        // An attribute whose length runs past the payload.
        var broken = header
        broken += le16(40)
        broken += le16(1)
        broken += [203, 0, 113, 0]
        XCTAssertEqual(Netlink.Route(ArraySlice(broken))?.malformed, true)
        // RTA_NH_ID (30) alone: a nexthop object.
        var object = header
        object += attribute(1, [10, 9, 0, 0])
        object += attribute(30, le32(7))
        let parsed = try XCTUnwrap(Netlink.Route(ArraySlice(object)))
        XCTAssertEqual(parsed.nexthopID, 7)
        XCTAssertFalse(parsed.malformed)
        XCTAssertEqual(KernelRoute.linuxDetailed([parsed]) { _ in nil }.first?.opaque, true)
        XCTAssertEqual(KernelRoute.linux([parsed]) { _ in nil }.first?.opaque, false, "openconnect's view is as it was")
    }

    /// #325's view of the same dump (`KernelRoute.linuxDetailed`): each entry with its metric, and marked when its route
    /// came with RTA_MULTIPATH, even with one hop, or with a nexthop object, even with hops; a TOS route counts as
    /// source-specific. openconnect's view (`linux`) is unchanged by any of it.
    func testTheDetailedViewForSessionRoutes() throws {
        let names: [Int32: String] = [2: "eth0", 3: "wlan0"]
        let two = try XCTUnwrap(route([203, 0, 113, 0], 24, hops: [(2, [192, 168, 1, 1]), (3, [198, 51, 100, 1])]))
        let one = try XCTUnwrap(route([198, 18, 0, 0], 15, hops: [(2, [192, 168, 1, 1])]))
        XCTAssertTrue(one.hasMultipath)
        let plain = try XCTUnwrap(route([], 0, oif: 2, gateway: [192, 168, 1, 1], priority: 100))
        XCTAssertFalse(plain.hasMultipath)
        // TOS 0x10 on 10.9.0.0/16.
        var tos = try XCTUnwrap(route([10, 9, 0, 0], 16, oif: 2, gateway: [192, 168, 1, 1]))
        tos.tos = 0x10
        // A nexthop object the kernel also expanded into the route (RTA_NH_ID with RTA_OIF and RTA_GATEWAY).
        var object = try XCTUnwrap(route([10, 8, 0, 0], 16, oif: 2, gateway: [192, 168, 1, 1]))
        object.nexthopID = 7
        let detailed = KernelRoute.linuxDetailed([two, one, plain, tos, object]) { names[$0] }
        XCTAssertEqual(detailed.map(\.multipath), [true, true, true, false, false, false])
        XCTAssertEqual(detailed.map(\.metric), [0, 0, 0, 0, 0, 100])
        XCTAssertEqual(detailed.map(\.sourceSpecific), [false, false, false, true, false, false])
        XCTAssertEqual(detailed.map(\.opaque), [false, false, false, false, true, false])
        let legacy = KernelRoute.linux([two, one, plain, tos, object]) { names[$0] }
        XCTAssertEqual(legacy.map(\.sourceSpecific), [false, false, false, false, false, false], "a TOS route stays as it was for openconnect")
        XCTAssertFalse(legacy.contains { $0.multipath || $0.opaque || $0.metric != nil })
    }

    /// A fixed-size attribute of another size marks the route malformed (#325's reading then fails) and is read as it
    /// always was otherwise; a rule's broken attribute marks the rule.
    func testWrongSizedAttributes() throws {
        let header: [UInt8] = [2, 16, 0, 0, 254, 3, 0, 1, 0, 0, 0, 0]
        let short = try XCTUnwrap(Netlink.Route(ArraySlice(header + attribute(1, [10, 1, 0, 0]) + attribute(6, [100, 0]))))
        XCTAssertTrue(short.malformed)
        XCTAssertEqual(short.priority, 0)
        let long = try XCTUnwrap(Netlink.Route(ArraySlice(header + attribute(1, [10, 1, 0, 0]) + attribute(4, le32(2) + [0, 0, 0, 0]))))
        XCTAssertTrue(long.malformed)
        XCTAssertEqual(long.interfaces, [2], "RTA_OIF is read as before")
        let ruleHeader: [UInt8] = [2, 0, 0, 0, 254, 0, 0, 1, 0, 0, 0, 0]
        XCTAssertEqual(Netlink.Rule(ArraySlice(ruleHeader + attribute(6, le32(32766))))?.malformed, false)
        XCTAssertEqual(Netlink.Rule(ArraySlice(ruleHeader + attribute(6, [1, 2])))?.malformed, true)
        XCTAssertEqual(Netlink.Rule(ArraySlice(ruleHeader + le16(40) + le16(6) + le32(1)))?.malformed, true)
        let rule = try XCTUnwrap(Netlink.Rule(ArraySlice(ruleHeader + attribute(6, [1, 2]))))
        XCTAssertFalse(LinuxNetwork.rulesArePlain([rule]))
    }

    /// The Linux command gate (#325's report): a forwarding attribute this reader does not model (`RTA_VIA` here, in a
    /// route and in a next hop) makes the route opaque, in any table; addresses of the wrong size in any table make the
    /// reading none; a dump ends only with a successful `NLMSG_DONE` (an acknowledgement, `NLMSG_ERROR` 0, is none).
    func testTheGateCoversWhatItDoesNotModel() throws {
        let header: [UInt8] = [2, 24, 0, 0, 100, 3, 0, 1, 0, 0, 0, 0]  // table 100
        // RTA_VIA (18): family AF_INET6, then an address.
        let via = attribute(18, le16(10) + [UInt8](repeating: 0, count: 15) + [1])
        let viaRoute = try XCTUnwrap(Netlink.Route(ArraySlice(header + attribute(1, [10, 9, 8, 0]) + attribute(4, le32(2)) + via)))
        XCTAssertTrue(viaRoute.unmodeled)
        XCTAssertTrue(LinuxNetwork.isIrregular(viaRoute))
        var main = viaRoute
        main.table = Netlink.mainTable
        XCTAssertEqual(KernelRoute.linuxDetailed([main]) { _ in "eth0" }.first?.opaque, true)
        XCTAssertEqual(KernelRoute.linux([main]) { _ in "eth0" }.first?.opaque, false, "openconnect's view is as it was")
        let inner = attribute(18, le16(10) + [UInt8](repeating: 0, count: 16))
        let hop = le16(UInt16(8 + inner.count)) + [0, 0] + le32(2) + inner
        XCTAssertEqual(Netlink.Route(ArraySlice(header + attribute(1, [10, 9, 8, 0]) + attribute(9, hop)))?.unmodeled, true)
        let plain = try XCTUnwrap(route([10, 9, 8, 0], 24, table: 100, oif: 2, gateway: [192, 168, 1, 1]))
        XCTAssertFalse(plain.unmodeled)
        XCTAssertFalse(LinuxNetwork.isIrregular(plain))
        // A wrong-sized gateway in another table than the main one.
        let bad = try XCTUnwrap(route([10, 9, 8, 0], 24, table: 100, oif: 2, gateway: [192, 168, 1]))
        XCTAssertTrue(KernelRoute.hasBadAddresses(bad))
        XCTAssertFalse(KernelRoute.isMalformed(bad), "the main table's check alone would miss it")
        XCTAssertFalse(KernelRoute.hasBadAddresses(plain))
        // NLMSG_ERROR with status 0 (an acknowledgement) carries no NLMSG_DONE status; NLMSG_DONE 0 does.
        let ack = le32(20) + le16(2) + le16(0) + le32(1) + le32(0) + le32(0)
        XCTAssertNil(Netlink.doneStatus(ack))
        let done = le32(20) + le16(3) + le16(2) + le32(1) + le32(0) + le32(0)
        XCTAssertEqual(Netlink.doneStatus(done), 0)
        XCTAssertEqual(Netlink.completeDoneStatus(done), 0)
        let short = le32(16) + le16(3) + le16(2) + le32(1) + le32(0)
        XCTAssertEqual(Netlink.doneStatus(short), 0, "dev's reader takes it")
        XCTAssertNil(Netlink.completeDoneStatus(short), "#325's does not")
        // Only the attributes of a plain unicast route keep a dump plain; any other (here RTA_MARK) does not.
        let mainHeader: [UInt8] = [2, 24, 0, 0, 254, 3, 0, 1, 0, 0, 0, 0]
        let plainBody =
            mainHeader + attribute(15, le32(254)) + attribute(1, [10, 9, 8, 0]) + attribute(7, [192, 168, 1, 5])
            + attribute(5, [192, 168, 1, 1]) + attribute(4, le32(2)) + attribute(6, le32(100))
        XCTAssertEqual(Netlink.Route(ArraySlice(plainBody))?.unmodeled, false)
        XCTAssertEqual(Netlink.Route(ArraySlice(plainBody + attribute(16, le32(7))))?.unmodeled, true, "RTA_MARK")
        let v6Header: [UInt8] = [10, 64, 0, 0, 254, 3, 0, 1, 0, 0, 0, 0]
        let v6 =
            v6Header + attribute(1, [0x20, 0x01, 0x0d, 0xb8] + [UInt8](repeating: 0, count: 12)) + attribute(4, le32(2))
            + attribute(12, [UInt8](repeating: 0, count: 16)) + attribute(20, [0])
        XCTAssertEqual(Netlink.Route(ArraySlice(v6))?.unmodeled, false, "the kernel's IPv6 metadata")
    }

    func testRoutesFromRtnetlink() throws {
        let names: [Int32: String] = [1: "lo", 2: "eth0", 3: "wlan0", 30: "tun0"]
        let fe80: [UInt8] = [0xFE, 0x80] + [UInt8](repeating: 0, count: 13) + [1]
        let parsed = [
            route([], 0, oif: 3, gateway: [198, 51, 100, 1], priority: 600),
            route([], 0, oif: 2, gateway: [192, 168, 1, 1], priority: 100),
            route([10, 0, 0, 0], 8, oif: 30),
            route([0, 0, 0, 0], 1, type: 7),  // unreachable 0.0.0.0/1
            route([], 0, family: 10, oif: 3, gateway: fe80, priority: 1024),
            route([0x80] + [UInt8](repeating: 0, count: 15), 1, family: 10, type: 7, oif: 1),
            route([203, 0, 113, 0], 24, hops: [(2, [192, 168, 1, 1]), (3, [198, 51, 100, 1])]),
            route([127, 0, 0, 0], 8, table: 255, type: 2, oif: 1),  // the local table
            route([10, 1, 2, 3], 8, oif: 2)  // host bits set: not a route this reader keeps
        ].compactMap { $0 }
        XCTAssertEqual(parsed.count, 9)
        XCTAssertEqual(parsed[0].nextHops, [.init(interface: 3, gateway: [198, 51, 100, 1])])
        XCTAssertEqual(parsed[0].priority, 600)
        XCTAssertEqual(parsed[6].interfaces, [2, 3])
        let routes = KernelRoute.linux(parsed) { names[$0] }
        XCTAssertEqual(
            routes,
            [
                // Metric 0 first, in the kernel's order; then 100, 600, 1024.
                KernelRoute(network: IPNetwork("10.0.0.0/8")!, interface: "tun0"),
                KernelRoute(network: IPNetwork("0.0.0.0/1")!, interface: "", reject: true),
                KernelRoute(network: IPNetwork("8000::/1")!, interface: "lo", reject: true),
                KernelRoute(network: IPNetwork("203.0.113.0/24")!, gateway: IPAddress("192.168.1.1"), interface: "eth0"),
                KernelRoute(network: IPNetwork("203.0.113.0/24")!, gateway: IPAddress("198.51.100.1"), interface: "wlan0"),
                KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("192.168.1.1"), interface: "eth0"),
                KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("198.51.100.1"), interface: "wlan0"),
                KernelRoute(network: IPNetwork("::/0")!, gateway: IPAddress("fe80::1"), interface: "wlan0")
            ])
        // The default gateway is the preferred one (the lower metric), as the kernel uses it.
        let underlay = OpenConnectPlan.Underlay(routes: routes, attached: [], tunnel: "tun0")
        XCTAssertEqual(underlay.ipv4?.description, "192.168.1.1 eth0")
        XCTAssertEqual(underlay.ipv6?.description, "fe80::1 wlan0")
        // The hook's own routes, as `ip` adds them, are what it planned.
        XCTAssertTrue(routes[0].is(.init(IPNetwork("10.0.0.0/8")!, via: .interface("tun0"))))
        XCTAssertTrue(routes[1].is(.init(IPNetwork("0.0.0.0/1")!, via: .reject)))
        XCTAssertFalse(routes[1].is(.init(IPNetwork("0.0.0.0/1")!, via: .interface("tun0"))))
    }

    /// A source-specific route (`from <prefix>`, IPv6 source routing on a multihomed host) only applies to some
    /// traffic: never the default gateway, never in the way of a route the hook adds, never one it made or
    /// holds, so a source-specific reject route does not count as the IPv6 block.
    func testSourceSpecificRoutesAreNotForAllTraffic() throws {
        let names: [Int32: String] = [1: "lo", 3: "wlan0", 4: "eth1"]
        let fe80a: [UInt8] = [0xFE, 0x80] + [UInt8](repeating: 0, count: 13) + [0xA]
        let fe80: [UInt8] = [0xFE, 0x80] + [UInt8](repeating: 0, count: 13) + [1]
        let prefixA: [UInt8] = [0x20, 0x01, 0x0D, 0xB8, 0x00, 0x0A] + [UInt8](repeating: 0, count: 10)
        let parsed = [
            // default from 2001:db8:a::/48 via fe80::a dev eth1 (metric 0), then the ordinary default (1024).
            route([], 0, family: 10, oif: 4, gateway: fe80a, source: (prefixA, 48)),
            route([], 0, family: 10, oif: 3, gateway: fe80, priority: 1024),
            // unreachable ::/1 from 2001:db8:a::/48: not a block of all IPv6.
            route([], 1, family: 10, type: 7, oif: 1, source: (prefixA, 48)),
            route([], 0, oif: 3, gateway: [198, 51, 100, 1])
        ].compactMap { $0 }
        XCTAssertEqual(parsed.count, 4)
        XCTAssertEqual(parsed[0].sourceLength, 48)
        XCTAssertEqual(parsed[0].source, prefixA)
        XCTAssertEqual(parsed[3].sourceLength, 0)
        let routes = KernelRoute.linux(parsed) { names[$0] }
        XCTAssertEqual(routes.filter(\.sourceSpecific).count, 2)
        XCTAssertFalse(routes.filter(\.sourceSpecific).contains(where: \.holdsDestination))

        let underlay = OpenConnectPlan.Underlay(routes: routes, attached: [], tunnel: "tun0")
        XCTAssertEqual(underlay.ipv6?.description, "fe80::1 wlan0", "not the source-specific default")
        let block = OpenConnectPlan.Route(IPNetwork("::/1")!, via: .reject)
        XCTAssertFalse(routes.contains { $0.is(block) })
        XCTAssertEqual(OpenConnectHook.finding(block, in: routes, claimed: [], attached: []), .absent)

        // The hook sets up the real block next to it, and a reconnect that finds only the source-specific one
        // fails.
        system.table = routes
        XCTAssertFalse(run(.connect(Self.full)).stopTool)
        XCTAssertTrue(system.log.contains(ip("-6 route add unreachable ::/1")), "\(system.log)")
        XCTAssertTrue(system.log.contains(ip("-4 route add 192.0.2.10/32 via 198.51.100.1 dev wlan0")), "\(system.log)")
        system.table.removeAll { $0.reject && !$0.sourceSpecific && $0.network == IPNetwork("::/1")! }
        let outcome = run(.reconnect(Self.full))
        XCTAssertTrue(outcome.stopTool)
        XCTAssertEqual(
            outcome.lines.last,
            VPNHook.failureLine("the network changed while the connection was re-established: the route for ::/1 is no longer as it was set up"))
    }

    // MARK: - The distribution's openconnect

    func testOpenConnectVersionsAndOptions() {
        XCTAssertEqual(ToolSpec.openConnectVersion("OpenConnect version v9.12\nUsing GnuTLS 3.8.3. Features present: PKCS#11\n"), ToolVersion(9, 12))
        XCTAssertEqual(ToolSpec.openConnectVersion("OpenConnect version v9.01-3\n"), ToolVersion(9, 1))
        XCTAssertEqual(ToolSpec.openConnectVersion("OpenConnect version v8.20-1\n"), ToolVersion(8, 20))
        XCTAssertEqual(ToolSpec.openConnectVersion("OpenConnect version v9.21-12-gabcdef0\n"), ToolVersion(9, 21))
        XCTAssertNil(ToolSpec.openConnectVersion("openconnect: unrecognized option\n"))
        XCTAssertNil(ToolSpec.openConnectVersion("OpenVPN 2.6.9\n"))
        XCTAssertEqual(ToolSpec.openconnect.candidates, ["/usr/sbin/openconnect", "/usr/bin/openconnect"])
        XCTAssertEqual(ToolSpec.openconnect.minimum, ToolVersion(9, 1))
        XCTAssertTrue(ToolVersion(9, 1) >= ToolSpec.openconnect.minimum, "Debian 12, EPEL 9")
        XCTAssertTrue(ToolVersion(9, 12) >= ToolSpec.openconnect.minimum, "Ubuntu 24.04, Debian 13, Fedora")
        XCTAssertTrue(ToolVersion(8, 20) < ToolSpec.openconnect.minimum, "Ubuntu 22.04")
        // openconnect's own way of writing its versions.
        XCTAssertEqual(ToolSpec.openconnect.minimum.description, "9.01")
        XCTAssertEqual(ToolVersion(9, 12, twoDigitMinor: true).description, "9.12")
        XCTAssertEqual(ToolVersion(2, 6, 9).description, "2.6.9")
        XCTAssertEqual(
            ToolFailure.tooOld(
                name: "openconnect", version: ToolSpec.openConnectVersion("OpenConnect version v8.20-1\n")!,
                minimum: ToolSpec.openconnect.minimum, package: "openconnect"
            ).description,
            "openconnect 8.20 is too old: PassTunnel needs 9.01 or later. Update the openconnect package.")
        XCTAssertEqual(
            ToolFailure.notInstalled(
                name: "openconnect", candidates: ToolSpec.openconnect.candidates, package: "openconnect", minimum: ToolSpec.openconnect.minimum
            )
            .description,
            "openconnect is not installed (none of /usr/sbin/openconnect, /usr/bin/openconnect exists). "
                + "Install the distribution's openconnect package, version 9.01 or later.")
        XCTAssertEqual(
            ToolFailure.tooOld(name: "OpenVPN", version: ToolVersion(2, 5, 11), minimum: ToolVersion(2, 6, 0), package: "openvpn").description,
            "OpenVPN 2.5.11 is too old: PassTunnel needs 2.6.0 or later. Update the openvpn package.")

        // `--no-external-auth` only as an option of its own (9.10 and later).
        let help912 = """
            Usage:  openconnect [options] <server>
                  --no-external-auth          Do not offer or use auth methods requiring external browser
                  --no-http-keepalive         Disable HTTP connection re-use
            """
        XCTAssertTrue(ToolSpec.openConnectHasNoExternalAuth(help: help912))
        XCTAssertFalse(ToolSpec.openConnectHasNoExternalAuth(help: "      --no-http-keepalive         Disable HTTP connection re-use\n"))
        XCTAssertFalse(ToolSpec.openConnectHasNoExternalAuth(help: "      --no-external-authentication\n"))
        XCTAssertFalse(ToolSpec.openConnectHasNoExternalAuth(help: ""))
    }

    /// `DistributionTools.resolve` on files of the test's own user (owner and base are the test's): the version
    /// read from what the tool prints, 8.20 refused naming the minimum, a tool writable by others refused.
    func testResolvingTheDistributionTool() throws {
        let base = try XCTUnwrap(HelperCore.realPath(root))
        let bin = base + "/sbin"
        try FileManager.default.createDirectory(atPath: bin, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o755])
        chmod(base, 0o755)
        let tool = bin + "/openconnect"
        try "#!/bin/sh\nexit 0\n".write(toFile: tool, atomically: true, encoding: .utf8)
        chmod(tool, 0o755)
        let spec = ToolSpec(
            name: "openconnect", candidates: [bin + "/none", tool], minimum: ToolSpec.openconnect.minimum, package: "openconnect",
            versionArguments: ["--version"], parseVersion: ToolSpec.openConnectVersion)
        var output = "OpenConnect version v9.12\n"
        let resolve = {
            try DistributionTools.resolve(spec, owner: geteuid(), base: base) { path, arguments in
                XCTAssertEqual(path, tool)
                XCTAssertEqual(arguments, ["--version"])
                return output
            }
        }
        XCTAssertEqual(try resolve(), ResolvedTool(path: tool, version: ToolVersion(9, 12)))
        output = "OpenConnect version v8.20-1\n"
        XCTAssertThrowsError(try resolve()) {
            XCTAssertEqual(String(describing: $0), "openconnect 8.20 is too old: PassTunnel needs 9.01 or later. Update the openconnect package.")
        }
        output = "garbage"
        XCTAssertThrowsError(try resolve()) { XCTAssertEqual($0 as? ToolFailure, .unknownVersion(name: "openconnect", path: tool)) }
        chmod(tool, 0o777)
        output = "OpenConnect version v9.12\n"
        XCTAssertThrowsError(try resolve()) {
            XCTAssertEqual($0 as? ToolFailure, .untrusted(name: "openconnect", path: tool, reason: "\(tool) is writable by its group or by others."))
        }
    }

    // MARK: - Per type: Palo Alto GlobalProtect (#234)

    /// The same tool with the type's minimum: Cisco AnyConnect 9.01, Palo Alto GlobalProtect 9.11 (owner decision 5,
    /// #226); `disable-ipv6` for GlobalProtect below 9.20 only.
    func testTheMinimumAndIPv6ArePerType() {
        let anyConnect = ToolSpec.openconnect(for: .anyconnect)
        let gp = ToolSpec.openconnect(for: .gp)
        XCTAssertEqual(anyConnect.minimum, ToolSpec.openconnect.minimum)
        XCTAssertNil(anyConnect.purpose)
        XCTAssertEqual(gp.minimum, ToolVersion(9, 11))
        XCTAssertEqual(gp.minimum.description, "9.11")
        XCTAssertEqual(gp.purpose, "Palo Alto GlobalProtect")
        // The same tool, found and read the same way.
        XCTAssertEqual(gp.name, anyConnect.name)
        XCTAssertEqual(gp.candidates, anyConnect.candidates)
        XCTAssertEqual(gp.package, anyConnect.package)
        XCTAssertEqual(gp.versionArguments, anyConnect.versionArguments)
        XCTAssertEqual(gp.parseVersion("OpenConnect version v9.12\n"), ToolVersion(9, 12))

        // version → (AnyConnect allowed, GlobalProtect allowed, GlobalProtect's disable-ipv6)
        let cases: [(String, Bool, Bool, Bool)] = [
            ("v8.20-1", false, false, true),  // Ubuntu 22.04
            ("v9.01-3", true, false, true),  // Debian 12, EPEL 9: Cisco AnyConnect only
            ("v9.10", true, false, true),  // ESP did not work
            ("v9.11", true, true, true),
            ("v9.12", true, true, true),  // Ubuntu 24.04 and 26.04, Debian 13, Fedora, EPEL 10
            ("v9.12-2-gabcdef0", true, true, true),
            ("v9.20", true, true, false),  // IPv6 routes read as includes
            ("v9.21", true, true, false),  // the Mac's
            ("v10.00", true, true, false)
        ]
        for (text, anyConnectOK, gpOK, disableIPv6) in cases {
            let version = ToolSpec.openConnectVersion("OpenConnect version \(text)\n")!
            XCTAssertEqual(version >= anyConnect.minimum, anyConnectOK, text)
            XCTAssertEqual(version >= gp.minimum, gpOK, text)
            XCTAssertEqual(ToolSpec.openConnectDisablesIPv6(.gp, version: version), disableIPv6, text)
            XCTAssertFalse(ToolSpec.openConnectDisablesIPv6(.anyconnect, version: version), "never for Cisco AnyConnect: \(text)")
        }
    }

    /// The refusal names the version found, the type and the version it needs; AnyConnect's text is unchanged.
    func testTheRefusalNamesTheType() {
        XCTAssertEqual(
            ToolFailure.tooOld(
                name: "openconnect", version: ToolVersion(9, 1, twoDigitMinor: true), minimum: ToolSpec.globalProtectOpenConnect.minimum,
                package: "openconnect", purpose: ToolSpec.globalProtectOpenConnect.purpose
            ).description,
            "openconnect 9.01 is too old for Palo Alto GlobalProtect: PassTunnel needs 9.11 or later. Update the openconnect package.")
        XCTAssertEqual(
            ToolFailure.notInstalled(
                name: "openconnect", candidates: ToolSpec.globalProtectOpenConnect.candidates, package: "openconnect",
                minimum: ToolSpec.globalProtectOpenConnect.minimum
            ).description,
            "openconnect is not installed (none of /usr/sbin/openconnect, /usr/bin/openconnect exists). "
                + "Install the distribution's openconnect package, version 9.11 or later.")
        let reason = "openconnect 9.01 is too old for Palo Alto GlobalProtect: PassTunnel needs 9.11 or later. Update the openconnect package."
        XCTAssertEqual(AnyConnectSignIn.unavailable(.gp, reason), .globalProtectToolUnavailable(reason))
        XCTAssertEqual(AnyConnectSignIn.unavailable(.anyconnect, reason), .anyConnectToolUnavailable(reason))
        XCTAssertEqual(PTError.globalProtectToolUnavailable(reason).localizedDescription, "Palo Alto GlobalProtect cannot be used here: " + reason)
        XCTAssertEqual(AutomationErrorCode.of(.globalProtectToolUnavailable(reason)), .configInvalid)
        XCTAssertEqual(ConnectionFailure.of(PTError.globalProtectToolUnavailable(reason), log: nil, handed: nil, at: Date()).kind, .configuration)
        XCTAssertNil(PTError.globalProtectToolUnavailable(reason).unavailableNote, "not a refusal of the type up front")
    }

    /// `DistributionTools.resolve` with each type's spec on one tool: 9.01, 9.10 refused for GlobalProtect only (the
    /// message naming the type), 9.11 and later accepted for both.
    func testResolvingTheToolPerType() throws {
        let base = try XCTUnwrap(HelperCore.realPath(root))
        let bin = base + "/sbin"
        try FileManager.default.createDirectory(atPath: bin, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o755])
        chmod(base, 0o755)
        let tool = bin + "/openconnect"
        try "#!/bin/sh\nexit 0\n".write(toFile: tool, atomically: true, encoding: .utf8)
        chmod(tool, 0o755)
        func spec(_ proto: OpenConnectProtocol) -> ToolSpec {
            let s = ToolSpec.openconnect(for: proto)
            return ToolSpec(
                name: s.name, candidates: [tool], minimum: s.minimum, package: s.package, versionArguments: s.versionArguments,
                parseVersion: s.parseVersion, purpose: s.purpose)
        }
        for (text, shown) in [("v9.01-3", "9.01"), ("v9.10", "9.10")] {
            let resolve = { (proto: OpenConnectProtocol) in
                try DistributionTools.resolve(spec(proto), owner: geteuid(), base: base) { _, _ in "OpenConnect version \(text)\n" }
            }
            XCTAssertEqual(try resolve(.anyconnect).path, tool, text)
            XCTAssertThrowsError(try resolve(.gp)) {
                XCTAssertEqual(
                    String(describing: $0),
                    "openconnect \(shown) is too old for Palo Alto GlobalProtect: PassTunnel needs 9.11 or later. Update the openconnect package.")
            }
        }
        for text in ["v9.11", "v9.12", "v9.20", "v9.21"] {
            for proto in [OpenConnectProtocol.anyconnect, .gp] {
                let found = try DistributionTools.resolve(spec(proto), owner: geteuid(), base: base) { _, _ in "OpenConnect version \(text)\n" }
                XCTAssertEqual(found.path, tool, text)
            }
        }
    }
}
