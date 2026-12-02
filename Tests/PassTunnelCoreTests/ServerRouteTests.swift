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
    static let thisCommand = "this command in Terminal", command = "sudo /sbin/route -n delete -inet -host 203.0.113.10 192.168.1.1"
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
        // An IPv6 link-local router on an interface that is up.
        XCTAssertEqual(dead([Self.route("2001:db8:5::11/128", via: "fe80::1")], Self.issueStates), [])
        // Wi-Fi off: the interface is there without addresses: observed, and the route leads nowhere.
        XCTAssertEqual(dead(Self.issueTable, ["en0": Self.state([], up: false)]), [Self.issueRoute])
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
            dead([Self.route("0.0.0.0/2", via: "192.168.1.1")], Self.issueStates),
            [ServerRoute(address: "0.0.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 2)], "diagnose shows what may be removed")
    }

    func testAFullTunnelThroughATunnelInterface() {
        XCTAssertNil(ServerRoutes.fullTunnel(in: Self.issueTable))
        XCTAssertEqual(ServerRoutes.fullTunnel(in: Self.issueTable + [Self.route("0.0.0.0/1", "utun6")]), "utun6")
        XCTAssertEqual(ServerRoutes.fullTunnel(in: [Self.route("0.0.0.0/1", "corp")], tunnels: ["corp"]), "corp")
        XCTAssertNil(ServerRoutes.fullTunnel(in: [Self.route("10.0.0.0/8", "utun6")]))
    }

    /// Every selector the platform's command takes: the gateway on the Mac; gateway, device and metric on Linux.
    func testTheRemovalCommand() throws {
        let network = SessionRoutes.Route(network: IPNetwork("10.1.0.0/16")!, gateway: IPAddress("192.168.1.1")!, interface: "en0")
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(Self.issueRecord, tools: .macOS)).line, "/sbin/route -n delete -inet -host 203.0.113.10 192.168.1.1")
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(network, tools: .macOS)).line,
            "/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1")
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(network, metric: 100, tools: .linux(ip: "/usr/sbin/ip"))).line,
            "/usr/sbin/ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev en0 metric 100")
        let linkLocal = SessionRoutes.Route(network: IPNetwork("2001:db8:5::/48")!, gateway: IPAddress("fe80::1")!, interface: "en0")
        XCTAssertEqual(
            try XCTUnwrap(ServerRoutes.removal(linkLocal, tools: .macOS)).line,
            "/sbin/route -n delete -inet6 -net 2001:db8:5:: -prefixlen 48 fe80::1%en0")
        XCTAssertNil(ServerRoutes.removal(ServerRoute(address: "vpn.example.com", gateway: "192.168.1.1", interface: "en0"), tools: .macOS))
    }

    // MARK: the request (protocol 6)

    func testTheRequestDecodes() throws {
        let request = HelperRequest.removeSessionRoutes(profileID: "acme")
        let data = try request.jsonData()
        XCTAssertEqual(String(decoding: data, as: UTF8.self), #"{"profile_id":"acme","protocol_version":6,"type":"remove_session_routes"}"#)
        XCTAssertEqual(try HelperCore.decodeRequest(data), request)
        XCTAssertThrowsError(
            try HelperCore.decodeRequest(Data(#"{"type":"remove_server_route","protocol_version":6,"address":"203.0.113.10"}"#.utf8))
        ) {
            XCTAssertEqual($0 as? HelperCore.RequestError, .unknownType("remove_server_route"), "no request names an address any more")
        }
        var response = HelperResponse.success()
        response.removedRoutes = [Self.issueRoute]
        let json = String(decoding: try response.jsonData(), as: UTF8.self)
        XCTAssertTrue(
            json.contains(#""removed_routes":[{"address":"203.0.113.10","gateway":"192.168.1.1","interface":"en0","prefix_length":32}]"#), json)
        XCTAssertEqual(try HelperResponse(jsonData: response.jsonData()), response)
    }

    func testServerAddresses() {
        for good in ["203.0.113.10", "2001:db8::10"] { XCTAssertNotNil(HelperCore.serverAddress(good), good) }
        for bad in ["", "vpn.example.com", "203.0.113.010", "0.0.0.0", "127.0.0.1", "fe80::1", "::ffff:203.0.113.10", "-host"] {
            XCTAssertNil(HelperCore.serverAddress(bad), bad)
        }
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
        XCTAssertFalse(f.isLocal, "without a route left behind, the network may be the server's")
        f.serverRouteLeftBehind = ServerRouteLeftBehind(Self.issueRoute, notRemoved: "The routing table could not be read.")
        XCTAssertTrue(f.isLocal)
        f.reason = "Connection refused"
        XCTAssertFalse(f.isLocal, "a server that refused was reached")
        f.reason = nil
        XCTAssertTrue(f.isLocal)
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
            text.contains(
                "PassTunnel could not remove it. Restarting \(Self.theMachine) removes it, and so does \(Self.thisCommand): \(Self.command)"), text)
    }
}

// MARK: - The helper's checks
