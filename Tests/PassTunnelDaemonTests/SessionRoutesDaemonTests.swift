import Foundation
import XCTest

@testable import PassTunnelDaemon
@testable import PassTunnelShared

/// passtunneld's side of the routes an OpenVPN session puts around its tunnel (#325, `SessionRoutes`): its hook records
/// OpenVPN's route variables as root, the daemon snapshots the table before the start, and when the session ends the
/// routes it left are removed with `ip route del` naming the gateway and the device; the server it reached becomes one of
/// the profile's servers. The routing table is a fake's; nothing touches the real one.
extension DNSHookTests {
    static let routeEnv = [
        "dev": "tun0", "script_type": "route-up", "route_net_gateway": "198.51.100.1", "route_network_1": "10.1.0.0",
        "route_netmask_1": "255.255.0.0", "route_gateway_1": "198.51.100.1", "trusted_ip": "203.0.113.10", "route_redirect_gateway_ipv4": "1",
        "PATH": "/x"
    ]

    /// OpenVPN 2.7's `--route-up "<hook> routes"`: only the record, no DNS.
    func testTheHookRecordsTheRoutesOnly() throws {
        let session = try hookSession()
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: options(in: session.path), recordOnly: true), 0)
        XCTAssertEqual(
            try String(contentsOfFile: session.path + "/" + SessionRoutes.envName, encoding: .utf8),
            "route_gateway_1=198.51.100.1\nroute_net_gateway=198.51.100.1\nroute_netmask_1=255.255.0.0\nroute_network_1=10.1.0.0\n"
                + "route_redirect_gateway_ipv4=1\ntrusted_ip=203.0.113.10\n")
        XCTAssertEqual(output, [], "nothing said about DNS")
        // Not the session's tool: nothing recorded.
        unlink(session.path + "/" + SessionRoutes.envName)
        var stranger = options(in: session.path)
        stranger.parent = { 1 }
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: stranger, recordOnly: true), 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.envName))
    }

    /// OpenVPN 2.6's `--route-up`: the record, then DNS as before.
    func testTheRouteUpOf26RecordsThem() throws {
        let session = try hookSession()
        _ = run(Self.routeEnv, in: session.path)
        XCTAssertTrue(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.envName))
    }

    /// The Linux hook captures right away, from its own reading of the table (`SessionRoutes.capture`).
    func testTheHookCaptures() throws {
        let session = try hookSession()
        let gateway = KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
        let added = KernelRoute(network: IPNetwork("10.1.0.0/16")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
        XCTAssertTrue(SessionRoutes.writeBefore([gateway], runDir: session.path))
        var options = options(in: session.path)
        options.routes = { [gateway, added] }
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: options, recordOnly: true), 0)
        XCTAssertEqual(
            SessionRoutes.imported(runDir: session.path),
            .captured([SessionRoutes.Route(network: added.network, gateway: added.gateway!, interface: "eth0")]))
    }

    /// The hook fails closed: a table it cannot read captures nothing (the daemon does it within the window), and a
    /// hook that is not the session's tool's writes nothing at all.
    func testTheHookFailsClosed() throws {
        let session = try hookSession()
        let gateway = KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
        XCTAssertTrue(SessionRoutes.writeBefore([gateway], runDir: session.path))
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: options(in: session.path), recordOnly: true), 0)
        XCTAssertTrue(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.envName))
        XCTAssertFalse(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.addedName), "no reading, no capture")
        unlink(session.path + "/" + SessionRoutes.envName)
        var stranger = options(in: session.path)
        stranger.parent = { 1 }
        stranger.routes = { [gateway] }
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: stranger, recordOnly: true), 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.envName))
        XCTAssertFalse(FileManager.default.fileExists(atPath: session.path + "/" + SessionRoutes.addedName))
    }

    func testTheHooksArgument() {
        XCTAssertEqual(HelperCore.routeRecordArgument, "routes")
        XCTAssertTrue(DNSHook.isInvocation(["/run/passtunnel/0/acme/dns-hook", "routes"]))
    }
}

extension OpenConnectDaemonTests {
    func makeRoutesDaemon() throws -> Daemon {
        let system = self.system
        return try makeOpenConnectDaemon { options in options.routeSystem = { _ in system } }
    }

    static let excluded = KernelRoute(network: IPNetwork("10.1.0.0/16")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
    static let serverRoute = KernelRoute(network: IPNetwork("203.0.113.10/32")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
    static let office = KernelRoute(network: IPNetwork("10.20.0.0/16")!, gateway: IPAddress("198.51.100.1"), interface: "eth0")
    static let env =
        "route_gateway_1=198.51.100.1\nroute_gateway_2=198.51.100.1\nroute_net_gateway=198.51.100.1\nroute_netmask_1=255.255.0.0\n"
        + "route_netmask_2=255.255.0.0\nroute_network_1=10.1.0.0\nroute_network_2=10.20.0.0\nroute_redirect_gateway_ipv4=1\n"
        + "trusted_ip=203.0.113.10\n"
    static func route(_ entry: KernelRoute) -> SessionRoutes.Route {
        SessionRoutes.Route(network: entry.network, gateway: entry.gateway!, interface: entry.interface)
    }
    /// On another network now: eth0's address is elsewhere, the old default gateway on no network, a new default
    /// gateway on the new one.
    static let elsewhere = ["eth0": InterfaceState(up: true, networks: [IPNetwork(address: IPAddress("172.30.1.5")!, prefixLength: 24)!])]
    func moveElsewhere() {
        system.table.removeAll { $0.network.prefixLength == 0 }
        system.table.append(KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("172.30.1.1"), interface: "eth0"))
        system.states = Self.elsewhere
    }

    /// An OpenVPN session that is stopped (OpenVPN would remove its routes; this one is a script that does not, as a
    /// killed one): the daemon snapshots the table before the start, the hook's capture (done here as the hook does it)
    /// is recorded at the end, and nothing is ever removed on Linux: a request answers every recorded route as kept,
    /// also once the computer is on another network.
    func testAStoppedSessionsRoutesAreRecordedNotRemoved() throws {
        system.table.append(Self.office)
        let daemon = try makeRoutesDaemon()
        let runDir = PT.sessionDir(uid: me, profileID: "acme", runRoot: runRoot)
        let started = try response(daemon.socketPath, .startOpenVPN(start()))
        XCTAssertTrue(started.ok, started.error ?? "")
        XCTAssertEqual(
            try String(contentsOfFile: runDir + "/" + SessionRoutes.beforeName, encoding: .utf8),
            "gateway 198.51.100.1 eth0\n10.20.0.0/16 198.51.100.1 eth0\nend\n", "the snapshot: the default gateway, then the routes through one")
        system.table += [Self.excluded, Self.serverRoute]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
        let table = system.table
        let recorded = [Self.route(Self.excluded), Self.route(Self.serverRoute)]
        XCTAssertEqual(SessionRoutes.capture(runDir: runDir, envSeen: SessionRoutes.bootClock(), routes: { table }, states: { nil }), .captured(recorded))

        XCTAssertTrue(try response(daemon.socketPath, .stop(profileID: "acme")).ok)
        XCTAssertTrue(eventually { (try? self.response(daemon.socketPath, .status).running) == [:] })
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), recorded, "imported at the end")
        moveElsewhere()
        let reply = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme", timeout: 3))
        XCTAssertTrue(reply.ok, reply.error ?? "")
        XCTAssertNil(reply.removedRoutes)
        XCTAssertEqual(reply.keptRoutes?.map(\.reason), [KeptRoute.Reason.notSupportedHere, KeptRoute.Reason.notSupportedHere])
        XCTAssertEqual(system.log.filter { $0.contains("route del") }, [], "Linux removes no route")
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), recorded)
    }

    /// Without the hook's capture nothing is recorded: the daemon never captures itself.
    func testNoCaptureNoRecord() throws {
        let daemon = try makeRoutesDaemon()
        let runDir = PT.sessionDir(uid: me, profileID: "acme", runRoot: runRoot)
        XCTAssertTrue(try response(daemon.socketPath, .startOpenVPN(start())).ok)
        system.table += [Self.excluded]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
        usleep(700_000)
        XCTAssertTrue(try response(daemon.socketPath, .stop(profileID: "acme")).ok)
        XCTAssertTrue(eventually { (try? self.response(daemon.socketPath, .status).running) == [:] })
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
    }

    /// The request needs what a start needs; it touches only the caller's own records; the note that routes went
    /// unrecorded is in every reply, with its token, until a request acknowledges that token.
    func testTheRequestOverTheSocket() throws {
        let daemon = try makeRoutesDaemon()
        try SessionRoutes.setLedger([Self.route(Self.excluded)], runRoot: runRoot, uid: me, profileID: "acme")
        try SessionRoutes.setLedger([Self.route(Self.serverRoute)], runRoot: runRoot, uid: me + 1, profileID: "acme")
        SessionRoutes.markNotRecorded(runRoot: runRoot, uid: me)
        let token = try XCTUnwrap(SessionRoutes.notRecorded(runRoot: runRoot, uid: me))
        let first = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme", timeout: 3))
        XCTAssertEqual(first.keptRoutes?.map(\.route.place), [Self.route(Self.excluded).serverRoute.place], "only the caller's")
        XCTAssertEqual(first.routesNotRecorded, token)
        XCTAssertEqual(try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme", timeout: 3)).routesNotRecorded, token)
        let acknowledged = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme", timeout: 3, acknowledged: token))
        XCTAssertNil(acknowledged.routesNotRecorded)
        caller.uid = stranger
        XCTAssertFalse(try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme", timeout: 3)).ok)
    }

    /// The records outlive a restart of the daemon, and the capture a session of the earlier instance left is recorded
    /// then, as it was captured: a route that appeared later is not the session's.
    func testTheRouteLedgerOutlivesARestart() throws {
        let route = Self.route(Self.excluded)
        try SessionRoutes.setLedger([route], runRoot: runRoot, uid: me, profileID: "acme")
        let session = try HelperCore(runRoot: runRoot).makeRunDir(profileID: "beta", uid: me)
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: session.path))
        try HelperCore.writeNewFile(session.path + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
        system.table += [Self.serverRoute]
        let fixed = SessionRoutes.capture(
            runDir: session.path, envSeen: SessionRoutes.bootClock(), routes: { self.system.table }, states: { nil })
        XCTAssertEqual(fixed, .captured([Self.route(Self.serverRoute)]))
        system.table += [Self.excluded]  // appears after the capture
        _ = try makeRoutesDaemon()
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [route])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "beta"), [Self.route(Self.serverRoute)])
    }


}
