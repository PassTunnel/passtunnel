import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared

/// Before each try the client has the helper remove a route to the profile's server left behind on another network
/// (#325, `ConnectionManager.repairServerRoutes`), records it, and a failure that follows says what happened. The
/// routing table and the name lookups are fixtures (`leftBehindRoutes`, `resolveServerName`), the helper the fake.
extension ConnectionManagerTests {
    nonisolated static let leftRoute = ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
    static let localLog =
        "2026-11-30 09:41:00 Attempting to establish TCP connection with [AF_INET]203.0.113.10:1194\n"
        + "2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.10:1194 failed: Can't assign requested address\n"

    var routeRequests: [ServerRouteRemoval] {
        helper.requests.compactMap { if case .removeServerRoute(let r) = $0 { return r } else { return nil } }
    }

    func managerWithLeftRoute(_ routes: [ServerRoute]? = nil, timing: ConnectionManager.Timing = .init())
        -> (ConnectionManager, lookups: () -> [String])
    {
        let m = makeManager(timing: timing)
        m.leftBehindRoutes = { routes ?? [Self.leftRoute] }
        let lookups = LookupLog()
        m.resolveServerName = { name in
            lookups.append(name)
            return name == "vpn.example.com" ? [IPAddress("203.0.113.10")!] : []
        }
        return (m, { lookups.names })
    }

    final class LookupLog: @unchecked Sendable {
        private let lock = NSLock()
        private var _names: [String] = []
        var names: [String] { lock.lock(); defer { lock.unlock() }; return _names }
        func append(_ name: String) { lock.lock(); _names.append(name); lock.unlock() }
    }

    /// The route of the issue goes before the start; the activity says so after `connecting`, and the connect goes on.
    func testARouteLeftBehindIsRemovedBeforeTheTry() async throws {
        let p = try makeOpenVPN()
        let (m, lookups) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertEqual(routeRequests, [ServerRouteRemoval(profileID: p.id, profileDir: store.dir(p.id).path, address: "203.0.113.10")])
        XCTAssertEqual(lookups(), ["vpn.example.com"])
        let requests = helper.requests.filter {
            switch $0 {
            case .removeServerRoute, .startOpenVPN: return true
            default: return false
            }
        }
        XCTAssertEqual(requests.count, 2)
        if case .removeServerRoute = requests[0] {} else { XCTFail("the route goes before the start: \(requests)") }
        let kinds = m.activity(p.id).map(\.kind)
        let connecting = try XCTUnwrap(kinds.firstIndex { if case .connecting = $0 { return true } else { return false } })
        let removed = try XCTUnwrap(kinds.firstIndex(of: .serverRouteRemoved(address: "203.0.113.10", gateway: "192.0.2.1", interface: "en0")))
        XCTAssertLessThan(connecting, removed)
        XCTAssertTrue(m.state(p.id).isConnected)
    }

    /// Without such a route nothing is looked up or asked; a route to another server is not this profile's.
    func testNothingIsAskedWithoutARouteToTheServer() async throws {
        let p = try makeOpenVPN()
        let (m, lookups) = managerWithLeftRoute([])
        try await m.connect(p.id)
        XCTAssertEqual(routeRequests, [])
        XCTAssertEqual(lookups(), [], "no route, no lookup")
        try await m.disconnect(p.id)

        let other = ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")
        let (m2, lookups2) = managerWithLeftRoute([other])
        try await m2.connect(p.id)
        XCTAssertEqual(routeRequests, [])
        XCTAssertEqual(lookups2(), ["vpn.example.com"])
    }

    /// A FortiGate's host is an address: no lookup.
    func testAFortiGateAddress() async throws {
        var p = try makeForti()
        p.host = "203.0.113.10"
        try store.save(p)
        let (m, lookups) = managerWithLeftRoute()
        _ = m.state(p.id)
        let left = await m.repairServerRoutes(p)
        XCTAssertEqual(left, [])
        XCTAssertEqual(routeRequests.map(\.address), ["203.0.113.10"])
        XCTAssertEqual(lookups(), [])
    }

    /// The helper refuses: the activity says why, and the failure that follows is told as this Mac's, with the route.
    func testARouteTheHelperDidNotRemoveExplainsTheFailure() async throws {
        let p = try makeOpenVPN()
        helper.removeServerRouteReply = { _ in .failure("A VPN takes all traffic through utun6; the routing table is left to it.") }
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _) = managerWithLeftRoute(timing: timing)
        do { try await m.connect(p.id); XCTFail("connected") } catch {
            let text = error.localizedDescription
            XCTAssertTrue(text.hasPrefix("\(ServerRouteTests.ThisMachine) could not reach out to the server vpn.example.com:1194"), text)
        }
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .unreachable)
        XCTAssertEqual(failure.reason, "Can't assign requested address")
        XCTAssertTrue(failure.isLocal)
        let reason = "A VPN takes all traffic through utun6; the routing table is left to it."
        XCTAssertEqual(failure.serverRouteLeftBehind, ServerRouteLeftBehind(Self.leftRoute, notRemoved: reason))
        XCTAssertTrue(try XCTUnwrap(failure.details).contains("PassTunnel could not remove it (\(reason))"))

        let json = try XCTUnwrap(try AutomationJSON.object(failure) as? [String: Any])
        let route = try XCTUnwrap(json["server_route_left_behind"] as? [String: Any])
        XCTAssertEqual(route["gateway"] as? String, "192.168.1.1")
        XCTAssertEqual(route["not_removed"] as? String, reason)

        let details = try XCTUnwrap(m.failureDetails(p.id)).text(timeZone: TimeZone(identifier: "UTC")!)
        XCTAssertTrue(details.contains("Result: This Mac could not reach out to the server (Can't assign requested address)"), details)

        let kinds = m.activity(p.id).map(\.kind)
        XCTAssertTrue(
            kinds.contains(.serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: reason)), "\(kinds)")
        XCTAssertEqual(kinds.last, .unreachable(tries: 1, reason: "Can't assign requested address"))
    }

    /// A helper that does not answer the request is recorded the same way; the connect is still tried.
    func testAHelperErrorIsRecordedAndTheTryGoesOn() async throws {
        let p = try makeOpenVPN()
        helper.removeServerRouteReply = { _ in .failure("The routing table could not be read.") }
        let (m, _) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertTrue(m.state(p.id).isConnected)
        XCTAssertTrue(
            m.activity(p.id).map(\.kind).contains(
                .serverRouteLeftBehind(
                    address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0",
                    reason: "The routing table could not be read.")))
        XCTAssertNil(m.failures[p.id])
    }

    /// A reply without a route: the helper found none to remove (gone meanwhile); nothing is recorded.
    func testNothingRecordedWhenTheHelperFoundNone() async throws {
        let p = try makeOpenVPN()
        helper.removeServerRouteReply = { _ in .success() }
        let (m, _) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertFalse(
            m.activity(p.id).contains {
                switch $0.kind {
                case .serverRouteRemoved, .serverRouteLeftBehind: return true
                default: return false
                }
            })
    }

    /// Palo Alto GlobalProtect and Cisco AnyConnect: the gateway a tunnel goes to need not be the profile's host, so the
    /// helper is asked about the other routes left behind too; it answers from what it saw (`ServerLedger`). Its
    /// `not_the_server` for those says nothing about this profile and is not recorded.
    func testAnOpenConnectProfileAsksAboutRoutesItCannotTie() async throws {
        var p = try store.create(name: "Acme GP", type: .globalprotect)
        p.host = "portal.example.com"
        try store.save(p)
        let (m, lookups) = managerWithLeftRoute()
        let first = await m.repairServerRoutes(p)
        XCTAssertEqual(first, [])
        XCTAssertEqual(lookups(), ["portal.example.com"])
        XCTAssertEqual(routeRequests.map(\.address), ["203.0.113.10"])
        XCTAssertEqual(
            m.activity(p.id).map(\.kind), [.serverRouteRemoved(address: "203.0.113.10", gateway: "192.0.2.1", interface: "en0")])

        helper.removeServerRouteReply = { _ in
            .failure("203.0.113.10 is not the address of this profile's server.", code: HelperResponse.ErrorCode.notTheServer)
        }
        let second = await m.repairServerRoutes(p)
        XCTAssertEqual(second, [])
        XCTAssertEqual(routeRequests.count, 2)
        XCTAssertEqual(m.activity(p.id).count, 1, "nothing recorded for a route that is not the profile's")

        // Another refusal: the helper tied it to the profile (it checks that first), so it is said.
        helper.removeServerRouteReply = { _ in .failure("The routing table could not be read.") }
        let third = await m.repairServerRoutes(p)
        XCTAssertEqual(third, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: "The routing table could not be read.")])

        // An OpenVPN profile asks only about routes to its own servers.
        let openVPN = try makeOpenVPN()
        let (m2, _) = managerWithLeftRoute([ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")])
        let fourth = await m2.repairServerRoutes(try store.get(openVPN.id))
        XCTAssertEqual(fourth, [])
        XCTAssertEqual(routeRequests.count, 3)
    }

    /// `diagnose` lists every route left behind with the profiles whose server has its address.
    func testDiagnoseReportsTheRoutes() async throws {
        let p = try makeOpenVPN()
        let other = ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, lookups) = managerWithLeftRoute([Self.leftRoute, other, network])
        let service = AutomationService(
            store: store, manager: m, helperInspector: FixedHelperInspector(),
            appInfo: AppInfo(version: "9.9.9", build: "99", appPath: "/Applications/PassTunnel.app"),
            network: { NetworkStatus(online: true, interface: .wifi) }, tools: { _ in nil })
        let report = await service.diagnose()
        XCTAssertEqual(
            report.routesLeftBehind,
            [
                ServerRouteLeftBehind(Self.leftRoute, profiles: [p.id]), ServerRouteLeftBehind(other, profiles: []),
                ServerRouteLeftBehind(network, profiles: [])
            ])
        XCTAssertEqual(lookups(), ["vpn.example.com"], "the names once, for the host routes")
        let json = try XCTUnwrap(try AutomationJSON.object(report) as? [String: Any])
        let routes = try XCTUnwrap(json["routes_left_behind"] as? [[String: Any]])
        XCTAssertEqual(routes.first?["profiles"] as? [String], [p.id])
        XCTAssertEqual(routes.first?["address"] as? String, "203.0.113.10")
        XCTAssertEqual(routes.first?["prefix_length"] as? Int, 32)
        XCTAssertEqual(routes.last?["prefix_length"] as? Int, 16)
        #if os(Linux)
        XCTAssertEqual(routes.last?["command"] as? String, "sudo ip -4 route del 10.1.0.0/16 via 192.168.1.1 dev en0")
        #else
        XCTAssertEqual(routes.last?["command"] as? String, "sudo /sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0")
        #endif
        let sentence = ServerRouteLeftBehind(network, profiles: []).sentence
        XCTAssertTrue(sentence.hasPrefix("A route to 10.1.0.0/16 through 192.168.1.1, a router of a network"), sentence)
        XCTAssertTrue(sentence.hasSuffix(": " + (routes.last?["command"] as? String ?? "")), sentence)
        XCTAssertTrue(
            ServerRouteLeftBehind(other, profiles: []).sentence.hasPrefix("A route to 198.51.100.7/32 through"), "no profile's server")

        m.leftBehindRoutes = { nil }
        let unreadable = await service.diagnose()
        XCTAssertNil(unreadable.routesLeftBehind)
    }

    /// What the helper recorded of the profile's own ended sessions goes first, in the activity as what it was; a
    /// server's route it removed is not asked about again.
    func testTheProfilesOwnRecordedRoutesGoFirst() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        helper.removeSessionRoutesReply = { _ in
            var response = HelperResponse.success()
            response.removedRoutes = [network, Self.leftRoute]
            return response
        }
        let (m, lookups) = managerWithLeftRoute([Self.leftRoute, network])
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [])
        XCTAssertEqual(lookups(), [], "nothing left to tie to the profile")
        XCTAssertEqual(routeRequests, [])
        XCTAssertTrue(helper.requests.contains(.removeSessionRoutes(profileID: p.id)))
        XCTAssertEqual(
            m.activity(p.id).map(\.kind),
            [
                .networkRouteRemoved(network: "10.1.0.0/16", gateway: "192.168.1.1", interface: "en0"),
                .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
            ])

        // Without any route that leads nowhere, nothing is asked.
        helper.removeSessionRoutesReply = { _ in .success() }
        let (quiet, _) = managerWithLeftRoute([])
        let before = helper.requests.count
        _ = await quiet.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(helper.requests.count, before)
    }

    /// No manager of the tests ever falls back to the real helper's run directory for a management socket.
    func testTheTestsNeverReachTheRealRunDirectory() {
        XCTAssertEqual(makeManager().helperRunRoot, "/nonexistent/passtunnel-test-run")
        XCTAssertNotEqual(makeManager().helperRunRoot, PT.helperRunRoot)
    }
}
