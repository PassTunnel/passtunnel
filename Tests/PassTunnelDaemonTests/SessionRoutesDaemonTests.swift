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
        "route_netmask_1": "255.255.0.0", "route_gateway_1": "198.51.100.1", "trusted_ip": "203.0.113.10", "PATH": "/x"
    ]

    /// OpenVPN 2.7's `--route-up "<hook> routes"`: only the record, no DNS.
    func testTheHookRecordsTheRoutesOnly() throws {
        let session = try hookSession()
        XCTAssertEqual(DNSHook.run(environment: Self.routeEnv, options: options(in: session.path), recordOnly: true), 0)
        XCTAssertEqual(
            try String(contentsOfFile: session.path + "/" + SessionRoutes.envName, encoding: .utf8),
            "route_gateway_1=198.51.100.1\nroute_net_gateway=198.51.100.1\nroute_netmask_1=255.255.0.0\nroute_network_1=10.1.0.0\n"
                + "trusted_ip=203.0.113.10\n")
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
        + "route_netmask_2=255.255.0.0\nroute_network_1=10.1.0.0\nroute_network_2=10.20.0.0\ntrusted_ip=203.0.113.10\n"
    static func route(_ entry: KernelRoute) -> SessionRoutes.Route {
        SessionRoutes.Route(network: entry.network, gateway: entry.gateway!, interface: entry.interface)
    }

    /// An OpenVPN session that is stopped (OpenVPN would remove its routes; this one is a script that does not, as a
    /// killed one): the daemon saw it add them (declared, absent before, present at up), and they go once it has
    /// exited; the office route that was there before stays, though OpenVPN declared it too.
    func testAStoppedSessionsRoutesGo() throws {
        system.table.append(Self.office)
        let daemon = try makeRoutesDaemon()
        let runDir = PT.sessionDir(uid: me, profileID: "acme", runRoot: runRoot)
        let started = try response(daemon.socketPath, .startOpenVPN(start()))
        XCTAssertTrue(started.ok, started.error ?? "")
        XCTAssertEqual(
            try String(contentsOfFile: runDir + "/" + SessionRoutes.beforeName, encoding: .utf8),
            "10.20.0.0/16 198.51.100.1 eth0\n", "the snapshot: the routes through a gateway, the default route left out")
        system.table += [Self.excluded, Self.serverRoute]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
        XCTAssertTrue(
            eventually { SessionRoutes.ledger(runRoot: self.runRoot, uid: self.me, profileID: "acme") == [Self.route(Self.excluded), Self.route(Self.serverRoute)] },
            "observed")
        // While it runs, a request before a try touches nothing.
        let early = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme"))
        XCTAssertTrue(early.ok, early.error ?? "")
        XCTAssertNil(early.removedRoutes)

        XCTAssertTrue(try response(daemon.socketPath, .stop(profileID: "acme")).ok)
        XCTAssertTrue(eventually { (try? self.response(daemon.socketPath, .status).running) == [:] })
        XCTAssertTrue(eventually { !self.system.table.contains(Self.excluded) })
        XCTAssertEqual(
            system.log.filter { $0.contains("route del") },
            [
                "/usr/sbin/ip -4 route del 10.1.0.0/16 via 198.51.100.1 dev eth0",
                "/usr/sbin/ip -4 route del 203.0.113.10/32 via 198.51.100.1 dev eth0"
            ])
        XCTAssertTrue(system.table.contains(Self.office))
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
    }

    /// Without the snapshot, nothing the session adds is ever its: no record, nothing removed.
    func testNoSnapshotNoRecord() throws {
        let daemon = try makeRoutesDaemon()
        let runDir = PT.sessionDir(uid: me, profileID: "acme", runRoot: runRoot)
        XCTAssertTrue(try response(daemon.socketPath, .startOpenVPN(start())).ok)
        unlink(runDir + "/" + SessionRoutes.beforeName)
        system.table += [Self.excluded]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
        XCTAssertTrue(try response(daemon.socketPath, .stop(profileID: "acme")).ok)
        XCTAssertTrue(eventually { (try? self.response(daemon.socketPath, .status).running) == [:] })
        XCTAssertEqual(system.log.filter { $0.contains("route del") }, [])
        XCTAssertTrue(system.table.contains(Self.excluded))
    }

    /// A route kept in the ledger goes before the next try once it is known to lead nowhere; the request needs what a
    /// start needs.
    func testTheLedgerBeforeATry() throws {
        let daemon = try makeRoutesDaemon()
        try SessionRoutes.setLedger([Self.route(Self.excluded)], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.excluded)
        let unknown = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme"))
        XCTAssertTrue(unknown.ok, unknown.error ?? "")
        XCTAssertNil(unknown.removedRoutes, "whether it leads anywhere cannot be told")
        system.states = ["eth0": InterfaceState(up: true, networks: [IPNetwork(address: IPAddress("172.30.1.5")!, prefixLength: 24)!])]
        let removed = try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme"))
        XCTAssertTrue(removed.ok, removed.error ?? "")
        XCTAssertEqual(removed.removedRoutes, [ServerRoute(address: "10.1.0.0", gateway: "198.51.100.1", interface: "eth0", prefixLength: 16)])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
        caller.uid = stranger
        XCTAssertFalse(try response(daemon.socketPath, .removeSessionRoutes(profileID: "acme")).ok)
    }

    /// The ledger of routes outlives a restart of the daemon.
    func testTheRouteLedgerOutlivesARestart() throws {
        let route = Self.route(Self.excluded)
        try SessionRoutes.setLedger([route], runRoot: runRoot, uid: me, profileID: "acme")
        _ = try makeRoutesDaemon()
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [route])
    }
}
