import Foundation
import XCTest

@testable import PassTunnelShared

/// The Mac helper's orchestration of #325 (`SessionRouteObserver`, which `Supervisor` calls): the snapshot and the watch
/// before the tool runs, the capture from the first look or a change event, the window from when `routes.env` was
/// written, the import at the end or an adoption, the repair. The table is `FakeOpenConnectSystem`'s, the watch and the
/// timer fakes (a real `DirectoryWatch` on the Mac in one test), the clock a fixture; files go to a temporary run root.
final class SessionRouteObserverTests: XCTestCase {
    var base = ""
    var runRoot: String { base + "/run" }
    var runDir: String { runRoot + "/\(me)/acme" }
    let me = geteuid()
    let pid: pid_t = 4242
    var session: SessionRouteObserver.Session { .init(uid: me, profileID: "acme") }
    let queue = DispatchQueue(label: "observer-test")
    var system: FakeOpenConnectSystem!
    var clock: TimeInterval = 1000
    var watches: [(path: String, onChange: () -> Void, watch: FakeWatch)] = []
    var timers: [(delay: TimeInterval, body: () -> Void)] = []
    var notices: [String] = []
    var observer: SessionRouteObserver!

    final class FakeWatch: SessionRouteObserver.Cancellable {
        var cancelled = false
        func cancel() { cancelled = true }
    }

    override func setUpWithError() throws {
        var template = Array("/tmp/pto-XXXXXX".utf8CString)
        guard let made = mkdtemp(&template) else { throw XCTSkip("mkdtemp failed") }
        base = String(cString: made)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        system = FakeOpenConnectSystem()
        system.states = SessionRoutesTests.home
        system.table = SessionRoutesTests.homeTable
        let system = self.system!
        var environment = SessionRouteObserver.Environment(
            system: { system },
            watch: { [unowned self] path, _, onChange in
                let watch = FakeWatch()
                self.watches.append((path, onChange, watch))
                return watch
            },
            after: { [unowned self] delay, body in self.timers.append((delay, body)) })
        environment.clock = { [unowned self] in self.clock }
        environment.notice = { [unowned self] in self.notices.append($0) }
        observer = SessionRouteObserver(runRoot: runRoot, queue: queue, environment: environment)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: base)
    }

    var ledger: [SessionRoutes.Route] { SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme") }

    /// What OpenVPN does once it runs: adds its routes, then its hook publishes `routes.env` (written, then renamed in).
    func openVPNAddsItsRoutes() throws {
        system.table += [SessionRoutesTests.kernel(SessionRoutesTests.excluded), SessionRoutesTests.kernel(SessionRoutesTests.server)]
        try HelperCore.writeNewFile(runDir + "/.routes.env.new", Data(SessionRoutesTests.env.utf8), mode: 0o600)
        XCTAssertEqual(rename(runDir + "/.routes.env.new", runDir + "/" + SessionRoutes.envName), 0)
    }

    /// The snapshot and the watch come before the tool runs; nothing is captured before `routes.env`.
    func testTheWatchIsArmedBeforeTheToolRuns() throws {
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        XCTAssertEqual(SessionRoutes.readBefore(runDir: runDir)?.launch, pid)
        XCTAssertEqual(watches.map(\.path), [runDir], "armed at launch, before the tool is resumed")
        queue.sync { observer.started(session, pid: pid, outputFD: nil) }
        XCTAssertTrue(observer.isWatching(session))
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        // The event after OpenVPN's hook published it: the capture, then the watch ends.
        try openVPNAddsItsRoutes()
        queue.sync { watches[0].onChange() }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertTrue(watches[0].watch.cancelled)
        XCTAssertFalse(observer.isWatching(session))
        XCTAssertEqual(notices.count, 2)
    }

    /// `routes.env` published before the first event was handled: the first look when the job is tracked finds it.
    func testAPublicationBeforeTheFirstEvent() throws {
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        try openVPNAddsItsRoutes()
        queue.sync { observer.started(session, pid: pid, outputFD: nil) }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertFalse(observer.isWatching(session))
    }

    /// An event handled late never widens the window: the file's own time counts when it is earlier.
    func testALateEventCannotWidenTheWindow() throws {
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        try openVPNAddsItsRoutes()
        // Written `captureWindow` + 2 seconds before the event is handled.
        let old = Date().addingTimeInterval(-(SessionRoutes.captureWindow + 2)).timeIntervalSince1970
        var times = [timeval(tv_sec: Int(old), tv_usec: 0), timeval(tv_sec: Int(old), tv_usec: 0)]
        XCTAssertEqual(utimes(runDir + "/" + SessionRoutes.envName, &times), 0)
        queue.sync { observer.started(session, pid: pid, outputFD: nil) }
        XCTAssertEqual(SessionRoutes.imported(runDir: runDir), .captured([]), "too late: the capture is empty, and final")
        XCTAssertEqual(ledger, [])
        XCTAssertFalse(observer.isWatching(session))
        // Taken onto the clock, the file's time is the earlier one.
        let written = try XCTUnwrap(SessionRoutes.envWritten(runDir: runDir, observed: clock, clock: { self.clock }))
        XCTAssertLessThan(written, clock - SessionRoutes.captureWindow)
        XCTAssertEqual(SessionRoutes.envWritten(runDir: runDir, observed: 3, clock: { self.clock }), 3, "an earlier observation stays")
    }

    /// A table that cannot be read: again after `retryInterval`, while the window lasts; then the capture.
    func testAnUnreadableTableIsTriedAgain() throws {
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        try openVPNAddsItsRoutes()
        system.routesReadable = false
        queue.sync { observer.started(session, pid: pid, outputFD: nil) }
        XCTAssertEqual(timers.map(\.delay), [SessionRouteObserver.retryInterval])
        XCTAssertTrue(observer.isWatching(session))
        system.routesReadable = true
        clock += SessionRouteObserver.retryInterval
        queue.sync { timers[0].body() }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        // Past the window the capture is empty, and final.
        unlink(runDir + "/" + SessionRoutes.addedName)
        try SessionRoutes.setLedger([], runRoot: runRoot, uid: me, profileID: "acme")
        let other = SessionRouteObserver.Session(uid: me, profileID: "acme")
        queue.sync { observer.launching(other, runDir: runDir, pid: pid + 1) }
        XCTAssertFalse(observer.isWatching(other), "routes.before is written once: no second snapshot, no watch")
    }

    /// A snapshot that cannot be taken in time is none: no evidence, no watch, the start goes on.
    func testASlowSnapshotIsDropped() throws {
        system.readHook = { [unowned self] in self.clock += SessionRouteObserver.maxSnapshotTime + 0.1 }
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        XCTAssertNil(SessionRoutes.readBefore(runDir: runDir))
        XCTAssertEqual(watches.count, 0)
        XCTAssertFalse(observer.isWatching(session))
        system.readHook = {}
        system.routesReadable = false
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        XCTAssertNil(SessionRoutes.readBefore(runDir: runDir), "an unreadable table: none either")
        XCTAssertEqual(watches.count, 0)
    }

    /// A start that fails after the snapshot: the watch ends. The end of a session imports what its capture fixed; an
    /// adoption only imports, it never captures.
    func testTheEndAbandonAndAdoption() throws {
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        queue.sync { observer.abandoned(session, pid: pid) }
        XCTAssertTrue(watches[0].watch.cancelled)
        XCTAssertFalse(observer.isWatching(session))
        // An adopted tool whose hook ran but whose capture never came: nothing is captured now.
        try openVPNAddsItsRoutes()
        queue.sync { observer.adopted(session, runDir: runDir, pid: pid) }
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        XCTAssertEqual(ledger, [])
        // A capture fixed earlier is imported at the end (a record lost meanwhile comes back).
        XCTAssertEqual(
            SessionRoutes.capture(runDir: runDir, launch: pid, envSeen: SessionRoutes.bootClock(), routes: { self.system.table }, states: { nil }),
            .captured([SessionRoutesTests.excluded, SessionRoutesTests.server]))
        queue.sync { observer.ended(session, runDir: runDir, pid: pid, outputFD: nil) }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        // Another launch's capture is never imported.
        try SessionRoutes.setLedger([], runRoot: runRoot, uid: me, profileID: "acme")
        queue.sync { observer.ended(session, runDir: runDir, pid: pid + 1, outputFD: nil) }
        XCTAssertEqual(ledger, [])
    }

    /// The repair a client asks for: a running profile's routes are left alone, a request that waited too long does
    /// nothing, a dead recorded route is removed.
    func testTheRepair() throws {
        try SessionRoutes.setLedger([SessionRoutesTests.server], runRoot: runRoot, uid: me, profileID: "acme")
        system.table.append(SessionRoutesTests.kernel(SessionRoutesTests.server))
        system.states = SessionRoutesTests.elsewhere
        system.table.removeAll { $0.network == IPNetwork("192.168.1.0/24")! || $0.network.prefixLength == 0 }
        system.table += [
            KernelRoute(network: IPNetwork("0.0.0.0/0")!, gateway: IPAddress("172.30.1.1"), interface: "en0"),
            KernelRoute(network: IPNetwork("172.30.1.0/24")!, interface: "en0")
        ]
        let running = queue.sync {
            observer.repair(uid: me, profileID: "acme", running: ["ACME"], received: clock, timeout: 3, acknowledged: nil)
        }
        XCTAssertEqual(running.keptRoutes?.map(\.reason), [KeptRoute.Reason.sessionRunning])
        let late = queue.sync {
            observer.repair(uid: me, profileID: "acme", running: [], received: clock - 3, timeout: 3, acknowledged: nil)
        }
        XCTAssertFalse(late.ok)
        XCTAssertEqual(system.log, [])
        let done = queue.sync { observer.repair(uid: me, profileID: "acme", running: [], received: clock, timeout: 3, acknowledged: nil) }
        XCTAssertEqual(done.removedRoutes, [SessionRoutesTests.server.serverRoute])
        XCTAssertEqual(system.log.count, 1)
        XCTAssertEqual(ledger, [])
        XCTAssertFalse(queue.sync { observer.repair(uid: me, profileID: "../x", running: [], received: clock, timeout: 3, acknowledged: nil) }.ok)
    }

    #if os(macOS)
    /// With the Mac's own watch: `routes.env` renamed into the directory, as OpenVPN's hook does, is seen and captured.
    func testARenameIntoTheDirectoryWithTheRealWatch() throws {
        let recorded = expectation(description: "recorded")
        recorded.assertForOverFulfill = false
        let system = self.system!
        var environment = SessionRouteObserver.Environment.mac(queue: queue) { if $0.hasPrefix("recorded") { recorded.fulfill() } }
        environment.system = { system }
        let observer = SessionRouteObserver(runRoot: runRoot, queue: queue, environment: environment)
        queue.sync { observer.launching(session, runDir: runDir, pid: pid) }
        queue.sync { observer.started(session, pid: pid, outputFD: nil) }
        XCTAssertTrue(queue.sync { observer.isWatching(session) })
        try openVPNAddsItsRoutes()
        wait(for: [recorded], timeout: 5)
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertFalse(queue.sync { observer.isWatching(session) })
    }
    #endif
}
