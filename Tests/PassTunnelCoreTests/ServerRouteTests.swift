import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared
@testable import PassTunnelVPNConfig

/// A host route to a VPN server left behind through a router of a network the Mac is no longer on (#325): which routes
/// count (`ServerRoutes`), how they are removed, the request, and how a failure tells a local error. Every routing
/// table here is a fixture; nothing reads or changes the real one.
final class ServerRouteTests: XCTestCase {
    static func route(
        _ network: String, via gateway: String? = nil, _ interface: String = "en0", reject: Bool = false, scoped: Bool = false,
        cloned: Bool = false
    ) -> KernelRoute {
        KernelRoute(
            network: IPNetwork(network)!, gateway: gateway.flatMap(IPAddress.init), interface: interface, reject: reject, scoped: scoped,
            cloned: cloned)
    }

    static func attached(_ network: String, _ interface: String = "en0") -> OpenConnectPlan.Attached {
        OpenConnectPlan.Attached(IPNetwork(network)!, interface: interface)
    }

    /// The Mac of #325: on 172.30.1.0/24 now, with the route an earlier session added on 192.168.1.0/24.
    static let issueTable = [
        route("0.0.0.0/0", via: "172.30.1.1"),
        route("172.30.1.0/24"),
        route("203.0.113.10/32", via: "192.168.1.1")
    ]
    static let issueAttached = [attached("172.30.1.0/24"), attached("fe80::/64")]
    static let issueRoute = ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
    /// How the messages name this computer.
    #if os(Linux)
    static let thisMachine = "this computer", theMachine = "the computer", ThisMachine = "This computer"
    static let thisCommand = "this command", command = "sudo ip -4 route del 203.0.113.10/32 via 192.168.1.1 dev en0"
    #else
    static let thisMachine = "this Mac", theMachine = "the Mac", ThisMachine = "This Mac"
    static let thisCommand = "this command in Terminal", command = "sudo /sbin/route -n delete -inet -host 203.0.113.10"
    #endif

    // MARK: which routes

    func testTheRouteOfTheIssueIsFound() {
        XCTAssertEqual(ServerRoutes.leftBehind(routes: Self.issueTable, attached: Self.issueAttached), [Self.issueRoute])
        XCTAssertEqual(
            ServerRoutes.leftBehind(to: IPAddress("203.0.113.10")!, routes: Self.issueTable, attached: Self.issueAttached), Self.issueRoute)
        XCTAssertNil(ServerRoutes.leftBehind(to: IPAddress("203.0.113.11")!, routes: Self.issueTable, attached: Self.issueAttached))
        XCTAssertEqual(Self.issueRoute.description, "203.0.113.10/32 via 192.168.1.1 on en0")
    }

    /// On the network it was added on, the route works (OpenVPN finds it there, "File exists"): never one of them.
    func testARouteThroughARouterOfTheNetworkTheMacIsOnIsKept() {
        let attached = [Self.attached("192.168.1.0/24")]
        XCTAssertEqual(ServerRoutes.leftBehind(routes: Self.issueTable, attached: attached), [])
    }

    /// The router's network attached to another interface does not make the route work through this one.
    func testTheRouterMustBeOnTheRoutesOwnInterface() {
        let attached = [Self.attached("192.168.1.0/24", "en7")]
        XCTAssertEqual(ServerRoutes.leftBehind(routes: Self.issueTable, attached: attached), [Self.issueRoute])
    }

    func testOnlyPlainHostRoutesThroughAGatewayOnAnInterfaceThatIsNoTunnelCount() {
        let none: [KernelRoute] = [
            Self.route("203.0.113.0/24", via: "192.168.1.1"),  // not a host route
            Self.route("0.0.0.0/0", via: "192.168.1.1"),  // the default route
            Self.route("0.0.0.0/1", via: "192.168.1.1"),
            Self.route("203.0.113.10/32", via: "192.168.1.1", scoped: true),  // interface-scoped
            Self.route("203.0.113.11/32", via: "192.168.1.1", cloned: true),  // made by the kernel
            Self.route("203.0.113.12/32", via: "127.0.0.1", "lo0", reject: true),
            Self.route("203.0.113.13/32"),  // to an interface, no gateway
            Self.route("203.0.113.14/32", via: "192.168.1.1", "utun4"),  // a tunnel's (another VPN's)
            Self.route("203.0.113.15/32", via: "192.168.1.1", "ppp0"),
            Self.route("203.0.113.16/32", via: "192.168.1.1", "ipsec0"),
            Self.route("203.0.113.17/32", via: "192.168.1.1", ""),  // no interface name
            Self.route("127.0.0.1/32", via: "192.168.1.1"),  // a special destination
            Self.route("169.254.1.1/32", via: "192.168.1.1"),  // link-local
            Self.route("203.0.113.18/32", via: "0.0.0.0"),  // a special gateway
            Self.route("2001:db8::10/128", via: "192.168.1.1")  // another family's gateway
        ]
        XCTAssertEqual(ServerRoutes.leftBehind(routes: none, attached: Self.issueAttached), [])
        XCTAssertTrue(ServerRoutes.isTunnelInterface("utun12"))
        XCTAssertTrue(ServerRoutes.isTunnelInterface("wg0"))
        XCTAssertFalse(ServerRoutes.isTunnelInterface("en0"))
        XCTAssertFalse(ServerRoutes.isTunnelInterface("bridge100"))
        XCTAssertFalse(ServerRoutes.isTunnelInterface("utunx"))
    }

    func testIPv6() {
        let routes = [
            Self.route("2001:db8:5::10/128", via: "2001:db8:1::1"),
            // A link-local router on an interface that is up is always on its fe80::/64.
            Self.route("2001:db8:5::11/128", via: "fe80::1")
        ]
        XCTAssertEqual(
            ServerRoutes.leftBehind(routes: routes, attached: Self.issueAttached),
            [ServerRoute(address: "2001:db8:5::10", gateway: "2001:db8:1::1", interface: "en0")])
        XCTAssertEqual(
            ServerRoutes.leftBehind(routes: routes, attached: Self.issueAttached + [Self.attached("2001:db8:1::/64")]), [])
        XCTAssertEqual(
            ServerRoute(address: "2001:db8:5::10", gateway: "2001:db8:1::1", interface: "en0").description,
            "2001:db8:5::10/128 via 2001:db8:1::1 on en0")
    }

    func testAFullTunnelThroughATunnelInterface() {
        XCTAssertNil(ServerRoutes.fullTunnel(in: Self.issueTable))
        XCTAssertEqual(ServerRoutes.fullTunnel(in: Self.issueTable + [Self.route("0.0.0.0/1", "utun6")]), "utun6")
        XCTAssertEqual(ServerRoutes.fullTunnel(in: [Self.route("0.0.0.0/0", "ppp0")]), "ppp0")
        XCTAssertNil(ServerRoutes.fullTunnel(in: [Self.route("0.0.0.0/1", "utun6", scoped: true)]))
        XCTAssertNil(ServerRoutes.fullTunnel(in: [Self.route("10.0.0.0/8", "utun6")]))
    }

    func testTheRemovalCommand() throws {
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(Self.issueRoute, tools: .macOS)).line, "/sbin/route -n delete -inet -host 203.0.113.10")
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(Self.issueRoute, tools: .linux(ip: "/usr/sbin/ip"))).line,
            "/usr/sbin/ip -4 route del 203.0.113.10/32 via 192.168.1.1 dev en0")
        XCTAssertNil(ServerRoutes.removal(ServerRoute(address: "vpn.example.com", gateway: "192.168.1.1", interface: "en0"), tools: .macOS))
        XCTAssertNil(ServerRoutes.removal(ServerRoute(address: "203.0.113.10", gateway: "2001:db8::1", interface: "en0"), tools: .macOS))
        XCTAssertNil(ServerRoutes.removal(ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "-x"), tools: .macOS))
    }

    // MARK: the request (protocol 6)

    func testTheRequestDecodes() throws {
        let request = HelperRequest.removeServerRoute(
            ServerRouteRemoval(profileID: "acme", profileDir: "/d", address: "203.0.113.10"))
        let data = try request.jsonData()
        XCTAssertEqual(
            String(decoding: data, as: UTF8.self),
            #"{"address":"203.0.113.10","profile_dir":"\/d","profile_id":"acme","protocol_version":6,"type":"remove_server_route"}"#)
        XCTAssertEqual(try HelperCore.decodeRequest(data), request)
        XCTAssertThrowsError(
            try HelperCore.decodeRequest(Data(#"{"type":"remove_server_route","protocol_version":6,"profile_id":"a","profile_dir":"/d"}"#.utf8))
        ) { XCTAssertEqual($0 as? HelperCore.RequestError, .invalidField("address")) }
        // A protocol-5 client (or helper) never gets this far.
        XCTAssertThrowsError(
            try HelperCore.decodeRequest(
                Data(#"{"type":"remove_server_route","protocol_version":5,"profile_id":"a","profile_dir":"/d","address":"203.0.113.10"}"#.utf8))
        ) { XCTAssertEqual($0 as? HelperCore.RequestError, .versionMismatch(client: 5, helper: 6)) }
    }

    func testTheReplyNamesTheRouteRemoved() throws {
        var response = HelperResponse.success()
        response.serverRoute = Self.issueRoute
        let json = String(decoding: try response.jsonData(), as: UTF8.self)
        XCTAssertTrue(json.contains(#""server_route":{"address":"203.0.113.10","gateway":"192.168.1.1","interface":"en0","prefix_length":32}"#), json)
        XCTAssertEqual(try HelperResponse(jsonData: response.jsonData()), response)
        XCTAssertNil(try HelperResponse(jsonData: HelperResponse.success().jsonData()).serverRoute)
    }

    func testServerAddresses() {
        for good in ["203.0.113.10", "2001:db8::10", "192.0.2.1"] { XCTAssertNoThrow(try HelperCore.serverAddress(good), good) }
        for bad in [
            "", "vpn.example.com", "203.0.113.010", "0.0.0.0", "127.0.0.1", "224.0.0.1", "255.255.255.255", "169.254.1.1", "fe80::1",
            "::1", "::ffff:203.0.113.10", "203.0.113.10/32", "203.0.113.10 ", "-host"
        ] {
            XCTAssertThrowsError(try HelperCore.serverAddress(bad), bad) {
                XCTAssertEqual($0 as? HelperCore.ServerRouteRefusal, .invalidAddress)
            }
        }
    }

    func testIsAddressOfHosts() {
        let address = IPAddress("203.0.113.10")!
        var asked: [String] = []
        let resolve: (String) -> [IPAddress] = { name in
            asked.append(name)
            return name == "vpn.example.com" ? [address] : []
        }
        XCTAssertTrue(HelperCore.isAddress(address, of: ["203.0.113.10"], resolve: resolve))
        XCTAssertEqual(asked, [], "an address is never looked up")
        XCTAssertTrue(HelperCore.isAddress(address, of: ["other.example.com", "VPN.example.com."], resolve: resolve))
        XCTAssertEqual(asked, ["other.example.com", "vpn.example.com"])
        asked = []
        XCTAssertFalse(HelperCore.isAddress(address, of: ["-x", "a b", "203.0.113.11"], resolve: resolve))
        XCTAssertEqual(asked, [], "only plain DNS names are looked up")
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

    func testTheLogSaysTheErrorIsLocal() {
        XCTAssertEqual(VPNLog.verdict(Self.tcpLog), VPNLog.Verdict(kind: .unreachable, reason: "Can't assign requested address"))
        XCTAssertEqual(VPNLog.verdict(Self.udpLog), VPNLog.Verdict(kind: .unreachable, reason: "Can't assign requested address"))
        XCTAssertEqual(
            VPNLog.verdict("2026-11-30 09:41:10 Server poll timeout, restarting"), VPNLog.Verdict(kind: .unreachable, reason: "Server poll timeout"))
        XCTAssertTrue(PTError.isLocalConnectError("Can't assign requested address"))
        XCTAssertTrue(PTError.isLocalConnectError("Cannot assign requested address"))
        XCTAssertFalse(PTError.isLocalConnectError("Connection refused"))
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
        XCTAssertFalse(f.isLocal, "without a route left behind, the network may be the server's")
        f.serverRouteLeftBehind = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "The routing table could not be read.")
        XCTAssertTrue(f.isLocal)
        f.reason = "Connection refused"
        XCTAssertFalse(f.isLocal, "a server that refused was reached")
        f.reason = nil
        XCTAssertTrue(f.isLocal)
        f.kind = .authRejected
        XCTAssertFalse(f.isLocal)
    }

    func testTheSentenceNamesTheRoute() {
        let removable = ServerRouteLeftBehind(Self.issueRoute)
        XCTAssertEqual(
            removable.sentence,
            "A route to the server (203.0.113.10) that an earlier VPN session left behind is still in the routing table. It goes through "
                + "192.168.1.1, a router of a network \(Self.thisMachine) is no longer on, so nothing can reach the server from here. PassTunnel "
                + "removes it before it connects; restarting \(Self.theMachine) removes it too.")
        let kept = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "A VPN takes all traffic through utun6; the routing table is left to it.")
        XCTAssertTrue(
            kept.sentence.hasSuffix(
                "PassTunnel could not remove it (A VPN takes all traffic through utun6; the routing table is left to it.). Restarting \(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command)"
            ),
            kept.sentence)
    }

    func testTheActivityEvents() throws {
        let at = Date(timeIntervalSince1970: 1_790_000_000)
        let removed = ActivityEvent(at: at, .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0"))
        let left = ActivityEvent(
            at: at,
            .serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: "The routing table could not be read."))
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        for event in [removed, left] {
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
                + "could not be removed (The routing table could not be read.)")
    }

    func testCopyDetailsSayTheMacCouldNotReachOut() {
        var failure = ConnectionFailure(kind: .unreachable, at: Date(timeIntervalSince1970: 0), reason: "Can't assign requested address")
        failure.serverRouteLeftBehind = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "")
        let text = FailureDetails(
            profileName: "Acme", server: "203.0.113.10:443 (TCP)", failure: failure, network: NetworkStatus(online: true, interface: .wifi),
            app: AppInfo(version: "9.9.9", build: "99", appPath: "/Applications/PassTunnel.app"), at: Date(timeIntervalSince1970: 0)
        ).text(timeZone: TimeZone(identifier: "UTC")!)
        XCTAssertTrue(text.contains("Result: This Mac could not reach out to the server (Can't assign requested address)"), text)
        XCTAssertFalse(text.contains("did not answer"), text)
        XCTAssertTrue(text.contains("A route to the server (203.0.113.10) that an earlier VPN session left behind"), text)
        XCTAssertTrue(
            text.contains("PassTunnel could not remove it. Restarting \(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command)"), text)
    }
}

// MARK: - The helper's checks

#if os(macOS)
/// `HelperCore.removeServerRoute` against a routing table in memory (`FakeOpenConnectSystem`) and profile directories in a
/// temporary home, as the helper runs it.
final class ServerRouteRemovalTests: XCTestCase {
    var base: URL!
    var home: URL!
    var profiles: URL!
    let me = getuid()
    var system: FakeOpenConnectSystem!
    var lookedUp: [String] = []
    var names: [String: [IPAddress]] = ["vpn.example.com": [IPAddress("203.0.113.10")!]]

    override func setUpWithError() throws {
        var template = Array("/tmp/pt-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        base = URL(fileURLWithPath: String(cString: made))
        home = base.appendingPathComponent("home")
        profiles = home.appendingPathComponent(PT.profilesSubpath)
        try makeProfile("acme", config: "client\nremote vpn.example.com 1194\n")
        system = FakeOpenConnectSystem()
        system.attached = ServerRouteTests.issueAttached
        system.table = ServerRouteTests.issueTable
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: base)
    }

    func makeProfile(_ id: String, config: String? = nil, profileJSON: String? = nil) throws {
        let dir = profiles.appendingPathComponent(id)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        if let config { try config.write(to: dir.appendingPathComponent("config.ovpn"), atomically: true, encoding: .utf8) }
        if let profileJSON { try profileJSON.write(to: dir.appendingPathComponent("profile.json"), atomically: true, encoding: .utf8) }
    }

    var core: HelperCore {
        let homePath = home.path
        let me = self.me
        return HelperCore(
            runRoot: base.appendingPathComponent("run").path, homeDirectory: { $0 == me ? homePath : nil }, userName: { _ in "alice" })
    }

    func dir(_ id: String) -> String { profiles.appendingPathComponent(id).path }

    func remove(
        _ address: String = "203.0.113.10", id: String = "acme", profileDir: String? = nil, sessions: [ServerRouteSession] = []
    ) -> Result<ServerRoute?, HelperCore.ServerRouteRefusal> {
        core.removeServerRoute(
            ServerRouteRemoval(profileID: id, profileDir: profileDir ?? dir(id), address: address), uid: me, sessions: sessions,
            system: system,
            resolve: { [unowned self] name in
                lookedUp.append(name)
                return names[name] ?? []
            })
    }

    var serverRoutes: [KernelRoute] { system.table.filter { $0.network == IPNetwork("203.0.113.10/32") } }

    func testTheRouteLeftBehindIsRemoved() throws {
        XCTAssertEqual(try remove().get(), ServerRouteTests.issueRoute)
        XCTAssertEqual(system.log, ["/sbin/route -n delete -inet -host 203.0.113.10"])
        XCTAssertEqual(serverRoutes, [])
        XCTAssertEqual(lookedUp, ["vpn.example.com"])
        XCTAssertEqual(system.table.count, 2, "the default route and the network's stay")
        // Once gone, nothing more to do.
        XCTAssertEqual(try remove().get(), nil)
        XCTAssertEqual(system.log.count, 1)
    }

    func testAnAddressInTheConfigNeedsNoLookup() throws {
        try makeProfile("lab", config: "client\nremote 203.0.113.10 443 tcp\n")
        XCTAssertEqual(try remove(id: "lab").get(), ServerRouteTests.issueRoute)
        XCTAssertEqual(lookedUp, [])
    }

    func testTheHostOfAProfileWithoutConfig() throws {
        try makeProfile("forti", profileJSON: #"{"type":"forti","host":" VPN.example.com ","port":443}"#)
        XCTAssertEqual(try remove(id: "forti").get(), ServerRouteTests.issueRoute)
        XCTAssertEqual(lookedUp, ["vpn.example.com"])
    }

    func testOnlyTheProfilesServer() {
        names["vpn.example.com"] = [IPAddress("203.0.113.99")!]
        XCTAssertEqual(remove(), .failure(.notTheServer("203.0.113.10")))
        XCTAssertEqual(system.log, [], "nothing run")
        XCTAssertEqual(serverRoutes.count, 1)
    }

    /// A config the helper would not run names no server it connects to.
    func testAConfigThatFailsTheSanitizerNamesNoServer() throws {
        try makeProfile("bad", config: "client\nremote 203.0.113.10\nup /bin/sh\n")
        XCTAssertEqual(remove(id: "bad"), .failure(.noServer))
        XCTAssertEqual(system.log, [])
    }

    func testTheProfileDirectoryIsCheckedAsForAStart() throws {
        XCTAssertEqual(remove(id: "acme", profileDir: base.path), .failure(.noServer))
        XCTAssertEqual(remove(id: "../acme"), .failure(.noServer))
        try makeProfile("open", config: "client\nremote 203.0.113.10\n")
        chmod(dir("open"), 0o777)
        XCTAssertEqual(remove(id: "open"), .failure(.noServer), "a directory others can write")
        XCTAssertEqual(remove(id: "missing"), .failure(.noServer))
        XCTAssertEqual(system.log, [])
    }

    func testOnlyAnAddressAServerCanHave() {
        for address in ["vpn.example.com", "0.0.0.0", "127.0.0.1", "fe80::1", "203.0.113.010"] {
            XCTAssertEqual(remove(address), .failure(.invalidAddress), address)
        }
        XCTAssertEqual(system.log, [])
    }

    func testARouteThatWorksIsLeftAlone() {
        system.attached = [ServerRouteTests.attached("192.168.1.0/24")]
        XCTAssertEqual(remove(), .success(nil))
        XCTAssertEqual(system.log, [])
    }

    func testNeverWhileTheProfilesSessionRuns() {
        let own = ServerRouteSession(profileID: "acme", uid: me, isOpenConnect: false, runDir: "/nonexistent", profileDir: dir("acme"))
        XCTAssertEqual(remove(sessions: [own]), .failure(.sessionRunning))
        XCTAssertEqual(system.log, [])
    }

    func testNeverWhenAnotherSessionGoesToThatServer() throws {
        try makeProfile("same", config: "client\nremote 203.0.113.10 1194\n")
        try makeProfile("other", config: "client\nremote other.example.com 1194\n")
        let same = ServerRouteSession(profileID: "same", uid: me, isOpenConnect: false, runDir: "/nonexistent", profileDir: dir("same"))
        let other = ServerRouteSession(profileID: "other", uid: me, isOpenConnect: false, runDir: "/nonexistent", profileDir: dir("other"))
        let unknown = ServerRouteSession(profileID: "gone", uid: me, isOpenConnect: false, runDir: "/nonexistent", profileDir: nil)
        XCTAssertEqual(remove(sessions: [other, same]), .failure(.usedBySession("same")))
        XCTAssertEqual(remove(sessions: [unknown]), .failure(.usedBySession("gone")), "a session whose profile is not known")
        XCTAssertEqual(system.log, [])
        XCTAssertEqual(try remove(sessions: [other]).get(), ServerRouteTests.issueRoute)
    }

    func testAnOpenConnectSessionsRecordDecides() throws {
        let runDir = base.appendingPathComponent("run-gp")
        try FileManager.default.createDirectory(at: runDir, withIntermediateDirectories: true)
        let session = ServerRouteSession(profileID: "gp", uid: me, isOpenConnect: true, runDir: runDir.path, profileDir: nil)
        // No record yet: its hook has changed nothing.
        XCTAssertEqual(try remove(sessions: [session]).get(), ServerRouteTests.issueRoute)

        system.table = ServerRouteTests.issueTable
        system.log = []
        var record = try XCTUnwrap(OpenConnectRecord(interface: "utun5"))
        let gateway = try XCTUnwrap(OpenConnectPlan.Gateway(address: IPAddress("192.168.1.1"), interface: "en0"))
        let change = OpenConnectPlan.Change.route(OpenConnectPlan.Route(IPNetwork("203.0.113.10/32")!, via: .gateway(gateway)))
        try record.append(.existed(change))
        let path = OpenConnectJournal.path(runDir: runDir.path)
        try HelperCore.writeNewFile(path, Data(try record.text().utf8), mode: 0o600)
        XCTAssertEqual(remove(sessions: [session]), .failure(.usedBySession("gp")))

        unlink(path)
        try HelperCore.writeNewFile(path, Data("not a record\n".utf8), mode: 0o600)
        XCTAssertEqual(remove(sessions: [session]), .failure(.usedBySession("gp")), "a record that cannot be read")
        XCTAssertEqual(system.log, [])
    }

    /// A GlobalProtect gateway the portal chose, or another address behind the name: none of the profile's files names
    /// it, but a tunnel of the profile came up through it (`ServerLedger`). No name is looked up for it.
    func testAnAddressATunnelOfTheProfileCameUpThrough() throws {
        names["vpn.example.com"] = [IPAddress("203.0.113.99")!]
        XCTAssertEqual(remove(), .failure(.notTheServer("203.0.113.10")))
        let runRoot = base.appendingPathComponent("run").path
        try ServerLedger.record(IPAddress("203.0.113.10")!, runRoot: runRoot, uid: me + 1, profileID: "acme")
        try ServerLedger.record(IPAddress("203.0.113.10")!, runRoot: runRoot, uid: me, profileID: "other")
        XCTAssertEqual(remove(), .failure(.notTheServer("203.0.113.10")), "another user's, another profile's")
        lookedUp = []
        try ServerLedger.record(IPAddress("203.0.113.10")!, runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertEqual(try remove().get(), ServerRouteTests.issueRoute)
        XCTAssertEqual(lookedUp, [], "the ledger is asked before any name")
        // A profile whose files name no server still has the ledger's.
        try makeProfile("gp", profileJSON: #"{"type":"globalprotect"}"#)
        system.table = ServerRouteTests.issueTable
        XCTAssertEqual(remove(id: "gp"), .failure(.noServer))
        try ServerLedger.record(IPAddress("203.0.113.10")!, runRoot: runRoot, uid: me, profileID: "gp")
        XCTAssertEqual(try remove(id: "gp").get(), ServerRouteTests.issueRoute)
    }

    /// A running session of another profile whose tunnels came up through that address holds the route.
    func testAnotherSessionsLedgerCounts() throws {
        try makeProfile("other", config: "client\nremote other.example.com 1194\n")
        try ServerLedger.record(IPAddress("203.0.113.10")!, runRoot: base.appendingPathComponent("run").path, uid: me, profileID: "other")
        let other = ServerRouteSession(profileID: "other", uid: me, isOpenConnect: false, runDir: "/nonexistent", profileDir: dir("other"))
        XCTAssertEqual(remove(sessions: [other]), .failure(.usedBySession("other")))
    }

    /// A point-to-point interface is a tunnel, whatever its name.
    func testNeverThroughATunnelOfAnyName() {
        system.table = [ServerRouteTests.route("203.0.113.10/32", via: "10.8.0.1", "corp")]
        system.pointToPoint = ["corp"]
        XCTAssertEqual(remove(), .success(nil))
        system.table.append(ServerRouteTests.route("0.0.0.0/1", "corp"))
        system.table.append(ServerRouteTests.route("203.0.113.10/32", via: "192.168.1.1"))
        XCTAssertEqual(remove(), .failure(.fullTunnel("corp")))
        XCTAssertEqual(system.log, [])
    }

    func testNeverWhileAVPNTakesAllTraffic() {
        system.table.append(ServerRouteTests.route("0.0.0.0/1", "utun6"))
        XCTAssertEqual(remove(), .failure(.fullTunnel("utun6")))
        XCTAssertEqual(system.log, [])
    }

    func testARemovalThatFails() {
        system.failing = { _ in .init(status: 1, output: "route: writing to routing socket: not in table") }
        XCTAssertEqual(remove(), .failure(.removalFailed("exit status 1: route: writing to routing socket: not in table")))
        system.failing = { _ in nil }
        system.routesReadable = false
        XCTAssertEqual(remove(), .failure(.routesUnreadable))
    }
}
#endif
