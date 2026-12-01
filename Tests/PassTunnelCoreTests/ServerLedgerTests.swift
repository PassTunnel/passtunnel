import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared

/// The server addresses a profile's openconnect tunnels came up through (`ServerLedger`, #325), the tunnel interfaces a
/// route left behind never goes through, and Linux's reading of the interfaces' networks (`LinuxNetwork`). Files go to
/// a temporary run root; nothing reads or changes the real routing table.
final class ServerLedgerTests: XCTestCase {
    var runRoot = ""
    let me = geteuid()

    override func setUpWithError() throws {
        var template = Array("/tmp/ptl-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        runRoot = String(cString: made) + "/run"
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: (runRoot as NSString).deletingLastPathComponent)
    }

    func addresses(_ id: String = "acme", uid: uid_t? = nil) -> [String] {
        ServerLedger.addresses(runRoot: runRoot, uid: uid ?? me, profileID: id).map(\.description)
    }

    func testAddressesAreKeptNewestFirstOnceEach() throws {
        XCTAssertEqual(addresses(), [])
        for text in ["192.0.2.10", "2001:db8::10", "192.0.2.10", "198.51.100.7"] {
            try ServerLedger.record(IPAddress(text)!, runRoot: runRoot, uid: me, profileID: "acme")
        }
        XCTAssertEqual(addresses(), ["198.51.100.7", "192.0.2.10", "2001:db8::10"])
        XCTAssertEqual(addresses("other"), [], "per profile")
        XCTAssertEqual(addresses(uid: me + 4242), [], "per user")
        let path = ServerLedger.path(runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertEqual(path, runRoot + "/servers/\(me)/acme")
        XCTAssertEqual(try String(contentsOfFile: path, encoding: .utf8), "198.51.100.7\n192.0.2.10\n2001:db8::10\n")
        var st = stat()
        XCTAssertEqual(stat(path, &st), 0)
        XCTAssertEqual(st.st_mode & 0o777, 0o600)
        XCTAssertEqual(stat(runRoot + "/servers/\(me)", &st), 0)
        XCTAssertEqual(st.st_mode & 0o777, 0o700)
    }

    func testAtMostSixteen() throws {
        for n in 1...20 { try ServerLedger.record(IPAddress("192.0.2.\(n)")!, runRoot: runRoot, uid: me, profileID: "acme") }
        XCTAssertEqual(addresses(), (5...20).reversed().map { "192.0.2.\($0)" })
    }

    func testOnlyAddressesAServerCanHave() {
        for text in ["127.0.0.1", "0.0.0.0", "fe80::1", "224.0.0.1", "::ffff:192.0.2.1"] {
            XCTAssertThrowsError(try ServerLedger.record(IPAddress(text)!, runRoot: runRoot, uid: me, profileID: "acme"), text)
        }
        XCTAssertThrowsError(try ServerLedger.record(IPAddress("192.0.2.1")!, runRoot: runRoot, uid: me, profileID: "../x"))
        XCTAssertEqual(addresses(), [])
    }

    /// Anything but a file as root writes it counts for nothing, as a whole.
    func testAFileNotWrittenByTheLedgerCountsForNothing() throws {
        try ServerLedger.record(IPAddress("192.0.2.10")!, runRoot: runRoot, uid: me, profileID: "acme")
        let path = ServerLedger.path(runRoot: runRoot, uid: me, profileID: "acme")
        try "192.0.2.10\nvpn.example.com\n".write(toFile: path, atomically: false, encoding: .utf8)
        XCTAssertEqual(addresses(), [], "a line that is no address")
        try "192.0.2.10\n127.0.0.1\n".write(toFile: path, atomically: false, encoding: .utf8)
        XCTAssertEqual(addresses(), [], "an address no server can have")

        unlink(path)
        let elsewhere = runRoot + "/elsewhere"
        try "192.0.2.10\n".write(toFile: elsewhere, atomically: false, encoding: .utf8)
        XCTAssertEqual(symlink(elsewhere, path), 0)
        XCTAssertEqual(addresses(), [], "a link")
        unlink(path)
        XCTAssertEqual(link(elsewhere, path), 0)
        XCTAssertEqual(addresses(), [], "a second link to a file")
        unlink(path)
        try String(repeating: "192.0.2.10\n", count: 500).write(toFile: path, atomically: false, encoding: .utf8)
        XCTAssertEqual(addresses(), [], "too large")
    }

    func testTheAddressOfAStart() {
        func start(host: String, resolve: String?) -> OpenConnectStart {
            OpenConnectStart(
                protocol: .gp, profileID: "acme", profileDir: "/d", logPath: "/d/vpn.log", host: host, connectURL: "https://\(host)/",
                resolve: resolve, cookie: "c", serverCert: "")
        }
        XCTAssertEqual(ServerLedger.address(of: start(host: "gw1.example.com", resolve: "gw1.example.com:192.0.2.20")), IPAddress("192.0.2.20"))
        XCTAssertEqual(ServerLedger.address(of: start(host: "gw1.example.com", resolve: "gw1.example.com:2001:db8::20")), IPAddress("2001:db8::20"))
        XCTAssertEqual(ServerLedger.address(of: start(host: "192.0.2.21", resolve: nil)), IPAddress("192.0.2.21"))
        XCTAssertNil(ServerLedger.address(of: start(host: "gw1.example.com", resolve: nil)), "openconnect looks it up itself")
        XCTAssertNil(ServerLedger.address(of: start(host: "gw1.example.com", resolve: "gw1.example.com:127.0.0.1")))
    }

    // MARK: tunnels and Linux's interfaces

    /// OpenVPN on Linux may name its tun device after the config (`corp`): a route through it is never one left behind,
    /// and a full tunnel through it is a full tunnel.
    func testTunnelInterfacesOfAnyName() {
        let routes = [
            KernelRoute(network: IPNetwork("203.0.113.10/32")!, gateway: IPAddress("10.8.0.1"), interface: "corp"),
            KernelRoute(network: IPNetwork("203.0.113.11/32")!, gateway: IPAddress("192.168.1.1"), interface: "eth0")
        ]
        XCTAssertEqual(ServerRoutes.leftBehind(routes: routes, attached: []).map(\.address), ["203.0.113.10", "203.0.113.11"])
        XCTAssertEqual(ServerRoutes.leftBehind(routes: routes, attached: [], tunnels: ["corp"]).map(\.address), ["203.0.113.11"])
        let half = KernelRoute(network: IPNetwork("0.0.0.0/1")!, interface: "corp")
        XCTAssertNil(ServerRoutes.fullTunnel(in: [half]))
        XCTAssertEqual(ServerRoutes.fullTunnel(in: [half], tunnels: ["corp"]), "corp")
    }

    func testLinuxNetworksAndTunnels() {
        let addresses = [
            LinuxNetwork.InterfaceAddress(name: "eth0", address: IPAddress("172.30.1.5")!, prefixLength: 24, up: true),
            LinuxNetwork.InterfaceAddress(name: "eth0", address: IPAddress("fe80::5")!, prefixLength: 64, up: true),
            LinuxNetwork.InterfaceAddress(name: "corp", address: IPAddress("10.8.0.6")!, prefixLength: 24, up: true, pointToPoint: true),
            LinuxNetwork.InterfaceAddress(name: "eth1", address: IPAddress("192.168.1.5")!, prefixLength: 24, up: false),
            LinuxNetwork.InterfaceAddress(name: "lo", address: IPAddress("127.0.0.1")!, prefixLength: 8, up: true, loopback: true)
        ]
        XCTAssertEqual(
            LinuxNetwork.attached(addresses),
            [
                OpenConnectPlan.Attached(IPNetwork("172.30.1.0/24")!, interface: "eth0"),
                OpenConnectPlan.Attached(IPNetwork("fe80::/64")!, interface: "eth0")
            ])
        let links = [
            Netlink.Link(index: 2, name: "eth0"), Netlink.Link(index: 5, name: "wg-office", kind: "wireguard"),
            Netlink.Link(index: 6, name: "vpn0", kind: "tun")
        ]
        XCTAssertEqual(LinuxNetwork.tunnels(addresses: addresses, links: links), ["corp", "wg-office", "vpn0"])
        // The route of the issue on Linux: through a router of eth1, which is down, or of a network eth0 left.
        let routes = [
            KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("172.30.1.1"), interface: "eth0"),
            KernelRoute(network: IPNetwork("203.0.113.10/32")!, gateway: IPAddress("192.168.1.1"), interface: "eth0"),
            KernelRoute(network: IPNetwork("203.0.113.12/32")!, gateway: IPAddress("10.8.0.1"), interface: "vpn0")
        ]
        XCTAssertEqual(
            ServerRoutes.leftBehind(
                routes: routes, attached: LinuxNetwork.attached(addresses), tunnels: LinuxNetwork.tunnels(addresses: addresses, links: links)),
            [ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "eth0")])
    }

    func testTheRefusalCodes() {
        XCTAssertEqual(HelperCore.ServerRouteRefusal.notTheServer("192.0.2.1").code, "not_the_server")
        XCTAssertEqual(HelperCore.ServerRouteRefusal.noServer.code, "not_the_server")
        XCTAssertNil(HelperCore.ServerRouteRefusal.fullTunnel("utun4").code)
        XCTAssertNil(HelperCore.ServerRouteRefusal.sessionRunning.code)
    }
}
