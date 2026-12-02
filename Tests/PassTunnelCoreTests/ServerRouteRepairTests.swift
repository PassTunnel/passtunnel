import Foundation
import XCTest

@testable import PassTunnelCore
@testable import PassTunnelKit
@testable import PassTunnelShared

/// Before each try, when the routing table holds a route known to lead nowhere, the client asks the helper once to remove
/// those of the user's records (#325, `ConnectionManager.repairServerRoutes`) and records what it removed; a host route
/// to the profile's server that is still there is reported with what the helper said of it, and a failure that follows
/// names it only when the connection to that very address failed on this computer. The routing table, the name lookups
/// and the budget's clock are fixtures (`leftBehindRoutes`, `resolveServerName`, `routeRepairClock`), the helper the fake.
extension ConnectionManagerTests {
    nonisolated static let leftRoute = ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
    static let localLog =
        "2026-11-30 09:41:00 Attempting to establish TCP connection with [AF_INET]203.0.113.10:1194\n"
        + "2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.10:1194 failed: Can't assign requested address\n"
    /// Why a route to the profile's server that no record covers stays.
    static let noRecord = "no record shows that a PassTunnel session added it, so PassTunnel leaves it to you"

    var routeRequests: [String] {
        helper.requests.compactMap { if case .removeSessionRoutes(let id, _, _) = $0 { return id } else { return nil } }
    }

    /// The routing table of the fixtures: what the helper removes is gone from it.
    final class Table: @unchecked Sendable {
        private let lock = NSLock()
        private var _routes: [ServerRoute]
        init(_ routes: [ServerRoute]) { _routes = routes }
        var routes: [ServerRoute] {
            get { lock.lock(); defer { lock.unlock() }; return _routes }
            set { lock.lock(); _routes = newValue; lock.unlock() }
        }
    }

    func managerWithLeftRoute(_ routes: [ServerRoute]? = nil, timing: ConnectionManager.Timing = .init())
        -> (ConnectionManager, lookups: () -> [String], table: Table)
    {
        let m = makeManager(timing: timing)
        m.removesRoutes = true  // the Mac's way, also where the tests run on Linux
        let table = Table(routes ?? [Self.leftRoute])
        m.leftBehindRoutes = { _ in table.routes }
        let lookups = LookupLog()
        m.resolveServerName = { name, _ in
            lookups.append(name)
            return name == "vpn.example.com" ? [IPAddress("203.0.113.10")!] : []
        }
        return (m, { lookups.names }, table)
    }

    /// The helper removes `routes` (from `table`) and keeps `kept`.
    func reply(
        removing routes: [ServerRoute], from table: Table? = nil, kept: [KeptRoute] = [], notRecorded: String? = nil, omitted: Int? = nil
    ) {
        helper.removeSessionRoutesReply = { _ in
            table?.routes.removeAll { routes.contains($0) }
            var response = HelperResponse.success()
            if !routes.isEmpty { response.removedRoutes = routes }
            if !kept.isEmpty { response.keptRoutes = kept }
            response.routesNotRecorded = notRecorded
            response.routesOmitted = omitted
            return response
        }
    }

    final class LookupLog: @unchecked Sendable {
        private let lock = NSLock()
        private var _names: [String] = []
        var names: [String] { lock.lock(); defer { lock.unlock() }; return _names }
        func append(_ name: String) { lock.lock(); _names.append(name); lock.unlock() }
    }

    /// The route of the issue, which a recorded session added, goes before the start; the activity says so after
    /// `connecting`, the table is read again and nothing is left to report or look up, and the connect goes on.
    func testARouteLeftBehindIsRemovedBeforeTheTry() async throws {
        let p = try makeOpenVPN()
        let (m, lookups, table) = managerWithLeftRoute()
        reply(removing: [Self.leftRoute], from: table)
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
        if case .removeSessionRoutes(_, let timeout, _) = requests[0] {
            XCTAssertLessThanOrEqual(timeout, ConnectionManager.routeRepairBudget, "the helper gets the time left, no more")
        } else {
            XCTFail("the routes go before the start: \(requests)")
        }
        let kinds = m.activity(p.id).map(\.kind)
        let connecting = try XCTUnwrap(kinds.firstIndex { if case .connecting = $0 { return true } else { return false } })
        let removed = try XCTUnwrap(kinds.firstIndex(of: .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")))
        XCTAssertLessThan(connecting, removed)
        XCTAssertFalse(kinds.contains { if case .serverRouteLeftBehind = $0 { return true } else { return false } })
        XCTAssertTrue(m.state(p.id).isConnected)
    }

    /// Without a route that leads nowhere nothing is asked or looked up; a route to another server is not this profile's.
    func testNothingIsAskedWithoutARouteThatLeadsNowhere() async throws {
        let p = try makeOpenVPN()
        let (m, lookups, _) = managerWithLeftRoute([])
        try await m.connect(p.id)
        XCTAssertEqual(routeRequests, [])
        XCTAssertEqual(lookups(), [], "no route, no lookup")
        try await m.disconnect(p.id)

        let other = ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")
        let (m2, lookups2, _) = managerWithLeftRoute([other])
        let left = await m2.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [])
        XCTAssertEqual(routeRequests, [p.id], "the request covers the user's records, whatever the route")
        XCTAssertEqual(lookups2(), ["vpn.example.com"])
        XCTAssertFalse(
            m2.activity(p.id).contains { if case .serverRouteLeftBehind = $0.kind { return true } else { return false } },
            "another server's route is not this profile's")
    }

    /// A route to the server that no record covers (an older PassTunnel's, another program's): left to the user, the
    /// activity says why, and the failure whose connection to that address failed on this Mac names it with its command.
    func testARouteNoSessionRecordedExplainsTheFailure() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, _) = managerWithLeftRoute(timing: timing)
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
        #if os(Linux)
        XCTAssertTrue(details.contains("PassTunnel does not remove routes on this computer."), details)
        #else
        XCTAssertTrue(details.contains("PassTunnel did not remove it (\(Self.noRecord))"), details)
        #endif
        XCTAssertTrue(details.contains(try XCTUnwrap(ServerRouteLeftBehind(Self.leftRoute).command)), details)

        let json = try XCTUnwrap(try AutomationJSON.object(failure) as? [String: Any])
        let route = try XCTUnwrap(json["server_route_left_behind"] as? [String: Any])
        XCTAssertEqual(route["gateway"] as? String, "192.168.1.1")
        XCTAssertEqual(route["prefix_length"] as? Int, 32)
        XCTAssertEqual(route["not_removed"] as? String, Self.noRecord)
        XCTAssertEqual(route["command"] as? String, ServerRouteTests.command)

        let text = try XCTUnwrap(m.failureDetails(p.id)).text(timeZone: TimeZone(identifier: "UTC")!)
        XCTAssertTrue(
            text.contains("Result: \(ServerRouteTests.ThisMachine) could not reach out to the server (Can't assign requested address)"), text)

        let kinds = m.activity(p.id).map(\.kind)
        XCTAssertTrue(
            kinds.contains(.serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: Self.noRecord)),
            "\(kinds)")
        XCTAssertEqual(kinds.last, .unreachable(tries: 1, reason: "Can't assign requested address"))
    }

    /// Only the route to the address whose connection failed on this computer explains the failure: not another server
    /// of the profile, not when the log names no such address, not for a reason that is not local.
    func testOnlyTheAddressThatFailedLocallyGetsTheRoute() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let second = ServerRoute(address: "203.0.113.11", gateway: "192.168.1.1", interface: "en0")
        let (m, _, _) = managerWithLeftRoute([second, Self.leftRoute], timing: timing)
        m.resolveServerName = { _, _ in [IPAddress("203.0.113.11")!, IPAddress("203.0.113.10")!] }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertEqual(m.failures[p.id]?.serverRouteLeftBehind, ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord))

        helper.startLog = "2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind, "the log names no address")

        helper.startLog = "2026-11-30 09:41:00 TCP: connect to [AF_INET]203.0.113.10:1194 failed: Network is unreachable\n"
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind, "not a local error")
    }

    /// The connect's own time runs out on a UDP packet that could not leave this computer: the failure gives that reason
    /// and is local; its kind is the timeout's as before, and without such a line the reason is the time.
    func testATimeoutOverALocalErrorIsLocal() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let m = makeManager(timing: timing)
        let attempt = "2026-11-30 09:41:00 UDPv4 link remote: [AF_INET]203.0.113.10:1194\n"
        helper.startLog = attempt + "2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .unreachable)
        XCTAssertEqual(failure.reason, "Can't assign requested address")
        XCTAssertTrue(failure.isLocal)

        helper.startLog = attempt
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertEqual(m.failures[p.id]?.kind, .unreachable)
        XCTAssertEqual(m.failures[p.id]?.reason, "no answer within 2 seconds")
        XCTAssertEqual(m.failures[p.id]?.isLocal, false)
    }

    /// A local error of an earlier try (one server) and then a later try (another) that the time ran out on: that try's
    /// outcome is unknown, so the failure is the time's, not local, and names no route.
    func testATimeoutOnALaterTryIsNotAnEarlierTrysLocalError() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, _) = managerWithLeftRoute(timing: timing)
        let log =
            "2026-11-30 09:41:00 UDPv4 link remote: [AF_INET]203.0.113.10:1194\n"
            + "2026-11-30 09:41:00 write UDPv4 []: Can't assign requested address (fd=5,code=49)\n"
            + "2026-11-30 09:41:01 UDPv4 link remote: [AF_INET]203.0.113.11:1194\n"
        XCTAssertNil(VPNLog.localReason(log, finalTryOnly: true))
        helper.startLog = log
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertEqual(failure.kind, .unreachable)
        XCTAssertEqual(failure.reason, "no answer within 2 seconds")
        XCTAssertFalse(failure.isLocal)
        XCTAssertNil(failure.serverRouteLeftBehind)
    }

    /// What the helper says of a route it kept is what the activity and the failure say; no answer is said as such.
    func testTheHelpersDispositionIsTold() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        for (reason, text) in [
            (KeptRoute.Reason.notDead, "PassTunnel’s record has it, but whether it leads nowhere could not be established"),
            (KeptRoute.Reason.ambiguous, "more than one route leads there, so PassTunnel leaves them to you"),
            (KeptRoute.Reason.notSupportedHere, "PassTunnel does not remove routes on this computer"),
            (KeptRoute.Reason.failed, "removing it failed")
        ] {
            reply(removing: [], kept: [KeptRoute(route: Self.leftRoute, reason: reason)])
            let left = await m.repairServerRoutes(try store.get(p.id))
            XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: text)], reason)
        }
        helper.removeSessionRoutesReply = { _ in .failure("The request waited too long.") }
        let unanswered = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(unanswered, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.turnedDown)])
        XCTAssertTrue(
            m.activity(p.id).map(\.kind).contains(
                .serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: Self.turnedDown)))
    }

    static let turnedDown = "PassTunnel’s helper turned the request down"

    /// Why the helper gave no answer is told apart: the time ran out, it could not be asked (not installed, another
    /// version, a reply that could not be read), or it answered and turned the request down.
    func testTheHelpersSilenceIsToldApart() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        helper.removeSessionRoutesReply = { _ in .failure("The request waited too long.") }
        let cases: [(Error?, String)] = [
            (HelperClientError.timeout(1), "PassTunnel’s helper did not answer in time"),
            (HelperClientError.versionMismatch(helper: 5, app: 6), "PassTunnel’s helper could not be asked"),
            (HelperClientError.notInstalled, "PassTunnel’s helper could not be asked"),
            (HelperClientError.badResponse, "PassTunnel’s helper could not be asked"),
            (nil, Self.turnedDown)
        ]
        for (error, text) in cases {
            helper.removeSessionRoutesError = error
            let left = await m.repairServerRoutes(try store.get(p.id))
            XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: text)], "\(String(describing: error))")
        }
        XCTAssertEqual(routeRequests.count, cases.count, "one request each time")
    }

    /// A disconnect from another process (here a second manager, as `passtunnel disconnect` or the MCP server) while the
    /// try waits for the routes: its stop finds nothing running yet and succeeds, and this try then starts nothing, as a
    /// stop during a connect does.
    func testAStopElsewhereDuringTheWaitStartsNothing() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        let other = makeManager()
        var readings = 0
        m.leftBehindRoutes = { _ in
            readings += 1
            if readings == 2 { _ = try? await other.disconnect(p.id) }
            return [Self.leftRoute]
        }
        do {
            try await m.connect(p.id)
            XCTFail("connected")
        } catch {
            XCTAssertEqual(error as? PTError, .connectCancelled)
        }
        XCTAssertFalse(helper.requests.contains { if case .startOpenVPN = $0 { return true } else { return false } }, "no start request")
        XCTAssertEqual(m.state(p.id), .disconnected)
        // The next connect of this process is not held back by that stop.
        m.leftBehindRoutes = { _ in [] }
        try await m.connect(p.id)
        XCTAssertTrue(m.state(p.id).isConnected)
    }

    /// A helper that answers late: the try waits no longer than its budget, whatever the helper client does, and says the
    /// helper did not answer in time.
    func testALateReplyHoldsNothingUp() async throws {
        var p = try makeForti()
        p.host = "203.0.113.10"  // an address: nothing to look up once the budget is spent
        try store.save(p)
        let (m, _, _) = managerWithLeftRoute()
        _ = m.state(p.id)
        helper.removeSessionRoutesDelay = 10
        let start = Date()
        let left = await m.repairServerRoutes(p)
        XCTAssertLessThan(Date().timeIntervalSince(start), ConnectionManager.routeRepairBudget + 1)
        XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: "PassTunnel’s helper did not answer in time")])
    }

    /// The budget is absolute across the whole preflight: a lookup that ignores its own time limit (or anything else
    /// that takes longer) does not hold the try up past it, and nothing found later is reported for it.
    func testTheBudgetHoldsWhateverTakesLonger() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        m.resolveServerName = { _, _ in
            try? await Task.sleep(nanoseconds: 8_000_000_000)
            return [IPAddress("203.0.113.10")!]
        }
        let start = Date()
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertLessThan(Date().timeIntervalSince(start), ConnectionManager.routeRepairBudget + 0.7)
        XCTAssertEqual(left, [])
        XCTAssertFalse(
            m.activity(p.id).contains { if case .serverRouteLeftBehind = $0.kind { return true } else { return false } },
            "nothing said past the budget")
    }

    /// The route events are ordinary activity events, written once the preflight has returned: in the order found, after
    /// `connecting` and before `sending`, with nothing else between them.
    func testRouteEventsComeInOrderBeforeTheTry() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, _, table) = managerWithLeftRoute([network, Self.leftRoute])
        reply(removing: [network, Self.leftRoute], from: table, notRecorded: "c3")
        try await m.connect(p.id)
        let kinds = ActivityLog(url: store.activityURL(p.id)).read().map(\.kind)
        let connecting = try XCTUnwrap(kinds.firstIndex { if case .connecting = $0 { return true } else { return false } })
        let sending = try XCTUnwrap(kinds.firstIndex { if case .sending = $0 { return true } else { return false } })
        XCTAssertEqual(
            Array(kinds[(connecting + 1)..<sending]),
            [
                .routesNotRecorded, .networkRouteRemoved(network: "10.1.0.0/16", gateway: "192.168.1.1", interface: "en0"),
                .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
            ])
        XCTAssertEqual(RoutesNotRecordedNote.read(p.id, store: store), "c3", "kept once its event is in the activity")
    }

    /// A preflight records at most `maxRouteEvents`; one more event counts the rest. The note that routes went unrecorded
    /// is never the one left out.
    func testRouteEventsAreCapped() async throws {
        let p = try makeOpenVPN()
        let networks = (1...10).map { ServerRoute(address: "10.\($0).0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16) }
        let (m, _, table) = managerWithLeftRoute(networks + [Self.leftRoute])
        reply(removing: networks + [Self.leftRoute], from: table, notRecorded: "d4")
        _ = await m.repairServerRoutes(try store.get(p.id))
        let kinds = ActivityLog(url: store.activityURL(p.id)).read().map(\.kind)
        XCTAssertEqual(kinds.count, ConnectionManager.maxRouteEvents + 1, "\(kinds)")
        XCTAssertEqual(kinds.first, .routesNotRecorded)
        XCTAssertEqual(
            Array(kinds[1..<ConnectionManager.maxRouteEvents]),
            networks.prefix(ConnectionManager.maxRouteEvents - 1).map {
                .networkRouteRemoved(network: "\($0.address)/16", gateway: "192.168.1.1", interface: "en0")
            })
        // 12 found (the note, 10 networks, the server route), 8 recorded.
        XCTAssertEqual(kinds.last, .routeEventsOmitted(count: 4))
    }

    /// A reply handled once the budget is over (on its monotonic clock), before the race has gone on: none of it is
    /// recorded, the note and its token included.
    func testAReplyPastTheBudgetAddsNothing() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, _, table) = managerWithLeftRoute([network, Self.leftRoute])
        var now: TimeInterval = 0
        m.routeRepairClock = { now }
        helper.removeSessionRoutesReply = { _ in
            now += ConnectionManager.routeRepairBudget  // the deadline passes while the reply is on its way
            table.routes = []
            var response = HelperResponse.success()
            response.removedRoutes = [network, Self.leftRoute]
            response.routesNotRecorded = "f6"
            return response
        }
        _ = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(ActivityLog(url: store.activityURL(p.id)).read().map(\.kind), [])
        XCTAssertNil(RoutesNotRecordedNote.read(p.id, store: store))
    }

    /// The note's token is kept only once its event is in the activity: an activity that cannot be written leaves the
    /// note unacknowledged, so the next request says it again.
    func testTheNoteIsNotKeptWhenItsEventIsNotWritten() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, _, table) = managerWithLeftRoute([network])
        try FileManager.default.createDirectory(at: store.activityURL(p.id), withIntermediateDirectories: true)
        reply(removing: [], notRecorded: "e5")
        _ = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertNil(RoutesNotRecordedNote.read(p.id, store: store))
        table.routes = [network]
        _ = await m.repairServerRoutes(try store.get(p.id))
        let acknowledgements = helper.requests.compactMap {
            if case .removeSessionRoutes(_, _, let ack) = $0 { return ack ?? "-" } else { return nil }
        }
        XCTAssertEqual(acknowledgements, ["-", "-"])
    }

    /// DNS gives nothing (the remembered address tried), and the route to the server is replaced after the reading before
    /// the try: the failure does not name the replacement, which is not the route that was there.
    func testAReplacementIsNotTheRouteThatWasThere() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, table) = managerWithLeftRoute(timing: timing)
        m.resolveServerName = { _, _ in [] }
        helper.onStart = { _ in
            var replaced = Self.leftRoute
            replaced.hostEntry = true
            table.routes = [replaced]
        }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind)
        XCTAssertTrue(m.failures[p.id]?.isLocal == true)
    }

    /// The profile's last known address is one of its servers, whatever DNS says now: a route to it is reported.
    func testTheLastKnownAddressCounts() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        m.resolveServerName = { _, _ in [] }  // no name resolves here
        let byName = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(byName, [])
        let known = await m.repairServerRoutes(try store.get(p.id), knownAddress: "203.0.113.10")
        XCTAssertEqual(known, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord)])
        let notAnAddress = await m.repairServerRoutes(try store.get(p.id), knownAddress: "vpn.example.com")
        XCTAssertEqual(notAnAddress, [])
    }

    /// The numeric address the tool failed on decides, not what DNS said before the try: with no name resolving (the
    /// remembered address tried), the route to that very address explains the failure, from the table as it is then.
    func testTheFailedAddressIsMatchedWithoutDNS() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, _) = managerWithLeftRoute(timing: timing)
        m.resolveServerName = { _, _ in [] }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        let failure = try XCTUnwrap(m.failures[p.id])
        XCTAssertTrue(failure.isLocal)
        XCTAssertEqual(failure.serverRouteLeftBehind, ServerRouteLeftBehind(Self.leftRoute))
        XCTAssertNotNil(failure.serverRouteLeftBehind?.command)
    }

    /// A route no command can name (Linux: rules besides the kernel's defaults, a multipath route elsewhere) still
    /// explains the failure, without a command; one with another route to that address does not.
    /// A route that appears only after the reading before the try (another program put it there meanwhile) is never named
    /// as the failure's cause, also when the connection to its very address failed on this computer; `diagnose` lists it.
    func testARouteFirstSeenAtTheFailureIsNotItsCause() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, table) = managerWithLeftRoute([], timing: timing)
        helper.onStart = { _ in table.routes = [Self.leftRoute] }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind)
        XCTAssertTrue(m.failures[p.id]?.isLocal == true)
        let shown = await m.leftBehindRoutes(1)
        XCTAssertEqual(shown, [Self.leftRoute], "diagnose's reading shows it")
    }

    func testARouteWithoutACommandStillExplainsTheFailure() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        var noCommand = Self.leftRoute
        noCommand.noCommand = true
        let (m, _, table) = managerWithLeftRoute([noCommand], timing: timing)
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        let named = try XCTUnwrap(m.failures[p.id]?.serverRouteLeftBehind)
        XCTAssertEqual(named.route, Self.leftRoute)
        XCTAssertNil(named.command)
        var competing = Self.leftRoute
        competing.ambiguous = true
        table.routes = [competing]
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind, "another route leads there too")
        XCTAssertTrue(m.failures[p.id]?.isLocal == true)
    }

    /// A reply that leaves routes out says nothing of those: a route it does not name is "not said", not "no record".
    /// Without time to read the table again, what the helper said it removed is not reported as left.
    func testOmittedAndRemovedRoutesAreToldAsSuch() async throws {
        let p = try makeOpenVPN()
        let (m, _, table) = managerWithLeftRoute()
        reply(removing: [], omitted: 3)
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: "PassTunnel’s helper did not say what it did with it")])
        var now: TimeInterval = 0
        m.routeRepairClock = { now }
        helper.removeSessionRoutesReply = { _ in
            now += ConnectionManager.routeRepairBudget  // the helper took the whole budget
            var response = HelperResponse.success()
            response.removedRoutes = [Self.leftRoute]
            return response
        }
        table.routes = [Self.leftRoute]
        let afterRemoval = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(afterRemoval, [], "removed, so not left")
    }

    /// A failure names a route only as the table holds it then, by its full identity: a replacement with another metric
    /// or kind of entry is not the route the helper spoke of.
    func testTheFailureMatchesTheFullIdentity() async throws {
        let p = try makeOpenVPN()
        helper.openVPNStateLine = nil
        helper.startLog = Self.localLog
        var timing = ConnectionManager.Timing()
        timing.openVPNTimeout = 2
        let (m, _, table) = managerWithLeftRoute(timing: timing)
        // Replaced after the repair read it (while the names are looked up), before the failure.
        m.resolveServerName = { _, _ in
            var replaced = Self.leftRoute
            replaced.hostEntry = true
            table.routes = [replaced]
            return [IPAddress("203.0.113.10")!]
        }
        do { try await m.connect(p.id); XCTFail("connected") } catch {}
        XCTAssertNil(m.failures[p.id]?.serverRouteLeftBehind)
        XCTAssertTrue(m.failures[p.id]?.isLocal == true)
    }

    /// Linux: nothing is asked; a route to the server is reported as one PassTunnel does not remove there.
    func testLinuxAsksNothing() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        m.removesRoutes = false
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(routeRequests, [])
        XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: "PassTunnel does not remove routes on this computer")])
    }

    /// A helper that does not answer: the route to the server is still reported, and the connect is still tried.
    func testAHelperErrorIsRecordedAndTheTryGoesOn() async throws {
        let p = try makeOpenVPN()
        helper.removeSessionRoutesReply = { _ in .failure("The routing table could not be read.") }
        let (m, _, _) = managerWithLeftRoute()
        try await m.connect(p.id)
        XCTAssertTrue(m.state(p.id).isConnected)
        XCTAssertTrue(
            m.activity(p.id).map(\.kind).contains(
                .serverRouteLeftBehind(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0", reason: Self.turnedDown)))
        // A helper that throws: the same, the try goes on.
        helper.removeSessionRoutesError = HelperClientError.timeout(1)
        try await m.disconnect(p.id)
        try await m.connect(p.id)
        XCTAssertTrue(m.state(p.id).isConnected)
        XCTAssertNil(m.failures[p.id])
    }

    /// A FortiGate's host is an address: no lookup.
    func testAFortiGateAddress() async throws {
        var p = try makeForti()
        p.host = "203.0.113.10"
        try store.save(p)
        let (m, lookups, _) = managerWithLeftRoute()
        _ = m.state(p.id)
        let left = await m.repairServerRoutes(p)
        XCTAssertEqual(left, [ServerRouteLeftBehind(Self.leftRoute, notRemoved: Self.noRecord)])
        XCTAssertEqual(routeRequests, [p.id])
        XCTAssertEqual(lookups(), [])
    }

    /// What the helper removed of the user's records is in the activity as what it was; that some went unrecorded too.
    func testWhatTheHelperRemovedIsRecorded() async throws {
        let p = try makeOpenVPN()
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, lookups, table) = managerWithLeftRoute([Self.leftRoute, network])
        reply(removing: [network, Self.leftRoute], from: table, notRecorded: "a1")
        let left = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(left, [])
        XCTAssertEqual(lookups(), [], "nothing left to tie to the profile")
        XCTAssertEqual(routeRequests, [p.id])
        XCTAssertEqual(
            m.activity(p.id).map(\.kind),
            [
                .routesNotRecorded, .networkRouteRemoved(network: "10.1.0.0/16", gateway: "192.168.1.1", interface: "en0"),
                .serverRouteRemoved(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
            ])
        // The note's token is beside the profile, never in the activity's JSON.
        XCTAssertEqual(RoutesNotRecordedNote.read(p.id, store: store), "a1")
        XCTAssertFalse(String(decoding: try ActivityLog.encoder().encode(XCTUnwrap(m.activity(p.id).last)), as: UTF8.self).contains("a1"))
        // Said once in the activity, also by another process (a new manager reads the same note): the next requests
        // acknowledge that note; a newer one is said again.
        reply(removing: [], notRecorded: "a1")
        table.routes = [network]
        let (other, _, otherTable) = managerWithLeftRoute([network])
        _ = await other.repairServerRoutes(try store.get(p.id))
        reply(removing: [], notRecorded: "b2")
        otherTable.routes = [network]
        _ = await other.repairServerRoutes(try store.get(p.id))
        let acknowledgements = helper.requests.compactMap {
            if case .removeSessionRoutes(_, _, let ack) = $0 { return ack ?? "-" } else { return nil }
        }
        XCTAssertEqual(acknowledgements, ["-", "a1", "a1"])
        XCTAssertEqual(
            m.activity(p.id).filter { if case .routesNotRecorded = $0.kind { return true } else { return false } }.map(\.kind),
            [.routesNotRecorded, .routesNotRecorded])
        XCTAssertEqual(RoutesNotRecordedNote.read(p.id, store: store), "b2")
    }

    /// One budget from before the table is read: the helper gets what is left less the reserve for reporting
    /// (`routeReportReserve`), and each lookup at most what is left then; none is started with less than the floor, and no
    /// request either.
    func testOneBudgetForEverything() async throws {
        let p = try makeOpenVPN()
        let (m, _, _) = managerWithLeftRoute()
        var now: TimeInterval = 100
        m.routeRepairClock = { now }
        helper.removeSessionRoutesReply = { _ in .success() }
        let lookups = LookupLog()
        var given: [TimeInterval] = []
        m.resolveServerName = { name, timeout in
            lookups.append(name)
            given.append(timeout)
            now += 1.2  // each lookup takes its time
            return []
        }
        _ = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(given, [3])
        if case .removeSessionRoutes(_, let timeout, _) = helper.requests.last {
            XCTAssertEqual(timeout, ConnectionManager.routeRepairBudget - ConnectionManager.routeReportReserve, accuracy: 0.001)
        } else {
            XCTFail()
        }

        // Several names: each gets the time left; the last one never runs past the budget.
        now = 0
        var clock: TimeInterval = 0
        var timeouts: [TimeInterval] = []
        let found = await ServerHosts.matching(
            [Self.leftRoute], hosts: ["a.example.com", "b.example.com", "c.example.com", "d.example.com"],
            resolve: { _, timeout in
                timeouts.append(timeout)
                clock += 1.2
                return []
            }, remaining: { 3 - clock })
        XCTAssertEqual(found, [])
        XCTAssertEqual(timeouts.count, 3)
        XCTAssertEqual(timeouts[0], 3, accuracy: 0.001)
        XCTAssertEqual(timeouts[1], 1.8, accuracy: 0.001)
        XCTAssertEqual(timeouts[2], 0.6, accuracy: 0.001)

        // No time left before the request: nothing is asked.
        let before = helper.requests.count
        m.routeRepairClock = { now }
        m.leftBehindRoutes = { _ in
            now += 5  // the table took the budget
            return [Self.leftRoute]
        }
        _ = await m.repairServerRoutes(try store.get(p.id))
        XCTAssertEqual(helper.requests.count, before)
        let many = (0..<40).map { "host\($0).example.com" }
        let all = LookupLog()
        _ = await ServerHosts.matching(
            [Self.leftRoute], hosts: many,
            resolve: { name, _ in
                all.append(name); return []
            })
        XCTAssertEqual(all.names.count, ServerHosts.maxServerHosts)
    }

    /// `diagnose` lists every route that leads nowhere, each host route with the profiles whose server has its address.
    func testDiagnoseReportsTheRoutes() async throws {
        let p = try makeOpenVPN()
        let other = ServerRoute(address: "198.51.100.7", gateway: "192.168.1.1", interface: "en0")
        let network = ServerRoute(address: "10.1.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16)
        let (m, lookups, _) = managerWithLeftRoute([Self.leftRoute, other, network])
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
        XCTAssertTrue(sentence.contains(": " + (routes.last?["command"] as? String ?? "")), sentence)
        #if os(macOS)
        // The Mac's `route delete` does not choose by the router it names: disconnect first, the sentence says.
        XCTAssertTrue(sentence.hasSuffix(ServerRouteLeftBehind.disconnectFirst), sentence)
        #endif
        XCTAssertTrue(
            ServerRouteLeftBehind(other, profiles: []).sentence.hasPrefix("A route to 198.51.100.7/32 through"), "no profile's server")

        m.leftBehindRoutes = { _ in nil }
        let unreadable = await service.diagnose()
        XCTAssertNil(unreadable.routesLeftBehind)
        // A route no command can name (Linux's table-wide gate): reported, without a command.
        var noCommand = Self.leftRoute
        noCommand.noCommand = true
        m.leftBehindRoutes = { _ in [noCommand] }
        let gatedReport = await service.diagnose()
        let gated = try XCTUnwrap(try AutomationJSON.object(gatedReport) as? [String: Any])
        let gatedRoutes = try XCTUnwrap(gated["routes_left_behind"] as? [[String: Any]])
        XCTAssertEqual(gatedRoutes.map { $0["address"] as? String }, ["203.0.113.10"])
        XCTAssertNil(gatedRoutes.first?["command"])
    }

    /// No manager of the tests ever falls back to the real helper's run directory for a management socket.
    func testTheTestsNeverReachTheRealRunDirectory() {
        XCTAssertEqual(makeManager().helperRunRoot, "/nonexistent/passtunnel-test-run")
        XCTAssertNotEqual(makeManager().helperRunRoot, PT.helperRunRoot)
    }
}
