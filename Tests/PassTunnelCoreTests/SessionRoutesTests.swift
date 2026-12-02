import Foundation
import XCTest

@testable import PassTunnelShared

/// The routes an OpenVPN session PassTunnel started added through the original gateway (`SessionRoutes`, #325): what root
/// observes and records, and that it removes a recorded route only while it leads nowhere, exactly that entry. The routing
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
        var entry = KernelRoute(network: route.network, gateway: route.gateway, interface: route.interface)
        entry.metric = route.metric
        entry.hostEntry = route.hostEntry
        return entry
    }

    /// The office LAN route the user set by hand before the session: it is never the session's.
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
        route_redirect_gateway_ipv4=1
        trusted_ip=203.0.113.10

        """
    static let home = ["en0": InterfaceState(up: true, networks: [IPNetwork("192.168.1.0/24")!])]
    static let elsewhere = ["en0": InterfaceState(up: true, networks: [IPNetwork("172.30.1.0/24")!])]
    static let homeTable = [
        KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("192.168.1.1"), interface: "en0"),
        KernelRoute(network: IPNetwork("192.168.1.0/24")!, interface: "en0"), kernel(office)
    ]

    override func setUpWithError() throws {
        var template = Array("/tmp/pts-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        base = String(cString: made)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        system = FakeOpenConnectSystem()
        system.states = Self.home
        system.table = Self.homeTable
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: base)
    }

    var core: HelperCore { HelperCore(runRoot: runRoot, homeDirectory: { _ in nil }, userName: { _ in nil }) }
    var ledger: [SessionRoutes.Route] { SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme") }

    /// The start: root's snapshot (unless taken already); OpenVPN adds its routes (the office one fails, "File exists")
    /// and its hook runs.
    func startSession(env: String = SessionRoutesTests.env, snapshot: Bool = true) throws {
        if snapshot { XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir)) }
        system.table += [
            Self.kernel(Self.excluded), Self.kernel(Self.server),
            KernelRoute(network: IPNetwork("10.8.0.0/24")!, gateway: IPAddress("10.8.0.5"), interface: "utun5")
        ]
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data(env.utf8), mode: 0o600)
    }

    /// The capture while the launch runs, `routes.env` seen just now.
    func observe() -> SessionRoutes.Observation {
        SessionRoutes.observe(runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot, system: system, envSeen: SessionRoutes.bootClock())
    }

    /// The computer moved to another network: the old one's link and default routes went with it.
    func moveElsewhere() {
        system.states = Self.elsewhere
        system.table.removeAll { $0.network == IPNetwork("192.168.1.0/24")! || $0.network.prefixLength == 0 }
        system.table.append(KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("172.30.1.1"), interface: "en0"))
        system.table.append(KernelRoute(network: IPNetwork("172.30.1.0/24")!, interface: "en0"))
    }

    func repair(in seconds: TimeInterval = 4) -> HelperCore.RepairOutcome {
        core.repairRecordedRoutes(uid: me, first: "acme", system: system, deadline: SessionRoutes.bootClock() + seconds)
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
        // The server's route only when OpenVPN redirects the default gateway: else it adds none.
        let plain = "route_net_gateway=192.168.1.1\ntrusted_ip=203.0.113.10\n"
        XCTAssertEqual(SessionRoutes.declared(env: plain)?.count, 0, "no redirect")
        XCTAssertEqual(SessionRoutes.declared(env: plain + "route_redirect_gateway_ipv4=0\n")?.count, 0)
        XCTAssertEqual(SessionRoutes.declared(env: plain + "route_redirect_gateway_ipv4=2\n")?.map(\.network), [IPNetwork("203.0.113.10/32")!])
        XCTAssertEqual(SessionRoutes.declared(env: plain + "redirect_gateway=1\n")?.map(\.network), [IPNetwork("203.0.113.10/32")!], "OpenVPN 2.6")
        XCTAssertEqual(SessionRoutes.declared(env: plain + "redirect_gateway=0\n")?.count, 0)
        XCTAssertEqual(SessionRoutes.declared(env: plain + "route_redirect_gateway_ipv4=7\n")?.count, 0, "no value OpenVPN writes")
    }

    /// The Mac's wrapper, run by bash with the variables OpenVPN would set (and others it sets besides): an unset or
    /// empty one is left out, and it writes only for the launch's own process (`launch <pid>` of the snapshot is its
    /// parent). OpenVPN appends nothing to `--route-up`'s command (`do_route`, init.c); the wrapper reads none of its
    /// arguments either, so `--up`-like positional arguments change nothing.
    func testTheMacHookLeavesOutUnsetVariables() throws {
        let hook = base + "/" + SessionRoutes.hookName
        try HelperCore.writeNewFile(hook, Data(SessionRoutes.macHookText.utf8), mode: 0o700)
        let environment = [
            "route_net_gateway": "192.168.1.1", "trusted_ip": "", "route_network_1": "10.1.0.0", "route_netmask_1": "255.255.0.0",
            "route_gateway_1": "192.168.1.1", "route_redirect_gateway_ipv4": "1", "dns_server_1_address_1": "192.0.2.53",
            "script_type": "route-up", "dev": "utun5", "ifconfig_local": "10.8.0.6", "route_vpn_gateway": "10.8.0.5",
            "route_network_x": "10.9.0.0", "route_netmask_01": "255.0.0.0", "PATH": "/usr/bin:/bin"
        ]
        // As OpenVPN runs it: in the session directory, its working directory; `delayed` waits before it starts.
        func runHook(in directory: String, delayed: Bool = false, meanwhile: () throws -> Void = {}) throws -> Int32 {
            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/bin/bash")
            let positional = ["tun0", "1500", "1500", "10.8.0.2", "", "init"]
            process.arguments = delayed ? ["-c", "sleep 0.5; exec /bin/bash \"$0\" \"$@\"", hook] + positional : [hook] + positional
            process.currentDirectoryURL = URL(fileURLWithPath: directory)
            process.environment = environment
            try process.run()
            try meanwhile()
            process.waitUntilExit()
            return process.terminationStatus
        }
        let id = SessionRoutes.newLaunchID()
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir, launch: getpid() + 1, launchID: id))
        XCTAssertEqual(try runHook(in: runDir), 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.envName), "another launch's process")
        unlink(runDir + "/" + SessionRoutes.beforeName)
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir, launch: getpid(), launchID: id))
        XCTAssertEqual(try runHook(in: runDir), 0)
        let text = try String(contentsOfFile: runDir + "/" + SessionRoutes.envName, encoding: .utf8)
        XCTAssertEqual(
            Set(text.split(separator: "\n").map(String.init)),
            [
                "passtunnel_launch=" + id, "route_net_gateway=192.168.1.1", "route_network_1=10.1.0.0", "route_netmask_1=255.255.0.0",
                "route_gateway_1=192.168.1.1", "route_redirect_gateway_ipv4=1", "route_network_x=10.9.0.0", "route_netmask_01=255.0.0.0"
            ], "the launch's identifier, and no other variable; names the reader ignores (`isRouteVariable`) are written as they are")
        XCTAssertEqual(try XCTUnwrap(SessionRoutes.declared(env: text)).map(\.network), [IPNetwork("10.1.0.0/16")!])
        XCTAssertEqual(SessionRoutes.envLaunchID(text), id)

        // The directory's path replaced while the hook starts (a later launch's directory made there): the hook writes
        // only into its own, the one it was started in.
        unlink(runDir + "/" + SessionRoutes.envName)
        let moved = base + "/moved"
        let status = try runHook(in: runDir, delayed: true) {
            XCTAssertEqual(rename(runDir, moved), 0)
            try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
            XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir, launch: getpid(), launchID: SessionRoutes.newLaunchID()))
        }
        XCTAssertEqual(status, 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.envName), "nothing into the new directory")
        XCTAssertEqual(SessionRoutes.envLaunchID(try String(contentsOfFile: moved + "/" + SessionRoutes.envName, encoding: .utf8)), id)
    }

    /// Readings that end past the window (the table read starting in time and stalling) capture nothing: both clocks are
    /// checked again before the capture is published. A `routes.env` that carries another launch's identifier is none.
    func testLateReadingsAndAnotherLaunchsEnvironmentCaptureNothing() throws {
        try startSession()
        var now: TimeInterval = 100
        let table = system.table
        let late = SessionRoutes.capture(
            runDir: runDir, envSeen: 100,
            routes: {
                now += SessionRoutes.captureWindow + 1  // the reading took that long
                return table
            }, states: { nil }, clock: { now })
        XCTAssertEqual(late, .captured([]))
        let other = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: other, withIntermediateDirectories: true)
        let id = SessionRoutes.newLaunchID()
        XCTAssertTrue(SessionRoutes.writeBefore(Self.homeTable, runDir: other, launch: 4242, launchID: id))
        try HelperCore.writeNewFile(other + "/" + SessionRoutes.envName, Data(("passtunnel_launch=0abc\n" + Self.env).utf8), mode: 0o600)
        let dir = try XCTUnwrap(EvidenceDirectory(path: other))
        let mixed = SessionRoutes.capture(
            in: dir, launch: 4242, launchID: id, envSeen: SessionRoutes.bootClock(), routes: { table }, states: { nil })
        XCTAssertEqual(mixed, .impossible)
        XCTAssertFalse(FileManager.default.fileExists(atPath: other + "/" + SessionRoutes.addedName))
    }

    #if os(macOS)
    /// The deadline is checked again right before the delete is spawned: past it, nothing runs.
    func testNothingIsSpawnedPastTheDeadline() {
        let marker = base + "/spawned"
        let result = MacOpenConnectSystem.runTool("/usr/bin/touch", [marker], timeout: 5) { -1 }
        XCTAssertNil(result.status)
        XCTAssertEqual(result.output, OpenConnectCommand.noTimeLeft)
        XCTAssertThrowsError(
            try Spawner.spawn(
                executable: "/usr/bin/touch", arguments: [marker], environment: [], workingDirectory: "/", outputFD: 2,
                stillInTime: { false }))
        XCTAssertFalse(FileManager.default.fileExists(atPath: marker))
    }
    #endif

    /// The records' directory has a name no profile ID can have, so a profile called `routes` is an ordinary one.
    func testTheRecordsDirectoryIsNoProfileName() {
        XCTAssertFalse(HelperCore.isValidProfileID(SessionRoutes.ledgerDirName))
        XCTAssertTrue(HelperCore.isValidProfileID("routes"))
        XCTAssertTrue(SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "routes").hasPrefix(runRoot + "/.routes/"))
    }

    // MARK: the snapshot

    /// The default gateways first, then every route through a gateway; nothing at all when it would be incomplete.
    func testTheSnapshot() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        XCTAssertEqual(
            try String(contentsOfFile: runDir + "/" + SessionRoutes.beforeName, encoding: .utf8),
            "gateway 192.168.1.1 en0\n10.20.0.0/16 192.168.1.1 en0\nend\n")
        XCTAssertEqual(
            SessionRoutes.readBefore(runDir: runDir),
            SessionRoutes.Snapshot(gateways: [.init(address: IPAddress("192.168.1.1")!, interface: "en0")], routes: [Self.office]))
        let other = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: other, withIntermediateDirectories: true)
        XCTAssertFalse(SessionRoutes.writeBefore(nil, runDir: other), "the table could not be read")
        let many = (0...SessionRoutes.maxBeforeRoutes).map { n in
            KernelRoute(network: IPNetwork("10.\(n / 256).\(n % 256).0/24")!, gateway: IPAddress("192.168.1.1"), interface: "en0")
        }
        XCTAssertFalse(SessionRoutes.writeBefore(Self.homeTable + many, runDir: other), "more than the cap: no snapshot")
        XCTAssertFalse(SessionRoutes.writeBefore([Self.kernel(Self.office)], runDir: other), "no default gateway")
        XCTAssertFalse(FileManager.default.fileExists(atPath: other + "/" + SessionRoutes.beforeName))
    }

    // MARK: observation

    /// Only what OpenVPN declared through the default gateway the snapshot saw, is there when root looks, and was not
    /// there before: never the office route.
    func testTheObservationRecordsOnlyWhatTheSessionAdded() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        XCTAssertEqual(observe(), .notYet, "the hook has not run")
        try startSession(snapshot: false)
        XCTAssertEqual(observe(), .recorded([Self.excluded, Self.server], notRecorded: []))
        XCTAssertEqual(ledger, [Self.excluded, Self.server])
        XCTAssertEqual(observe(), .recorded([Self.excluded, Self.server], notRecorded: []), "again, the same record")
        XCTAssertEqual(ledger, [Self.excluded, Self.server])
        unlink(runDir + "/" + SessionRoutes.beforeName)
        XCTAssertEqual(observe(), .impossible, "no snapshot, no evidence")
    }

    /// The capture is made once and never reconsidered: a route that appears after a capture of none (another program's,
    /// hours later) is never the launch's, at its end or after a restart either.
    func testTheCaptureIsFixed() throws {
        try startSession()
        let theirs = [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        system.table.removeAll { theirs.contains($0) }  // OpenVPN's add failed, say
        XCTAssertEqual(observe(), .recorded([], notRecorded: []))
        XCTAssertEqual(try String(contentsOfFile: runDir + "/" + SessionRoutes.addedName, encoding: .utf8), "end\n")
        system.table += theirs
        XCTAssertEqual(observe(), .recorded([], notRecorded: []), "the capture holds")
        XCTAssertEqual(ledger, [])
    }

    /// Later than `captureWindow` after the hook, the table says nothing of what OpenVPN added: the capture is empty.
    /// Another launch's snapshot is no evidence for this one.
    func testTheCaptureWindowAndTheLaunch() throws {
        try startSession()
        // The table read more than `captureWindow` after `routes.env` was first seen, on the boot clock.
        var clock: TimeInterval = 100
        let late = SessionRoutes.observe(
            runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot, system: system, envSeen: 100,
            clock: {
                clock += SessionRoutes.captureWindow + 1
                return clock
            })
        XCTAssertEqual(late, .recorded([], notRecorded: []))
        XCTAssertEqual(ledger, [])
        // A negative age (a clock that moved back) is too late as well; so is a file older than the window.
        for (seen, now) in [
            (200.0, { Date() }), (100.0, { Date().addingTimeInterval(SessionRoutes.captureWindow + 5) }), (100.0, { Date().addingTimeInterval(-10) })
        ] {
            let dir = runRoot + "/\(me)/w\(Int(seen))\(UUID().uuidString.prefix(4))"
            try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
            XCTAssertTrue(SessionRoutes.writeBefore(Self.homeTable, runDir: dir))
            try HelperCore.writeNewFile(dir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
            let table = Self.homeTable + [Self.kernel(Self.excluded)]
            let result = SessionRoutes.capture(runDir: dir, envSeen: seen, routes: { table }, states: { nil }, clock: { 100 }, now: now)
            XCTAssertEqual(result, .captured([]), "\(seen)")
        }
        let other = runRoot + "/\(me)/other"
        try FileManager.default.createDirectory(atPath: other, withIntermediateDirectories: true)
        XCTAssertTrue(SessionRoutes.writeBefore(Self.homeTable, runDir: other, launch: 4242))
        let mismatch = SessionRoutes.capture(runDir: other, launch: 4243, envSeen: 0, routes: { self.system.table }, states: { nil })
        XCTAssertEqual(mismatch, .impossible)
        XCTAssertEqual(SessionRoutes.readBefore(runDir: other)?.launch, 4242)
    }

    /// A table that cannot be read asks for another look only while the window is open; a read that fails, or returns,
    /// after it has closed publishes the empty capture on that call.
    func testAFailedReadPastTheWindowIsEmpty() throws {
        for (n, (start, after)) in [(100.0, 100.0), (100.0, 100 + SessionRoutes.captureWindow + 1)].enumerated() {
            let dir = runRoot + "/\(me)/r\(n)"
            try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)
            XCTAssertTrue(SessionRoutes.writeBefore(Self.homeTable, runDir: dir))
            try HelperCore.writeNewFile(dir + "/" + SessionRoutes.envName, Data(Self.env.utf8), mode: 0o600)
            var clock = start
            let result = SessionRoutes.capture(
                runDir: dir, envSeen: 100,
                routes: {
                    clock = after  // the read takes this long, and fails
                    return nil
                }, states: { nil }, clock: { clock })
            if after == start {
                XCTAssertEqual(result, .notYet, "the window is still open")
                XCTAssertFalse(FileManager.default.fileExists(atPath: dir + "/" + SessionRoutes.addedName))
            } else {
                XCTAssertEqual(result, .captured([]), "past the window")
                XCTAssertEqual(try String(contentsOfFile: dir + "/" + SessionRoutes.addedName, encoding: .utf8), "end\n")
            }
        }
    }

    /// A tool killed right after its hook ran: the record comes from the files at its end, also when the routes are
    /// still there only then; a normal exit (OpenVPN removed them) records nothing.
    func testTheObservationAtTheEnd() throws {
        try startSession()
        system.table.removeAll { $0 == Self.kernel(Self.excluded) || $0 == Self.kernel(Self.server) }
        XCTAssertEqual(observe(), .recorded([], notRecorded: []))
        XCTAssertEqual(ledger, [])
    }

    /// The declaration must go through a gateway the snapshot saw as the default: a session whose `net_gateway` was not
    /// one (another interface, a route a network manager put there meanwhile) records nothing.
    func testOnlyThroughThePreLaunchDefaultGateway() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        let env = Self.env.replacingOccurrences(of: "192.168.1.1", with: "192.168.1.254")
        try startSession(env: env, snapshot: false)
        system.table.append(Self.kernel(Self.route("10.1.0.0/16", "192.168.1.254")))
        XCTAssertEqual(observe(), .recorded([], notRecorded: []))
        // The same gateway on another interface is another one.
        system.table.append(Self.kernel(Self.route("203.0.113.20/32", "192.168.1.1", "en7")))
        try FileManager.default.removeItem(atPath: runDir + "/" + SessionRoutes.envName)
        try FileManager.default.removeItem(atPath: runDir + "/" + SessionRoutes.addedName)
        try HelperCore.writeNewFile(
            runDir + "/" + SessionRoutes.envName,
            Data("route_net_gateway=192.168.1.1\nroute_redirect_gateway_ipv4=1\ntrusted_ip=203.0.113.20\n".utf8), mode: 0o600)
        XCTAssertEqual(observe(), .recorded([], notRecorded: []))
        XCTAssertEqual(ledger, [])
    }

    /// The window that stays: another program adds exactly a declared route between the snapshot and OpenVPN's own add.
    /// It is taken for the session's; it is still removed only once it leads nowhere.
    func testACompetingAddIsRecordedButKeptWhileItWorks() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        system.table.append(Self.kernel(Self.excluded))  // another program, after the snapshot
        try startSession(snapshot: false)
        system.table.removeAll { $0 == Self.kernel(Self.excluded) }
        system.table.append(Self.kernel(Self.excluded))
        XCTAssertEqual(observe(), .recorded([Self.server, Self.excluded], notRecorded: []))
        let outcome = repair()
        XCTAssertEqual(outcome.removed.map(\.route), [])
        XCTAssertEqual(outcome.kept.map(\.reason), [KeptRoute.Reason.notDead, KeptRoute.Reason.notDead])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.excluded)))
    }

    // MARK: removal: only dead, only exactly

    /// At the session's end nothing goes; on the old network the routes still work and stay; once the computer is
    /// elsewhere they lead nowhere and go, exactly, and the office route, in no record, never.
    func testOnlyDeadRecordedRoutesGo() throws {
        try startSession()
        _ = observe()
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.notDead, KeptRoute.Reason.notDead])
        XCTAssertEqual(system.log, [])
        system.states = nil
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.notDead, KeptRoute.Reason.notDead], "unreadable interfaces: may work")
        moveElsewhere()
        let outcome = repair()
        XCTAssertEqual(outcome.removed.map(\.route), [Self.excluded, Self.server])
        XCTAssertEqual(
            system.log,
            [
                "/sbin/route -n delete -inet -net 10.1.0.0 -netmask 255.255.0.0 192.168.1.1",
                "/sbin/route -n delete -inet -net 203.0.113.10 -netmask 255.255.255.255 192.168.1.1"
            ])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)), "a dead route of no record stays")
        XCTAssertEqual(ledger, [])
    }

    /// Every profile of the user's goes, the asking one's first; another user's never.
    func testTheUsersOtherProfiles() throws {
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "beta")
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        try SessionRoutes.setLedger([Self.office], runRoot: runRoot, uid: me + 1, profileID: "acme")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        let outcome = repair()
        XCTAssertEqual(outcome.removed.map(\.profileID), ["acme", "beta"])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.office)))
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me + 1, profileID: "acme"), [Self.office])
    }

    /// A route replaced since it was recorded (another gateway, another metric, another kind of entry) is not the
    /// recorded one: never touched, and the record goes. Two routes to one destination: ambiguous, kept.
    func testOnlyTheExactRoute() throws {
        var metric = Self.excluded
        metric.metric = 100
        var hostEntry = Self.server
        hostEntry.hostEntry = true
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table += [Self.kernel(metric), Self.kernel(hostEntry)]
        moveElsewhere()
        XCTAssertEqual(repair().removed.map(\.route), [])
        XCTAssertEqual(system.log, [])
        XCTAssertEqual(ledger, [], "they are gone as recorded")
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.excluded))
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.ambiguous])
        XCTAssertEqual(ledger, [Self.excluded])
    }

    /// A delete that fails: the check right after sees the route, and the record stays for a later try.
    func testAFailedDeleteKeepsTheRecord() throws {
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        system.failing = { $0.line.contains("10.1.0.0") ? .init(status: 1, output: "not in table") : nil }
        let outcome = repair()
        XCTAssertEqual(outcome.kept.map(\.route), [Self.excluded])
        XCTAssertEqual(outcome.kept.map(\.reason), [KeptRoute.Reason.failed])
        XCTAssertEqual(ledger, [Self.excluded], "the evidence stays")
    }

    /// Nothing is lost: a table that cannot be read changes nothing; a ledger that cannot be written keeps its content.
    func testEvidenceIsNeverLost() throws {
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        system.routesReadable = false
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.unreadable, KeptRoute.Reason.unreadable])
        XCTAssertEqual(ledger, [Self.excluded, Self.server])
        system.routesReadable = true
        let directory = runRoot + "/" + SessionRoutes.ledgerDirName + "/\(me)"
        chmod(directory, 0o500)
        defer { chmod(directory, 0o700) }
        let outcome = repair()
        if geteuid() != 0 {
            XCTAssertTrue(outcome.recordFailed)
            XCTAssertEqual(ledger, [Self.excluded, Self.server], "the old record stays; its routes are gone and drop out later")
        }
    }

    /// The final preflight reads the table last: a route to the old gateway's network that comes back while the
    /// interfaces are read for the last time keeps the route.
    func testTheTableIsTheLastThingReadBeforeTheDelete() throws {
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.server))
        moveElsewhere()
        let fake = system!
        var reads = 0
        fake.statesHook = {
            reads += 1
            if reads == 2 { fake.table.append(KernelRoute(network: IPNetwork("192.168.1.0/24")!, interface: "en0")) }
        }
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.notDead])
        XCTAssertEqual(fake.log, [])
    }

    /// A delete's last step holds the sessions' queue (`serialize`) at most `maxQueueHold`, whatever is left of the
    /// request's time: a reading that stalls there is given up and the route kept. The deadline is checked again right
    /// before a command is spawned.
    func testTheLastStepHoldsTheQueueBriefly() throws {
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.server))
        moveElsewhere()
        var reads = 0
        system.statesHook = {
            reads += 1
            if reads >= 2 { Thread.sleep(forTimeInterval: 2) }  // the final preflight's reading stalls
        }
        var held: TimeInterval = 0
        let outcome = core.repairRecordedRoutes(
            uid: me, first: "acme", system: system, deadline: SessionRoutes.bootClock() + 4,
            serialize: { body in
                let start = Date()
                defer { held = Date().timeIntervalSince(start) }
                return body()
            })
        XCTAssertLessThan(held, HelperCore.maxQueueHold + 0.3)
        XCTAssertEqual(outcome.removed.count, 0)
        XCTAssertEqual(outcome.kept.count, 1)
        XCTAssertEqual(system.log, [], "no command")
        system.statesHook = {}
        let command = try XCTUnwrap(ServerRoutes.removal(Self.server, tools: .macOS))
        let late = system.run(command, until: SessionRoutes.bootClock() - 1, clock: SessionRoutes.bootClock)
        XCTAssertNil(late.status)
        XCTAssertEqual(system.log, [], "nothing spawned past the deadline")
    }

    /// One deadline for everything: once it is over, the rest is kept for later.
    func testOneDeadline() throws {
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        let outcome = repair(in: -1)
        XCTAssertEqual(outcome.kept.map(\.reason), [], "no record is read once the time is up")
        XCTAssertTrue(outcome.unread)
        XCTAssertEqual(HelperCore.repairResponse(outcome, notRecorded: nil).routesOmitted, 1, "the reply says it left routes out")
        XCTAssertEqual(system.log, [])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme"), [Self.excluded, Self.server], "the record stays")
    }

    /// A profile whose session runs or starts is left alone, whatever its routes look like; the others are repaired.
    func testRunningProfilesAreLeftAlone() throws {
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "beta")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        let outcome = core.repairRecordedRoutes(uid: me, first: "acme", running: ["beta"], system: system, deadline: SessionRoutes.bootClock() + 4)
        XCTAssertEqual(outcome.removed.map(\.route), [Self.excluded])
        XCTAssertEqual(outcome.kept.map(\.reason), [KeptRoute.Reason.sessionRunning])
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "beta"), [Self.server])
    }

    /// The network comes back while the repair runs (the interface gets its address on the old network again): the
    /// check right before each delete sees it, and the routes still to go stay.
    func testTheOldNetworkComingBackDuringTheRepair() throws {
        try SessionRoutes.setLedger([Self.excluded, Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table += [Self.kernel(Self.excluded), Self.kernel(Self.server)]
        moveElsewhere()
        system.before = { [unowned self] command in
            guard command.line.contains("10.1.0.0") else { return }
            self.system.states = Self.home  // back on 192.168.1.0/24 right after the first check
        }
        let outcome = repair()
        XCTAssertEqual(outcome.removed.map(\.route), [Self.excluded])
        XCTAssertEqual(outcome.kept.map(\.reason), [KeptRoute.Reason.notDead])
        XCTAssertTrue(system.table.contains(Self.kernel(Self.server)))
    }

    /// A reply names at most `maxReplyRoutes` routes of each kind and counts the rest, however full the records are.
    func testTheReplyIsBounded() throws {
        let many = (0..<(SessionRoutes.maxLedgerRoutes)).map { Self.route("10.\($0 / 256).\($0 % 256).0/24", "192.168.1.1") }
        try SessionRoutes.setLedger(many, runRoot: runRoot, uid: me, profileID: "acme")
        system.table += many.map(Self.kernel)
        let outcome = repair()
        XCTAssertEqual(outcome.kept.count, many.count)
        let reply = HelperCore.repairResponse(outcome, notRecorded: "a1")
        XCTAssertEqual(reply.keptRoutes?.count, HelperCore.maxReplyRoutes)
        XCTAssertEqual(reply.routesOmitted, many.count - HelperCore.maxReplyRoutes)
        XCTAssertEqual(reply.routesNotRecorded, "a1")
        XCTAssertLessThan(try reply.jsonData().count, 64 << 10)
    }

    /// Profile IDs that differ only in case share one record (one file on a case-insensitive volume).
    /// Two IDs share a record exactly when the volume makes them share a file (and a run directory): on one that folds
    /// case (the Mac's default) `ACME` and `acme` do, and either running keeps it as running; on a case-sensitive one
    /// they are two records. Start admission is not touched (dev's `SessionPolicy`).
    func testCaseAliasesShareARecordOnlyWhereTheVolumeDoes() throws {
        SessionRoutes.record([Self.excluded], runRoot: runRoot, uid: me, profileID: "ACME")
        let folds = FileManager.default.fileExists(atPath: SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme"))
        XCTAssertEqual(SessionRoutes.sameRecord("ACME", "acme", runRoot: runRoot, uid: me), folds)
        XCTAssertEqual(ledger, folds ? [Self.excluded] : [])
        let kept = core.repairRecordedRoutes(
            uid: me, first: "ACME", running: ["acme"], system: system, deadline: SessionRoutes.bootClock() + 4)
        if folds {
            XCTAssertEqual(kept.kept.map(\.reason), [KeptRoute.Reason.sessionRunning])
        } else {
            XCTAssertNotEqual(kept.kept.map(\.reason), [KeptRoute.Reason.sessionRunning])
        }
        let running: [SessionPolicy.Session] = [.init(profileID: "acme", ownerUID: me, pid: 7)]
        XCTAssertNoThrow(try SessionPolicy.checkStart(profileID: "ACME", uid: me, sessions: running), "admission as on dev")
    }

    /// A snapshot or a capture not written whole (no `end` line) is none; `routes.added` as a link is no capture; only
    /// the capture step creates `routes.added`: an import at a session's end or a restart, with a fresh `routes.env`
    /// and no capture, records nothing.
    func testEvidenceIsWholeAndImportNeverCaptures() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        let before = runDir + "/" + SessionRoutes.beforeName
        let text = try String(contentsOfFile: before, encoding: .utf8)
        XCTAssertTrue(text.hasSuffix("\nend\n"))
        unlink(before)
        try HelperCore.writeNewFile(before, Data(text.dropLast(4).utf8), mode: 0o600)  // cut short after a whole line
        XCTAssertNil(SessionRoutes.readBefore(runDir: runDir), "a partial snapshot")
        unlink(before)
        try startSession()
        XCTAssertEqual(
            SessionRoutes.importCaptured(runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot), .notYet, "fresh routes.env, no capture")
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        XCTAssertEqual(ledger, [])
        let target = runDir + "/elsewhere"
        try HelperCore.writeNewFile(target, Data("10.1.0.0/16 192.168.1.1 en0\nend\n".utf8), mode: 0o600)
        symlink(target, runDir + "/" + SessionRoutes.addedName)
        XCTAssertEqual(SessionRoutes.importCaptured(runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot), .impossible)
        XCTAssertEqual(observe(), .impossible, "a link is no capture, and none is made over it")
        unlink(runDir + "/" + SessionRoutes.addedName)
        XCTAssertEqual(observe(), .recorded([Self.excluded, Self.server], notRecorded: []))
        XCTAssertEqual(
            SessionRoutes.importCaptured(runDir: runDir, uid: me, profileID: "acme", runRoot: runRoot),
            .recorded([Self.excluded, Self.server], notRecorded: []))
    }

    /// One entry recorded by two profiles, the second one's session running: the first one's record does not make it
    /// removable while it may carry the running session (here: still on that network), and once dead, the running one's
    /// record stays untouched.
    func testASharedEntryWithTheSecondRunning() throws {
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "beta")
        system.table.append(Self.kernel(Self.server))
        let working = core.repairRecordedRoutes(uid: me, first: "acme", running: ["beta"], system: system, deadline: SessionRoutes.bootClock() + 4)
        XCTAssertEqual(working.removed.count, 0)
        XCTAssertEqual(working.kept.map(\.reason), [KeptRoute.Reason.notDead, KeptRoute.Reason.sessionRunning])
        XCTAssertEqual(system.log, [])
    }

    /// A network change between the first reading and the final authorization (the old link route comes back while the
    /// rules and interfaces are read): the last reading disagrees and the route stays.
    func testATransitionBeforeTheFinalAuthorization() throws {
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(Self.kernel(Self.server))
        moveElsewhere()
        let fake = system!
        var reads = 0
        fake.readHook = {
            reads += 1
            if reads == 2 { fake.table.append(KernelRoute(network: IPNetwork("192.168.1.0/24")!, interface: "en0")) }
        }
        let outcome = repair()
        XCTAssertEqual(outcome.removed.count, 0)
        XCTAssertEqual(outcome.kept.map(\.reason), [KeptRoute.Reason.notDead])
        XCTAssertEqual(fake.log, [])
        // A competitor that appears by then keeps it too.
        reads = 0
        fake.table.removeAll { $0.network == IPNetwork("192.168.1.0/24")! }
        fake.readHook = {
            reads += 1
            if reads == 2 { fake.table.append(KernelRoute(network: IPNetwork("203.0.113.10/32")!, interface: "lo0", reject: true)) }
        }
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.notDead], "the final reading disagrees")
    }

    #if os(macOS)
    /// The helper learns of `routes.env` from the session directory's change event, however late the hook comes; the
    /// watch ends when cancelled.
    func testTheDirectoryWatch() throws {
        let queue = DispatchQueue(label: "watch-test")
        let changed = expectation(description: "changed")
        changed.assertForOverFulfill = false
        let watch = try XCTUnwrap(DirectoryWatch(path: runDir, queue: queue) { changed.fulfill() })
        try HelperCore.writeNewFile(runDir + "/" + SessionRoutes.envName, Data("route_net_gateway=192.168.1.1\n".utf8), mode: 0o600)
        wait(for: [changed], timeout: 2)
        watch.cancel()
        XCTAssertNil(DirectoryWatch(path: runDir + "/missing", queue: queue) {})
    }
    #endif

    /// The exact removal: a clone or a scoped cache entry is no competitor, a static scoped route is; a command that
    /// exits 0 with the route still there, or a table that cannot be read after it, keeps the record.
    func testTheExactRemovalsEdges() throws {
        try SessionRoutes.setLedger([Self.server], runRoot: runRoot, uid: me, profileID: "acme")
        moveElsewhere()
        var clone = Self.kernel(Self.server)
        clone.cloned = true
        system.table += [Self.kernel(Self.server), clone]
        system.failing = { _ in .init(status: 0) }  // "succeeds", does nothing
        XCTAssertEqual(repair().kept.map(\.detail), ["still there"])
        system.failing = { _ in nil }
        system.after = { [unowned self] in self.system.routesReadable = false }
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.unreadable])
        XCTAssertEqual(ledger, [Self.server], "kept for a later try")
        system.after = {}
        system.routesReadable = true
        // A scoped entry that is no clone (no positive cache evidence) is a competitor.
        var scoped = Self.kernel(Self.route("203.0.113.10/32", "172.30.1.1"))
        scoped.scoped = true
        system.table.append(Self.kernel(Self.server))
        system.table.append(scoped)
        XCTAssertEqual(repair().kept.map(\.reason), [KeptRoute.Reason.ambiguous])
    }

    /// Two writers of one capture (the Linux hook and the daemon, or two threads) never share a temporary file: the
    /// first published wins, and both read the winner back.
    func testTwoWritersPublishOneCapture() throws {
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir))
        XCTAssertTrue(try SessionRoutes.publish("10.1.0.0/16 192.168.1.1 en0\nend\n", directory: runDir, name: SessionRoutes.addedName))
        XCTAssertFalse(try SessionRoutes.publish("end\n", directory: runDir, name: SessionRoutes.addedName))
        XCTAssertEqual(SessionRoutes.imported(runDir: runDir), .captured([Self.excluded]))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: runDir).filter { $0.hasSuffix(".new") }, [], "no temporary file left")
        try startSession(snapshot: false)
        XCTAssertEqual(observe(), .recorded([Self.excluded], notRecorded: []), "the published winner, not this capture")
    }

    // MARK: the ledgers

    /// A profile named like the temporary file of another one: the two never meet. Full records take nothing new and
    /// lose nothing they hold, and say so once.
    func testTheLedgerFiles() throws {
        try SessionRoutes.setLedger([Self.office], runRoot: runRoot, uid: me, profileID: "acme.new")
        try SessionRoutes.setLedger([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme.new"), [Self.office])
        XCTAssertEqual(
            try String(contentsOfFile: SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme"), encoding: .utf8),
            "10.1.0.0/16 192.168.1.1 en0\n")
        try "10.1.0.0/16 192.168.1.1 en0\nanything\n".write(
            toFile: SessionRoutes.ledgerPath(runRoot: runRoot, uid: me, profileID: "acme"), atomically: false, encoding: .utf8)
        XCTAssertEqual(ledger, [], "a damaged ledger counts for nothing, as a whole")
        try SessionRoutes.setLedger([], runRoot: runRoot, uid: me, profileID: "acme")

        for n in 0..<(SessionRoutes.maxLedgerProfiles - 1) {
            try SessionRoutes.setLedger([Self.office], runRoot: runRoot, uid: me, profileID: "p\(n)")
        }
        XCTAssertEqual(SessionRoutes.ledgerProfiles(runRoot: runRoot, uid: me).count, SessionRoutes.maxLedgerProfiles)
        XCTAssertNil(SessionRoutes.notRecorded(runRoot: runRoot, uid: me))
        XCTAssertEqual(SessionRoutes.record([Self.server], runRoot: runRoot, uid: me, profileID: "acme"), [Self.server], "no room for a new profile")
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "p0"), [Self.office], "nothing evicted")
        XCTAssertEqual(SessionRoutes.record([Self.server], runRoot: runRoot, uid: me, profileID: "p0"), [], "room in an existing one")
        let first = try XCTUnwrap(SessionRoutes.notRecorded(runRoot: runRoot, uid: me))
        XCTAssertEqual(SessionRoutes.notRecorded(runRoot: runRoot, uid: me), first, "said until acknowledged")
        // A newer overflow before the acknowledgement: the old token clears nothing.
        SessionRoutes.record([Self.excluded], runRoot: runRoot, uid: me, profileID: "acme")
        let second = try XCTUnwrap(SessionRoutes.notRecorded(runRoot: runRoot, uid: me))
        XCTAssertNotEqual(second, first)
        SessionRoutes.acknowledgeNotRecorded(first, runRoot: runRoot, uid: me)
        XCTAssertEqual(SessionRoutes.notRecorded(runRoot: runRoot, uid: me), second)
        SessionRoutes.acknowledgeNotRecorded(second, runRoot: runRoot, uid: me)
        XCTAssertNil(SessionRoutes.notRecorded(runRoot: runRoot, uid: me))
        let many = (0..<(SessionRoutes.maxLedgerRoutes + 3)).map { Self.route("10.\($0 / 256).\($0 % 256).0/24", "192.168.1.1") }
        let refused = SessionRoutes.record(many, runRoot: runRoot, uid: me, profileID: "p1")
        XCTAssertEqual(refused.count, 4, "256 at most, the office route kept")
        XCTAssertEqual(SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "p1").first, Self.office)
    }
}
