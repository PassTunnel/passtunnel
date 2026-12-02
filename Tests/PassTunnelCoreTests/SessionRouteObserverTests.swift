import Foundation
import XCTest

@testable import PassTunnelShared

/// The Mac helper's orchestration of #325 (`SessionRouteObserver`, which `Supervisor` calls): the snapshot and the watch
/// before the tool runs, the capture from a look or a change event on the record queue, the window from when
/// `routes.env` was written, the import at the end or an adoption, the repair with its last step on the lifecycle queue.
/// The table is `FakeOpenConnectSystem`'s, the watch and the timer fakes (a real `DirectoryWatch` on the Mac in one
/// test), the monotonic clock a fixture; files go to a temporary run root.
final class SessionRouteObserverTests: XCTestCase {
    var base = ""
    var runRoot: String { base + "/run" }
    var runDir: String { runRoot + "/\(me)/acme" }
    let me = geteuid()
    let pid: pid_t = 4242
    var session: SessionRouteObserver.Session { .init(uid: me, profileID: "acme") }
    /// The helper's queue, on which sessions start and stop.
    let lifecycle = DispatchQueue(label: "observer-test-lifecycle")
    /// The record queue.
    let records = DispatchQueue(label: "observer-test-records")
    var system: FakeOpenConnectSystem!
    var clock: TimeInterval = 1000
    /// How far the wall clock was set since the launch.
    var shift: TimeInterval = 0
    var watches: [(path: String, onChange: () -> Void, watch: FakeWatch)] = []
    var watchable = true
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
        observer = SessionRouteObserver(runRoot: runRoot, lifecycleQueue: lifecycle, environment: environment())
    }

    func environment() -> SessionRouteObserver.Environment {
        let system = self.system!
        var environment = SessionRouteObserver.Environment(
            system: { system },
            watch: { [unowned self] path, queue, onChange in
                guard self.watchable else { return nil }
                let watch = FakeWatch()
                self.watches.append((path, onChange, watch))
                // As the kernel does: the registration, then a look, on the record queue.
                queue.async(execute: onChange)
                return watch
            },
            after: { [unowned self] delay, body in self.timers.append((delay, body)) })
        environment.clock = { [unowned self] in self.clock }
        environment.now = { [unowned self] in Date().addingTimeInterval(self.shift) }
        environment.notice = { [unowned self] in self.notices.append($0) }
        environment.recordQueue = records
        return environment
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(atPath: base)
    }

    var ledger: [SessionRoutes.Route] { SessionRoutes.ledger(runRoot: runRoot, uid: me, profileID: "acme") }

    /// Waits until the record queue has done what was given to it.
    func drain() { records.sync {} }

    func launch() {
        lifecycle.sync { observer.launching(session, runDir: runDir, pid: pid) }
        drain()
    }

    func start() {
        lifecycle.sync { observer.started(session, pid: pid, outputFD: nil) }
        drain()
    }

    /// What OpenVPN does once it runs: adds its routes, then its hook publishes `routes.env` (written, then renamed in).
    func openVPNAddsItsRoutes() throws {
        system.table += [SessionRoutesTests.kernel(SessionRoutesTests.excluded), SessionRoutesTests.kernel(SessionRoutesTests.server)]
        // As the hook writes it: the launch identifier of the snapshot it found, then the route variables.
        let id = SessionRoutes.readBefore(runDir: runDir)?.launchID.map { "passtunnel_launch=\($0)\n" } ?? ""
        try HelperCore.writeNewFile(runDir + "/.routes.env.new", Data((id + SessionRoutesTests.env).utf8), mode: 0o600)
        XCTAssertEqual(rename(runDir + "/.routes.env.new", runDir + "/" + SessionRoutes.envName), 0)
    }

    /// The snapshot and the watch come before the tool runs; nothing is captured before `routes.env`; the change event
    /// captures on the record queue and ends the watch.
    func testTheWatchIsArmedBeforeTheToolRuns() throws {
        launch()
        XCTAssertEqual(SessionRoutes.readBefore(runDir: runDir)?.launch, pid)
        XCTAssertEqual(watches.map(\.path), [runDir], "armed at launch, before the tool is resumed")
        start()
        XCTAssertTrue(observer.isWatching(session))
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        try openVPNAddsItsRoutes()
        records.sync { watches[0].onChange() }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertTrue(watches[0].watch.cancelled)
        XCTAssertFalse(observer.isWatching(session))
        XCTAssertEqual(notices.count, 2)
    }

    /// `routes.env` published before the watch's registration came through: the look at registration finds it, with no
    /// event and before the job is even tracked.
    func testAPublicationBeforeRegistration() throws {
        records.suspend()
        lifecycle.sync { observer.launching(session, runDir: runDir, pid: pid) }
        try openVPNAddsItsRoutes()
        records.resume()
        drain()
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertFalse(observer.isWatching(session))
    }

    /// A directory that cannot be watched: no observation for the launch at all, and it says so.
    func testAWatchThatCannotBeArmedObservesNothing() throws {
        watchable = false
        launch()
        XCTAssertFalse(observer.isWatching(session))
        XCTAssertTrue(notices.contains { $0.contains("cannot be watched") }, "\(notices)")
        try openVPNAddsItsRoutes()
        start()
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        XCTAssertEqual(ledger, [])
    }

    /// An event handled late never widens the window: the file's own time counts when it is earlier.
    func testALateEventCannotWidenTheWindow() throws {
        launch()
        try openVPNAddsItsRoutes()
        // Written `captureWindow` + 2 seconds before the event is handled.
        let old = Date().addingTimeInterval(-(SessionRoutes.captureWindow + 2)).timeIntervalSince1970
        var times = [timeval(tv_sec: Int(old), tv_usec: 0), timeval(tv_sec: Int(old), tv_usec: 0)]
        XCTAssertEqual(utimes(runDir + "/" + SessionRoutes.envName, &times), 0)
        start()
        XCTAssertEqual(SessionRoutes.imported(runDir: runDir), .captured([]), "too late: the capture is empty, and final")
        XCTAssertEqual(ledger, [])
        XCTAssertFalse(observer.isWatching(session))
        let written = try XCTUnwrap(SessionRoutes.envWritten(runDir: runDir, observed: clock, clock: { self.clock }))
        XCTAssertLessThan(written, clock - SessionRoutes.captureWindow)
        XCTAssertEqual(SessionRoutes.envWritten(runDir: runDir, observed: 3, clock: { self.clock }), 3, "an earlier observation stays")
    }

    /// The wall clock set since the launch: the file's time proves nothing, the capture is empty.
    func testAClockSetSinceTheLaunchCapturesNothing() throws {
        launch()
        try openVPNAddsItsRoutes()
        shift = -30
        start()
        XCTAssertEqual(SessionRoutes.imported(runDir: runDir), .captured([]))
        XCTAssertEqual(ledger, [])
    }

    /// A table that cannot be read: again after `retryInterval`, while the window lasts; then the capture.
    func testAnUnreadableTableIsTriedAgain() throws {
        launch()
        try openVPNAddsItsRoutes()
        system.routesReadable = false
        start()
        XCTAssertEqual(timers.map(\.delay).first, SessionRouteObserver.retryInterval)
        XCTAssertTrue(observer.isWatching(session))
        system.routesReadable = true
        clock += SessionRouteObserver.retryInterval
        records.sync { timers[0].body() }
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        XCTAssertFalse(observer.isWatching(session))
    }

    /// A snapshot that stalls (here its reading of the table): the start goes on after `maxSnapshotTime`, and the
    /// snapshot is never published, also once the reading is over. No watch either.
    func testAStalledSnapshotIsNeverPublished() throws {
        system.readHook = { Thread.sleep(forTimeInterval: 1.2) }
        let start = Date()
        lifecycle.sync { observer.launching(session, runDir: runDir, pid: pid) }
        XCTAssertLessThan(Date().timeIntervalSince(start), SessionRouteObserver.maxSnapshotTime + 0.4, "the start waited no longer")
        XCTAssertEqual(watches.count, 0)
        XCTAssertFalse(observer.isWatching(session))
        Thread.sleep(forTimeInterval: 1.4)
        XCTAssertNil(SessionRoutes.readBefore(runDir: runDir), "late: not published")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: runDir).filter { $0.hasPrefix(".routes.before") }, [])
        system.readHook = {}
        system.routesReadable = false
        lifecycle.sync { observer.launching(session, runDir: runDir, pid: pid) }
        XCTAssertNil(SessionRoutes.readBefore(runDir: runDir), "an unreadable table: none either")
    }

    /// A start that fails after the snapshot: the watch ends. The end of a session only ends the watch (its capture was
    /// recorded when it was made). An adoption imports, from the files opened right away (so a clean-up after it cannot
    /// take them), only a capture of that launch, and never captures.
    func testTheEndAbandonAndAdoption() throws {
        launch()
        lifecycle.sync { observer.abandoned(session, pid: pid) }
        XCTAssertTrue(watches[0].watch.cancelled)
        XCTAssertFalse(observer.isWatching(session))
        try openVPNAddsItsRoutes()
        // No capture there: an adoption creates none.
        lifecycle.sync { observer.adopted(session, runDir: runDir, pid: pid) }
        drain()
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName))
        XCTAssertEqual(ledger, [])
        let launchID = try XCTUnwrap(SessionRoutes.readBefore(runDir: runDir)?.launchID)
        let dir = try XCTUnwrap(EvidenceDirectory(path: runDir))
        XCTAssertEqual(
            SessionRoutes.capture(
                in: dir, launch: pid, launchID: launchID, envSeen: SessionRoutes.bootClock(), routes: { self.system.table }, states: { nil }),
            .captured([SessionRoutesTests.excluded, SessionRoutesTests.server]))
        // The record queue busy, and the directory cleaned up right after the adoption: the import still has its files.
        let busy = DispatchSemaphore(value: 0)
        records.async { busy.wait() }
        lifecycle.sync { observer.adopted(session, runDir: runDir, pid: pid) }
        try FileManager.default.removeItem(atPath: runDir)
        XCTAssertEqual(ledger, [], "not yet: the record queue is busy, and the adoption went on")
        busy.signal()
        drain()
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        // The end of a session: the watch ends, nothing is read.
        lifecycle.sync { observer.ended(session, pid: pid) }
    }

    /// A capture never mixes launches. Launch A's directory is replaced at the same path by launch B's (A ended, the
    /// helper made B's), and B's hook publishes `routes.env`; A's change handler, still to run, reads and writes only A's
    /// directory, through the descriptor opened at A's launch: nothing is published into B's directory, and nothing of
    /// the mix enters the records. An import checks the launch identifier the capture carries.
    func testACaptureNeverMixesLaunches() throws {
        launch()
        let pidB = pid + 1
        let watchA = try XCTUnwrap(watches.first)
        // A's directory goes; B's is made at the same path, with its own snapshot, and B's hook runs.
        try FileManager.default.removeItem(atPath: runDir)
        try FileManager.default.createDirectory(atPath: runDir, withIntermediateDirectories: true)
        XCTAssertTrue(SessionRoutes.writeBefore(system.table, runDir: runDir, launch: pidB, launchID: SessionRoutes.newLaunchID()))
        try openVPNAddsItsRoutes()
        records.sync { watchA.onChange() }
        XCTAssertFalse(FileManager.default.fileExists(atPath: runDir + "/" + SessionRoutes.addedName), "nothing into B's directory")
        XCTAssertEqual(ledger, [])
        // A capture that carries another launch's identifier is that launch's: not imported for this one.
        let dir = try XCTUnwrap(EvidenceDirectory(path: runDir))
        let idB = try XCTUnwrap(SessionRoutes.readBefore(dir)?.launchID)
        XCTAssertTrue(try dir.publish("id 0123abcd\n10.1.0.0/16 192.168.1.1 en0\nend\n", as: SessionRoutes.addedName))
        XCTAssertEqual(SessionRoutes.imported(dir, launchID: idB), .impossible)
        XCTAssertEqual(SessionRoutes.importCaptured(dir, uid: me, profileID: "acme", runRoot: runRoot, launch: pidB), .impossible)
        XCTAssertEqual(ledger, [])
    }

    /// The capture is published under one name at every moment (a rename that never replaces), so a crash cannot leave
    /// two links of it; a second publication finds it there and changes nothing.
    func testThePublicationLeavesOneName() throws {
        let dir = try XCTUnwrap(EvidenceDirectory(path: runDir))
        XCTAssertTrue(try dir.publish("end\n", as: SessionRoutes.addedName))
        XCTAssertEqual(dir.status(SessionRoutes.addedName)?.st_nlink, 1)
        XCTAssertFalse(try dir.publish("10.1.0.0/16 192.168.1.1 en0\nend\n", as: SessionRoutes.addedName))
        XCTAssertEqual(dir.text(SessionRoutes.addedName, maxBytes: 100), "end\n")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: runDir).filter { $0.hasSuffix(".new") }, [])
        // A directory others may write into, or a link to one, is no evidence directory.
        let open = base + "/open"
        try FileManager.default.createDirectory(atPath: open, withIntermediateDirectories: true)
        XCTAssertEqual(chmod(open, 0o777), 0)
        XCTAssertNil(EvidenceDirectory(path: open))
        XCTAssertEqual(symlink(runDir, base + "/link"), 0)
        XCTAssertNil(EvidenceDirectory(path: base + "/link"))
    }

    /// The session ends while its capture is still under way on the record queue: the session log's copy stays open for
    /// the note the capture writes (the records are full), and closes only after it, so no other file that reuses the
    /// number can get the line.
    func testTheLogCopyOutlivesACaptureUnderWay() throws {
        let full = (0..<256).map { SessionRoutesTests.route("10.30.\($0 / 200).\($0 % 200 + 1)/32", "192.168.1.1") }
        try SessionRoutes.setLedger(full, runRoot: runRoot, uid: me, profileID: "acme")
        launch()
        try openVPNAddsItsRoutes()
        let entered = DispatchSemaphore(value: 0)
        let release = DispatchSemaphore(value: 0)
        system.readHook = {
            entered.signal()
            release.wait()
        }
        var fds: [Int32] = [-1, -1]
        XCTAssertEqual(pipe(&fds), 0)
        lifecycle.sync { observer.started(session, pid: pid, outputFD: fds[1]) }
        XCTAssertEqual(entered.wait(timeout: .now() + 5), .success, "the capture is reading the table")
        close(fds[1])  // the helper's own copy goes with the job
        lifecycle.sync { observer.ended(session, pid: pid) }
        release.signal()
        drain()
        system.readHook = {}
        var text = ""
        var buffer = [UInt8](repeating: 0, count: 4096)
        while true {
            let n = read(fds[0], &buffer, buffer.count)
            if n <= 0 { break }
            text += String(decoding: buffer[0..<n], as: UTF8.self)
        }
        close(fds[0])
        XCTAssertTrue(text.contains("are not recorded (the records are full)"), text)
        XCTAssertTrue(text.hasSuffix("\n"), "written whole, then the copy closed (the read saw its end)")
    }

    func repair(received: TimeInterval? = nil, running: @escaping () -> Set<String> = { [] }) -> HelperResponse {
        let answered = expectation(description: "answered")
        var response = HelperResponse(ok: false)
        observer.repair(
            uid: me, profileID: "acme", received: received ?? clock, timeout: 3, acknowledged: nil, running: running,
            reply: {
                response = $0
                answered.fulfill()
            })
        wait(for: [answered], timeout: 5)
        return response
    }

    /// The repair a client asks for, on the record queue: a running profile's routes are left alone (asked on the
    /// lifecycle queue, and again right before the delete, which runs there), a request that waited too long does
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
        let lifecycle = self.lifecycle
        XCTAssertEqual(repair(running: { ["acme"] }).keptRoutes?.map(\.reason), [KeptRoute.Reason.sessionRunning])
        XCTAssertFalse(repair(received: clock - 3).ok)
        XCTAssertEqual(system.log, [])
        // A session of the profile that starts while the repair reads: kept, checked again right before the delete.
        var reads = 0
        var startedMeanwhile = false
        system.readHook = {
            reads += 1
            if reads == 1 { startedMeanwhile = true }
        }
        let meanwhile = repair(running: {
            dispatchPrecondition(condition: .onQueue(lifecycle))
            return startedMeanwhile ? ["acme"] : []
        })
        XCTAssertEqual(meanwhile.keptRoutes?.map(\.reason), [KeptRoute.Reason.sessionRunning])
        XCTAssertEqual(system.log, [])
        system.readHook = {}
        let done = repair()
        XCTAssertEqual(done.removedRoutes, [SessionRoutesTests.server.serverRoute])
        XCTAssertEqual(system.log.count, 1)
        XCTAssertEqual(ledger, [])
        let invalid = expectation(description: "invalid")
        observer.repair(uid: me, profileID: "../x", received: clock, timeout: 3, acknowledged: nil, running: { [] }) {
            XCTAssertFalse($0.ok)
            invalid.fulfill()
        }
        wait(for: [invalid], timeout: 5)
    }

    #if os(macOS)
    /// With the Mac's own watch: `routes.env` renamed into the directory, as OpenVPN's hook does, is seen and captured.
    func testARenameIntoTheDirectoryWithTheRealWatch() throws {
        let recorded = expectation(description: "recorded")
        recorded.assertForOverFulfill = false
        let system = self.system!
        var environment = SessionRouteObserver.Environment.mac { if $0.hasPrefix("recorded") { recorded.fulfill() } }
        environment.system = { system }
        let observer = SessionRouteObserver(runRoot: runRoot, lifecycleQueue: lifecycle, environment: environment)
        lifecycle.sync { observer.launching(session, runDir: runDir, pid: pid) }
        lifecycle.sync { observer.started(session, pid: pid, outputFD: nil) }
        SessionRoutes.recordQueue.sync {}
        XCTAssertTrue(observer.isWatching(session))
        try openVPNAddsItsRoutes()
        wait(for: [recorded], timeout: 5)
        XCTAssertEqual(ledger, [SessionRoutesTests.excluded, SessionRoutesTests.server])
        SessionRoutes.recordQueue.sync {}
        XCTAssertFalse(observer.isWatching(session))
    }
    #endif
}
