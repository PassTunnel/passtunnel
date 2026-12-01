import Foundation
import XCTest

@testable import PassTunnelShared

/// The routes an OpenVPN session put through the original gateway (`SessionRoutes`, #325): what root records, which
/// of them are the session's, their removal when the session ends and before the profile's next try. The routing
/// table is `FakeOpenConnectSystem`'s; files go to a temporary run root.
final class SessionRoutesTests: XCTestCase {
    var base = ""
    var runRoot: String { base + "/run" }
    var runDir: String { runRoot + "/\(me)/acme" }
    let me = geteuid()
    var system: FakeOpenConnectSystem!

    static func route(_ network: String, _ gateway: String, _ interface: String = "en0") -> SessionRoutes.Route {
        SessionRoutes.Route(network: IPNetwork(network)!, gateway: IPAddress(gateway)!, interface: interface)
    }

    static func kernel(_ route: SessionRoutes.Route) -> KernelRoute {
        KernelRoute(network: route.network, gateway: route.gateway, interface: route.interface)
    }

    /// The office LAN route the user set by hand before the session: it must survive everything.
    static let office = route("10.20.0.0/16", "192.168.1.1")
    /// The session's: `route 10.1.0.0 255.255.0.0 net_gateway` and redirect-gateway's server route.
    static let excluded = route("10.1.0.0/16", "192.168.1.1")
    static let server = route("203.0.113.10/32", "192.168.1.1")
    static let env = """
        dev=utun5
        route_net_gateway=192.168.1.1
        route_network_1=10.1.0.0
        route_netmask_1=255.255.0.0
        route_gateway_1=192.168.1.1
        route_network_2=10.8.0.0
        route_netmask_2=255.255.255.0
        route_gateway_2=10.8.0.5
        route_network_3=10.20.0.0
        route_netmask_3=255.255.0.0
        route_gateway_3=192.168.1.1
        trusted_ip=203.0.113.10

        """

    override func setUpWithError() throws {
        var template = Array("/tmp/pts-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        base = String(cString: made)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        system = FakeOpenConnectSystem()
        system.attached = [OpenConnectPlan.Attached(IPNetwork("192.168.1.0/24")!, interface: "en0")]
        system.table = [
            KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("192.168.1.1"), interface: "en0"),
            KernelRoute(network: IPNetwork("192.168.1.0/24")!, interface: "en0"), Self.kernel(Self.office)
        ]
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: base)
    }

    var core: HelperCore { HelperCore(runRoot: runRoot, homeDirectory: { _ in nil }, userName: { _ in nil }) }

    /// The start: the snapshot; OpenVPN adds its routes (the office one fails, "File exists") and its hook records them.
    func startSession(env: String = SessionRoutesTests.env) throws {
        try SessionRoutes.writeBefore(SessionRoutes.throughGateways(system.table), runDir: runDir)
        system.table += [
            Self.kernel(Self.excluded), Self.kernel(Self.server),
            KernelRoute(network: IPNetwork("10.8.0.0/24")!, gateway: IPAddress("10.8.0.5"), interface: "utun5")
        ]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(env.utf8), mode: 0o600)
    }

    // MARK: the records

    func testWhatOpenVPNDeclaredThroughItsOriginalGateway() throws {
        let declared = try XCTUnwrap(SessionRoutes.declared(env: Self.env))
        XCTAssertEqual(declared.map(\.network), [IPNetwork("10.1.0.0/16")!, IPNetwork("10.20.0.0/16")!, IPNetwork("203.0.113.10/32")!])
        XCTAssertTrue(declared.allSatisfy { $0.gateway == IPAddress("192.168.1.1") }, "the tunnel's own routes are not")
        XCTAssertNil(SessionRoutes.declared(env: Self.env + "route_gateway_1=10.0.0.1\n"), "a name twice")
        XCTAssertNil(SessionRoutes.declared(env: "route_net_gateway=192.168.1.1\nroute_network_1=vpn.example.com\n"))
        XCTAssertNil(SessionRoutes.declared(env: "no equals sign\n"))
        XCTAssertEqual(SessionRoutes.declared(env: "foo=bar\nroute_network_01=10.0.0.0\n")?.count, 0, "other names are skipped")
        XCTAssertEqual(SessionRoutes.declared(env: "trusted_ip=203.0.113.10\n")?.count, 0, "nothing without the original gateway")
        // A default route or half of the space through the gateway is never one of them.
        let wide = "route_net_gateway=192.168.1.1\nroute_network_1=0.0.0.0\nroute_netmask_1=128.0.0.0\nroute_gateway_1=192.168.1.1\n"
        XCTAssertEqual(SessionRoutes.declared(env: wide)?.count, 0)
    }

    func testTheHookOnlyPassesRouteVariables() {
        XCTAssertEqual(
            SessionRoutes.envText([
                "route_network_1": "10.1.0.0", "route_gateway_1": "192.168.1.1", "dev": "utun5", "PATH": "/x", "trusted_ip": "203.0.113.10",
                "route_netmask_1": "255.255.0.0\nroute_network_2=10.2.0.0"
            ]),
            "route_gateway_1=192.168.1.1\nroute_network_1=10.1.0.0\ntrusted_ip=203.0.113.10\n")
        XCTAssertTrue(SessionRoutes.macHookText.contains("${!route_network_@}"))
    }

    /// Only what OpenVPN declared, is there now, and was not there before: never the office route.
    func testTheSessionsRoutes() throws {
        try startSession()
        XCTAssertEqual(SessionRoutes.added(runDir: runDir, now: system.table), [Self.excluded, Self.server])
        // Without either record nothing is the session's.
        unlink(runDir + "/" + SessionRoutes.envName)
        XCTAssertNil(SessionRoutes.added(runDir: runDir, now: system.table))
    }

    // MARK: when the session ends

    /// A killed session on the same network: its routes go at once, the office route stays.
    func testAKilledSessionsRoutesGoAtItsEnd() throws {
        try startSession()
        let outcome = core.settleSessionRoutes(uid: me, profileID: "acme", runDir: runDir, sessions: [], system: system)
        XCTAssertEqual(outcome.removed, [Self.excluded, Self.server])
        XCTAssertTrue(outcome.kept.isEmpty)
        XCTAssertEqual(
            system.log, ["/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0", "/sbin/route -n delete -inet -host 203.0.113.10"])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)))
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
    }

    /// The server OpenVPN reached (`trusted_ip`, as root's hook saw it) becomes one of the profile's servers
    /// (`ServerLedger`): a later try by its last known address (#292), when the name does not resolve, can have a stale
    /// host route to it removed. Without the record nothing is kept: the client's last known address is no evidence.
    func testTheServerOpenVPNReachedIsKept() throws {
        XCTAssertEqual(ServerLedger.addresses(runRoot: runRoot, uid: me, profileID: "acme"), [])
        try startSession()
        XCTAssertEqual(SessionRoutes.trustedAddress(runDir: runDir), IPAddress("203.0.113.10"))
        _ = core.settleSessionRoutes(uid: me, profileID: "acme", runDir: runDir, sessions: [], system: system)
        XCTAssertEqual(ServerLedger.addresses(runRoot: runRoot, uid: me, profileID: "acme"), [IPAddress("203.0.113.10")!])
        XCTAssertEqual(ServerLedger.addresses(runRoot: runRoot, uid: me, profileID: "other"), [])

        let otherDir = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: otherDir, withIntermediateDirectories: true)
        try HelperCore.writeNewFile(otherDir + "/" + SessionRoutes.envName, Data("trusted_ip=127.0.0.1\n".utf8), mode: 0o600)
        XCTAssertNil(SessionRoutes.trustedAddress(runDir: otherDir), "no address a server can have")
        XCTAssertNil(SessionRoutes.trustedAddress(runDir: base), "no record")
    }

    /// A session that ended normally removed its routes itself: nothing to do.
    func testNothingAfterANormalEnd() throws {
        try startSession()
        system.table.removeAll { $0 == Self.kernel(Self.excluded) || $0 == Self.kernel(Self.server) }
        XCTAssertEqual(core.settleSessionRoutes(uid: me, profileID: "acme", runDir: runDir, sessions: [], system: system), .init())
        XCTAssertEqual(system.log, [])
    }

    /// Another running session that declared the same route, or a VPN that takes all traffic: kept, for later.
    func testKeptWhileSomethingMayUseThem() throws {
        try startSession()
        let otherDir = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: otherDir, withIntermediateDirectories: true)
        try HelperCore.writeNewFile(
            otherDir + "/" + SessionRoutes.envName,
            Data("route_net_gateway=192.168.1.1\nroute_network_1=10.1.0.0\nroute_netmask_1=255.255.0.0\nroute_gateway_1=192.168.1.1\n".utf8),
            mode: 0o600)
        let other = ServerRouteSession(profileID: "other", uid: me, isOpenConnect: false, runDir: otherDir, profileDir: nil, isOpenVPN: true)
        let outcome = core.settleSessionRoutes(uid: me, profileID: "acme", runDir: runDir, sessions: [other], system: system)
        XCTAssertEqual(outcome.removed, [Self.server])
        XCTAssertEqual(outcome.kept.map(\.route), [Self.excluded])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [Self.excluded])

        // An OpenVPN session whose hook has not run yet may hold anything; an openfortivpn one host routes.
        let starting = ServerRouteSession(profileID: "starting", uid: me, isOpenConnect: false, runDir: base, profileDir: nil, isOpenVPN: true)
        XCTAssertEqual(HelperCore.holder(of: Self.excluded, among: [starting]), "starting")
        let forti = ServerRouteSession(profileID: "forti", uid: me, isOpenConnect: false, runDir: base, profileDir: nil)
        XCTAssertEqual(HelperCore.holder(of: Self.server, among: [forti]), "forti")
        XCTAssertNil(HelperCore.holder(of: Self.excluded, among: [forti]))

        system.table.append(KernelRoute(network: IPNetwork("0.0.0.0/1")!, interface: "utun9"))
        try SessionRoutes.setLedger([], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.server))
        let full = core.settleSessionRoutes(uid: me, profileID: "acme", runDir: runDir, sessions: [], system: system)
        XCTAssertEqual(full.removed, [])
        XCTAssertEqual(full.kept.map(\.reason).first, "a VPN takes all traffic through utun9")
    }

    // MARK: before the next try

    /// A route kept in the ledger is removed once it leads nowhere, never while it works, dropped once it is gone; the
    /// office route, in no ledger, is never touched, also when it leads nowhere.
    func testTheLedgerBeforeATry() throws {
        system.table += [Self.kernel(Self.excluded)]
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        var outcome = core.removeSessionRoutes(uid: me, profileID: "acme", sessions: [], system: system)
        XCTAssertEqual(outcome.removed, [])
        XCTAssertEqual(outcome.kept.map(\.reason), ["it still works"])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [Self.excluded], "the one gone is dropped")
        XCTAssertEqual(system.log, [])

        // On another network.
        system.attached = [OpenConnectPlan.Attached(IPNetwork("172.30.1.0/24")!, interface: "en0")]
        XCTAssertEqual(core.removeSessionRoutes(uid: me + 1, profileID: "acme", sessions: [], system: system), .init(), "another user's")
        XCTAssertEqual(core.removeSessionRoutes(uid: me, profileID: "other", sessions: [], system: system), .init(), "another profile's")
        let own = ServerRouteSession(profileID: "acme", uid: me, isOpenConnect: false, runDir: base, profileDir: nil, isOpenVPN: true)
        XCTAssertEqual(core.removeSessionRoutes(uid: me, profileID: "acme", sessions: [own], system: system).removed, [], "held")
        outcome = core.removeSessionRoutes(uid: me, profileID: "acme", sessions: [], system: system)
        XCTAssertEqual(outcome.removed, [Self.excluded])
        XCTAssertEqual(system.log, ["/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0"])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)))
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
    }

    /// The ledger counts only a file root wrote with routes on every line, and only an exact match in the table.
    func testTheLedgerIsExact() throws {
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        let path = SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertEqual(try String(contentsOfFile: path, encoding: .utf8), "10.1.0.0/16 192.168.1.1 en0\n")
        system.attached = []
        system.table += [Self.kernel(Self.route("10.1.0.0/16", "192.168.1.2")), Self.kernel(Self.route("10.1.0.0/24", "192.168.1.1"))]
        XCTAssertEqual(core.removeSessionRoutes(uid: me, profileID: "acme", sessions: [], system: system), .init(), "another gateway or prefix")
        try "10.1.0.0/16 192.168.1.1 en0\nanything\n".write(toFile: path, atomically: false, encoding: .utf8)
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [])
        XCTAssertNil(SessionRoutes.Route(line: "10.1.0.1/16 192.168.1.1 en0"), "host bits set")
        XCTAssertNil(SessionRoutes.Route(line: "10.1.0.0/16 2001:db8::1 en0"))
        XCTAssertNil(SessionRoutes.Route(line: "10.1.0.0/16 192.168.1.1 -x"))
    }

    func testDeadRoutesForDiagnose() {
        system.attached = [OpenConnectPlan.Attached(IPNetwork("172.30.1.0/24")!, interface: "en0")]
        system.table += [
            Self.kernel(Self.server), KernelRoute(network: IPNetwork("10.8.0.0/24")!, gateway: IPAddress("10.8.0.5"), interface: "utun5")
        ]
        XCTAssertEqual(
            ServerRoutes.dead(on: system),
            [
                ServerRoute(address: "10.20.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16),
                ServerRoute(address: "203.0.113.10", gateway: "192.168.1.1", interface: "en0")
            ])
        XCTAssertEqual(
            ServerRoutes.removal(
                ServerRoute(address: "10.20.0.0", gateway: "192.168.1.1", interface: "en0", prefixLength: 16), tools: .linux(ip: "/usr/sbin/ip"))?
                .line,
            "/usr/sbin/ip -4 route del 10.20.0.0/16 via 192.168.1.1 dev en0")
    }
}
