import Foundation
import XCTest

@testable import PassTunnelShared

/// The routes a session PassTunnel started added through the original gateway (`SessionRoutes`, #325): what root
/// observes and records, and how exactly it removes them, when the session ends and before the profile's next try. The
/// routing table is `FakeOpenConnectSystem`'s; files go to a temporary run root.
final class SessionRoutesTests: XCTestCase {
    var base = ""
    var runRoot: String { base + "/run" }
    var runDir: String { runRoot + "/\(me)/acme" }
    let me = geteuid()
    var system: FakeOpenConnectSystem!

    static func route(_ network: String, _ gateway: String, _ interface: String = "en0") -> SessionRoutes.Route {
        SessionRoutes.Route(network: IPNetwork(network)!, gateway: IPAddress(gateway)!, interface: interface)
    }

    static func kernel(_ route: SessionRoutes.Route, metric: UInt32? = nil) -> KernelRoute {
        var entry = KernelRoute(network: route.network, gateway: route.gateway, interface: route.interface)
        entry.metric = metric
        return entry
    }

    /// The office LAN route the user set by hand before the session: it must survive everything.
    static let office = route("10.20.0.0/16", "192.168.1.1")
    /// The session's: `route 10.1.0.0 255.255.0.0 net_gateway` and redirect-gateway's server route.
    static let excluded = route("10.1.0.0/16", "192.168.1.1")
    static let server = route("203.0.113.10/32", "192.168.1.1")
    static let env = """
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
    static let home = ["en0": InterfaceState(up: true, networks: [IPNetwork("192.168.1.0/24")!])]
    static let elsewhere = ["en0": InterfaceState(up: true, networks: [IPNetwork("172.30.1.0/24")!])]

    override func setUpWithError() throws {
        var template = Array("/tmp/pts-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        base = String(cString: made)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        system = FakeOpenConnectSystem()
        system.states = Self.home
        system.table = [
            KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("192.168.1.1"), interface: "en0"),
            KernelRoute(network: IPNetwork("192.168.1.0/24")!, interface: "en0"), Self.kernel(Self.office)
        ]
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: base)
    }

    var core: HelperCore { HelperCore(runRoot: runRoot, homeDirectory: { _ in nil }, userName: { _ in nil }) }
    var ledger: [SessionRoutes.Route] { SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme") }

    /// The start: root's snapshot (unless taken already); OpenVPN adds its routes (the office one fails, "File exists")
    /// and its hook runs.
    func startSession(env: String = SessionRoutesTests.env, snapshot: Bool = true) throws {
        if snapshot { try SessionRoutes.writeBefore(system.table, runDir: runDir) }
        system.table += [
            Self.kernel(Self.excluded), Self.kernel(Self.server),
            KernelRoute(network: IPNetwork("10.8.0.0/24")!, gateway: IPAddress("10.8.0.5"), interface: "utun5")
        ]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(env.utf8), mode: 0o600)
    }

    func observe() -> SessionRoutes.Observation {
        SessionRoutes.observe(.openVPN, runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot, system: system)
    }

    func settle(live: [SessionRoutes.LiveSession] = [], requireDead: Bool = false, deadline: Date = Date().addingTimeInterval(5))
        -> HelperCore.SessionRoutesOutcome
    {
        core.settleSessionRoutes(uid: me, profileID: "acme", live: live, system: system, requireDead: requireDead, deadline: deadline)
    }

    // MARK: what OpenVPN declares

    func testWhatOpenVPNDeclaredThroughItsOriginalGateway() throws {
        let declared = try XCTUnwrap(SessionRoutes.declared(env: Self.env))
        XCTAssertEqual(declared.map(\.network), [IPNetwork("10.1.0.0/16")!, IPNetwork("10.20.0.0/16")!, IPNetwork("203.0.113.10/32")!])
        XCTAssertNil(SessionRoutes.declared(env: "no equals sign\n"))
        // An empty or bad value voids only its own entry (IPv6 transport: no IPv4 peer).
        let partial = try XCTUnwrap(SessionRoutes.declared(env: "trusted_ip=\nroute_net_gateway=192.168.1.1\n" + Self.env))
        XCTAssertEqual(partial.map(\.network), [IPNetwork("10.1.0.0/16")!, IPNetwork("10.20.0.0/16")!], "the first value counts")
        XCTAssertEqual(SessionRoutes.declared(env: "route_net_gateway=192.168.1.1\nroute_network_1=vpn.example.com\n")?.count, 0)
        XCTAssertEqual(SessionRoutes.declared(env: "trusted_ip=203.0.113.10\n")?.count, 0, "nothing without the original gateway")
    }

    /// The Mac's wrapper, run by bash with the variables OpenVPN would set: an unset or empty one is left out.
    func testTheMacHookLeavesOutUnsetVariables() throws {
        let hook = runDir + "/" + SessionRoutes.hookName
        try HelperCore.writeNewFile(hook, Data(SessionRoutes.macHookText.utf8), mode: 0o700)
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/bash")
        process.arguments = [hook]
        process.environment = ["route_net_gateway": "192.168.1.1", "trusted_ip": "", "route_network_1": "10.1.0.0", "route_netmask_1": "255.255.0.0", "route_gateway_1": "192.168.1.1", "dns_server_1_address_1": "192.0.2.53"]
        try process.run()
        process.waitUntilExit()
        XCTAssertEqual(process.terminationStatus, 0)
        let text = try String(contentsOfFile: runDir + "/" + SessionRoutes.envName, encoding: .utf8)
        XCTAssertEqual(
            Set(text.split(separator: "\n").map(String.init)),
            ["route_net_gateway=192.168.1.1", "route_network_1=10.1.0.0", "route_netmask_1=255.255.0.0", "route_gateway_1=192.168.1.1"])
        XCTAssertEqual(try XCTUnwrap(SessionRoutes.declared(env: text)).map(\.network), [IPNetwork("10.1.0.0/16")!])
    }

    // MARK: observation

    /// Only what OpenVPN declared, is there when root looks, and was not there before: never the office route.
    func testTheObservationRecordsOnlyWhatTheSessionAdded() throws {
        try SessionRoutes.writeBefore(system.table, runDir: runDir)
        XCTAssertEqual(observe(), .notYet, "the hook has not run")
        try startSession(snapshot: false)
        XCTAssertEqual(observe(), .recorded([Self.excluded, Self.server]))
        XCTAssertEqual(ledger, [Self.excluded, Self.server])
        unlink(runDir + "/" + SessionRoutes.beforeName)
        XCTAssertEqual(observe(), .impossible, "no snapshot, no evidence")
    }

    /// openfortivpn pinned to an address: the host route to it that appeared, through any gateway.
    func testTheObservationOfAHostRoute() throws {
        try SessionRoutes.writeBefore(system.table, runDir: runDir)
        let expect = SessionRoutes.Expectation.hostRoute(IPAddress("203.0.113.10")!)
        XCTAssertEqual(SessionRoutes.observe(expect, runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot, system: system), .notYet)
        system.table.append(Self.kernel(Self.server))
        XCTAssertEqual(SessionRoutes.observe(expect, runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot, system: system), .recorded([Self.server]))
    }

    // MARK: when the session ends

    /// A killed session on the same network: its routes go at once, the office route stays.
    func testAKilledSessionsRoutesGoAtItsEnd() throws {
        try startSession()
        _ = observe()
        let outcome = settle()
        XCTAssertEqual(outcome.removed, [Self.excluded, Self.server])
        XCTAssertEqual(
            system.log,
            ["/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1", "/sbin/route -n delete -inet -host 203.0.113.10 192.168.1.1"])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)))
        XCTAssertEqual(ledger, [])
    }

    /// A route replaced after the observation (another gateway) is not the recorded one: never touched, dropped.
    func testOnlyTheExactRoute() throws {
        try startSession()
        _ = observe()
        system.table.removeAll { $0 == Self.kernel(Self.excluded) }
        system.table.append(Self.kernel(Self.route("10.1.0.0/16", "192.168.1.2")))
        let outcome = settle()
        XCTAssertEqual(outcome.removed, [Self.server])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.route("10.1.0.0/16", "192.168.1.2"))))
        XCTAssertEqual(ledger, [])
        // Two routes of one destination: ambiguous, kept.
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.excluded))
        XCTAssertEqual(settle().kept.map(\.reason), ["more than one route to it"])
    }

    /// A delete that fails: the check right after sees the route, and the record stays for a later try.
    func testAFailedDeleteKeepsTheRecord() throws {
        try startSession()
        _ = observe()
        system.failing = { $0.line.contains("10.1.0.0") ? .init(status: 1, output: "not in table") : nil }
        let outcome = settle()
        XCTAssertEqual(outcome.kept.map(\.route), [Self.excluded])
        XCTAssertEqual(ledger, [Self.excluded], "the evidence stays")
    }

    /// Nothing is lost: a table that cannot be read changes nothing; a ledger that cannot be written keeps its content.
    func testEvidenceIsNeverLost() throws {
        try startSession()
        _ = observe()
        system.routesReadable = false
        XCTAssertEqual(settle().removed, [])
        XCTAssertEqual(ledger, [Self.excluded, Self.server])
        system.routesReadable = true
        chmod(runRoot + "/" + SessionRoutes.ledgerDirName + "/\(me)", 0o500)
        defer { chmod(runRoot + "/" + SessionRoutes.ledgerDirName + "/\(me)", 0o700) }
        let outcome = settle()
        if geteuid() != 0 {
            XCTAssertTrue(outcome.recordFailed)
            XCTAssertEqual(ledger, [Self.excluded, Self.server], "the old record stays; its routes are gone and drop out later")
        }
    }

    /// Held while a running session may use it: one whose ledger has it, an OpenVPN session that declared it, an
    /// openfortivpn one pinned to it; and the profile's own session holds all of its routes.
    func testHolders() throws {
        try startSession()
        _ = observe()
        let otherDir = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: otherDir, withIntermediateDirectories: true)
        try HelperCore.writeNewFile(
            otherDir + "/" + SessionRoutes.envName,
            Data("route_net_gateway=192.168.1.1\nroute_network_1=10.1.0.0\nroute_netmask_1=255.255.0.0\nroute_gateway_1=192.168.1.1\n".utf8),
            mode: 0o600)
        let other = SessionRoutes.LiveSession(uid: me, profileID: "other", runDir: otherDir, kind: .openVPN)
        let forti = SessionRoutes.LiveSession(uid: me + 1, profileID: "forti", runDir: base, kind: .hostRoute(IPAddress("203.0.113.10")))
        let own = SessionRoutes.LiveSession(uid: me, profileID: "acme", runDir: runDir, kind: .openVPN)
        XCTAssertEqual(settle(live: [own]).kept.map(\.reason), ["its session runs", "its session runs"])
        let outcome = settle(live: [other, forti])
        XCTAssertEqual(outcome.removed, [])
        XCTAssertEqual(outcome.kept.map(\.reason), ["the session of “other” may use it", "the session of “forti” may use it"])
        let starting = SessionRoutes.LiveSession(uid: me, profileID: "starting", runDir: base, kind: .openVPN)
        XCTAssertNil(SessionRoutes.holder(of: Self.excluded, among: [starting], runRoot: runRoot), "no declaration yet")
        system.table.append(KernelRoute(network: IPNetwork("0.0.0.0/1")!, interface: "utun9"))
        XCTAssertEqual(settle().kept.first?.reason, "a VPN takes all traffic through utun9")
    }

    // MARK: before the next try

    /// Before a try only a ledger route that is known dead goes; the office route, in no ledger, never.
    func testBeforeATryOnlyKnownDeadRoutesGo() throws {
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.excluded, metric: 100))
        XCTAssertEqual(settle(requireDead: true).kept.map(\.reason), ["it may still work"])
        system.states = nil
        XCTAssertEqual(settle(requireDead: true).kept.map(\.reason), ["whether it still works cannot be told"])
        // Moved to another network: the old one's link route went with it.
        system.states = Self.elsewhere
        system.table.removeAll { $0.network == IPNetwork("192.168.1.0/24")! }
        let outcome = settle(requireDead: true)
        XCTAssertEqual(outcome.removed, [Self.excluded])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)), "a dead route of no ledger stays")
        XCTAssertEqual(ledger, [])
        XCTAssertEqual(core.settleSessionRoutes(uid: me + 1, profileID: "acme", live: [], system: system, requireDead: true), .init())
    }

    /// One deadline for everything: once it is over, the rest is kept for later.
    func testOneDeadline() throws {
        try startSession()
        _ = observe()
        let outcome = settle(deadline: Date().addingTimeInterval(-1))
        XCTAssertEqual(outcome.kept.map(\.reason), ["out of time", "out of time"])
        XCTAssertEqual(system.log, [])
    }

    // MARK: the ledger

    /// A profile named like the temporary file of another one: the two never meet; the user's ledgers are capped.
    func testTheLedgerFiles() throws {
        try SessionRoutes.setLedger([Self.office], runRoot: runRoot, uid: me, profileID: "acme.new")
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme.new"), [Self.office])
        XCTAssertEqual(try String(contentsOfFile: SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme"), encoding: .utf8), "10.1.0.0/16 192.168.1.1 en0\n")
        try "10.1.0.0/16 192.168.1.1 en0\nanything\n".write(
            toFile: SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme"), atomically: false, encoding: .utf8)
        XCTAssertEqual(ledger, [], "a damaged ledger counts for nothing, as a whole")
        for n in 0..<(SessionRoutes.maxLedgerProfiles + 5) {
            try SessionRoutes.setLedger([Self.office], runRoot: runRoot, uid: me, profileID: "p\(n)")
        }
        let names = try FileManager.default.contentsOfDirectory(atPath: runRoot + "/" + SessionRoutes.ledgerDirName + "/\(me)")
        XCTAssertLessThanOrEqual(names.filter(HelperCore.isValidProfileID).count, SessionRoutes.maxLedgerProfiles)
    }
}
