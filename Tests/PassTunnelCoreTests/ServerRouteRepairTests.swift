import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared

/// Before each try, when the routing table holds a route that leads nowhere, the client asks the helper once to remove
/// the routes the profile's own ended sessions added (#325, `ConnectionManager.repairServerRoutes`) and records what it
/// removed; a host route to the profile's server that is still there is reported with its command, and a failure that
/// follows says so. The routing table and the name lookups are fixtures (`leftBehindRoutes`, `resolveServerName`), the
/// helper the fake.
extension ConnectionManagerTests {
    nonisolated static let leftRoute = ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
    static let localLog =
        "2026-11-30 09:41:00 Attempting to establish TCP connection with [AF_INET]203.0.113.10:1194\n"
        + "2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.10:1194 failed: Can't assign requested address\n"
    /// Why a route to the profile's server that no session record covers stays.
    static let noRecord = "no record shows that a PassTunnel session added it, so PassTunnel leaves it to you"

    var routeRequests: [String] {
        helper.requests.compactMap { if case .removeSessionRoutes(let id) = $0 { return id } else { return nil } }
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

    func removing(_ routes: [ServerRoute]) {
        helper.removeSessionRoutesReply = { _ in
            var response = HelperResponse.success()
            response.removedRoutes = routes
            return response
        }
    }

    final class LookupLog: @unchecked Sendable {
        private let lock = NSLock()
        private var _names: [String] = []
        var names: [String] { lock.lock(); defer { lock.unlock() }; return _names }
        func append(_ name: String) { lock.lock(); _names.append(name); lock.unlock() }
    }

    /// The route of the issue, which the profile's ended session added, goes before the start; the activity says so
    /// after `connecting`, nothing is looked up, and the connect goes on.
    func testARouteLeftBehindIsRemovedBeforeTheTry() async throws {
        let p = try makeOpenVPN()
        removing([Self.leftRoute])
        let (m, lookups) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertEqual(routeRequests, [p.id], "one request")
        XCTAssertEqual(lookups(), [])
        let requests = helper.requests.filter {
            switch $0 {
            case .removeSessionRoutes, .startOpenVPN: return true
            default: return false
            }
        }
        XCTAssertEqual(requests.count, 2)
        if case .removeSessionRoutes = requests[0] {} else { XCTFail("the routes go before the start: \(requests)") }
        let kinds = m.activity(p.id).map(\.kind)
        let connecting = try XCTUnwrap(kinds.firstIndex { if case .connecting = $0 { return true } else { return false } })
        let removed = try XCTUnwrap(kinds.firstIndex(of: .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")))
        XCTAssertLessThan(connecting, removed)
        XCTAssertTrue(m.state(p.id).isConnected)
    }

    /// Without a route that leads nowhere nothing is asked or looked up; a route to another server is not this profile's.
    func testNothingIsAskedWithoutARouteThatLeadsNowhere() async throws {
        let p = try makeOpenVPN()
        let (m, lookups) = managerWithLeftRoute([])
        try await m.connect(p.id)
        XCTAssertEqual(routeRequests, [])
        XCTAssertEqual(lookups(), [], "no route, no lookup")
        try await m.disconnect(p.id)

        let other = ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")
        let (m2, lookups2) = managerWithLeftRoute([other])
        let left = await m2.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [])
        XCTAssertEqual(routeRequests, [p.id])
        XCTAssertEqual(lookups2(), ["vpn.example.com"])
        XCTAssertFalse(
            m2.activity(p.id).contains { if case .serverRouteLeftBehind = $0.kind { return true } else { return false } },
            "another server's route is not this profile's")
    }

    /// A route to the server that no session record covers (an older PassTunnel's, another program's): left to the
    /// user, the activity says why, and the failure that follows is told as this Mac's, with the route and its command.
    func testARouteNoSessionRecordedExplainsTheFailure() async throws {
        let p = try makeOpenVPN()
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
        XCTAssertEqual(failure.serverRouteLeftBehind, ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord))
        let details = try XCTUnwrap(failure.details)
        XCTAssertTrue(details.contains("PassTunnel could not remove it (\(Self.noRecord))"), details)
        XCTAssertTrue(details.contains(ServerRouteLeftBehind(Self.leftRoute).command), details)

        let json = try XCTUnwrap(try AutomationJSON.object(failure) as? [String: Any])
        let route = try XCTUnwrap(json["server_route_left_behind"] as? [String: Any])
        XCTAssertEqual(route["gateway"] as? String, "192.168.1.1")
        XCTAssertEqual(route["not_removed"] as? String, Self.noRecord)

        let text = try XCTUnwrap(m.failureDetails(p.id)).text(timeZone: TimeZone(identifier: "UTC")!)
        XCTAssertTrue(text.contains("Result: This Mac could not reach out to the server (Can't assign requested address)"), text)

        let kinds = m.activity(p.id).map(\.kind)
        XCTAssertTrue(
            kinds.contains(.serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: Self.noRecord)),
            "\(kinds)")
        XCTAssertEqual(kinds.last, .unreachable(tries: 1, reason: "Can't assign requested address"))
    }

    /// Only a route to an address the tool tried explains the failure (finding 14): the profile's other server's stays out.
    func testOnlyTheTriedAddressesRouteIsAttached() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let second = ServerRoute(address: "203.0.113.11", gateway: "192.168.1.1", interface: "en0")
        let (m, _) = managerWithLeftRoute([second, Self.leftRoute], timing: timing)
        m.resolveServerName = { _ in [IPAddress("203.0.113.11")!, IPAddress("203.0.113.10")!] }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertEqual(m.failures[p.id]?.serverRouteLeftBehind, ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord))

        // A log that names no address it tried says nothing against any of them.
        helper.startLog = "2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertEqual(m.failures[p.id]?.serverRouteLeftBehind?.address, "203.0.113.11")
    }

    /// A helper that does not answer: the route to the server is still reported, and the connect is still tried.
    func testAHelperErrorIsRecordedAndTheTryGoesOn() async throws {
        let p = try makeOpenVPN()
        helper.removeSessionRoutesReply = { _ in .failure("The routing table could not be read.") }
        let (m, _) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertTrue(m.state(p.id).isConnected)
        XCTAssertTrue(
            m.activity(p.id).map(\.kind).contains(
                .serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: Self.noRecord)))
        XCTAssertNil(m.failures[p.id])
    }

    /// A FortiGate's host is an address: no lookup.
    func testAFortiGateAddress() async throws {
        var p = try makeForti()
        p.host = "203.0.113.10"
        try store.save(p)
        let (m, lookups) = managerWithLeftRoute()
        _ = m.state(p.id)
        let left = await m.repairServerRoutes(p)
        XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord)])
        XCTAssertEqual(routeRequests, [p.id])
        XCTAssertEqual(lookups(), [])
    }

    /// What the helper removed of the profile's own ended sessions is in the activity as what it was; nothing is looked
    /// up once no host route is left.
    func testTheProfilesOwnRecordedRoutesAreRecorded() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        removing([network, Self.leftRoute])
        let (m, lookups) = managerWithLeftRoute([Self.leftRoute, network])
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [])
        XCTAssertEqual(lookups(), [], "nothing left to tie to the profile")
        XCTAssertEqual(routeRequests, [p.id])
        XCTAssertEqual(
            m.activity(p.id).map(\.kind),
            [
                .networkRouteRemoved(network: "10.1.0.0/16", gateway: "192.168.1.1", interface: "en0"),
                .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
            ])
    }

    /// The names are looked up within the budget only (finding 3): once the time is up, no more.
    func testTheLookupsStopWhenTheTimeIsUp() async throws {
        let names = LookupLog()
        var calls = 0
        let routes = [Self.leftRoute]
        let found = await ServerHosts.matching(
            routes, hosts: ["a.example.com", "b.example.com", "203.0.113.99"],
            resolve: { name in
                names.append(name)
                return [IPAddress("203.0.113.10")!]
            },
            inTime: {
                calls += 1
                return calls == 1
            })
        XCTAssertEqual(found, routes)
        XCTAssertEqual(names.names, ["a.example.com"])
        let many = (0..<40).map { "host\($0).example.com" }
        let all = LookupLog()
        _ = await ServerHosts.matching(routes, hosts: many, resolve: { all.append($0); return [] })
        XCTAssertEqual(all.names.count, ServerHosts.maxServerHosts)
    }

    /// `diagnose` lists every route that leads nowhere, each host route with the profiles whose server has its address.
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
        XCTAssertEqual(routes.last?["command"] as? String, "sudo /sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1")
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

    /// No manager of the tests ever falls back to the real helper's run directory for a management socket.
    func testTheTestsNeverReachTheRealRunDirectory() {
        XCTAssertEqual(makeManager().helperRunRoot, "/nonexistent/passtunnel-test-run")
        XCTAssertNotEqual(makeManager().helperRunRoot, PT.helperRunRoot)
    }
}
