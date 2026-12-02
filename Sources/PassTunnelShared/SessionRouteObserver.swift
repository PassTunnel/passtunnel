import Foundation

/// The Mac helper's part of #325 for the OpenVPN sessions it starts (`Supervisor` in PassTunnelHelper calls it; the
/// system parts are injected, so tests run it on fakes): the snapshot right before the tool is resumed, the watch on
/// the session directory armed then too, the capture once the route-up hook published `routes.env`, the import at
/// the session's end or an adoption, and the repair a client asks for. Everything is best effort and bounded: a step
/// that fails or takes too long leaves the session as it would be without it, with no record.
///
/// Two queues. The helper's own (`lifecycleQueue`), on which its sessions start and stop, calls `launching`, `started`,
/// `abandoned`, `ended` and `adopted`; of these only `launching` waits, at most `maxSnapshotTime`, and none touches a
/// record. Everything else (change events, the capture, the records, the import, the repair) runs on
/// `Environment.recordQueue`; only the last step of a repair's delete runs on `lifecycleQueue` (`repair`), so no start or
/// stop comes in between.
public final class SessionRouteObserver: @unchecked Sendable {
    public struct Session: Hashable, Sendable {
        public var uid: uid_t
        public var profileID: String

        public init(uid: uid_t, profileID: String) {
            self.uid = uid
            self.profileID = profileID
        }
    }

    /// What the observer reads and how it waits; replaced in tests.
    public struct Environment {
        /// The routing table and interfaces (`MacOpenConnectSystem` on the Mac).
        public var system: () -> OpenConnectSystem
        /// Watches a directory and calls back on `queue` once registered and after each change; nil when it cannot. The
        /// returned object ends the watch when released or cancelled (`DirectoryWatch` on the Mac).
        public var watch: (_ path: String, _ queue: DispatchQueue, _ onChange: @escaping () -> Void) -> Cancellable?
        /// The monotonic clock deadlines and the capture's window are measured on.
        public var clock: () -> TimeInterval = SessionRoutes.bootClock
        public var now: () -> Date = Date.init
        /// Runs `body` on `recordQueue` after `delay` seconds.
        public var after: (_ delay: TimeInterval, _ body: @escaping () -> Void) -> Void
        /// What the observer has to say (a route recorded or removed, records full, a watch that could not be armed).
        public var notice: (String) -> Void = { _ in }
        /// Where the record keeping runs (`SessionRoutes.recordQueue`).
        public var recordQueue = SessionRoutes.recordQueue

        public init(
            system: @escaping () -> OpenConnectSystem, watch: @escaping (String, DispatchQueue, @escaping () -> Void) -> Cancellable?,
            after: @escaping (TimeInterval, @escaping () -> Void) -> Void
        ) {
            self.system = system
            self.watch = watch
            self.after = after
        }
    }

    public protocol Cancellable: AnyObject {
        func cancel()
    }

    /// The longest the snapshot may take, all of it (reading the table, writing and publishing the file): a slower one is
    /// never published (no record), so the tool's start is never held up for longer.
    public static let maxSnapshotTime: TimeInterval = 0.5
    /// How soon a capture that could not read the table is tried again, within its window.
    public static let retryInterval: TimeInterval = 0.5
    /// How far the wall clock may move against the monotonic one between the launch and the capture: further, and the
    /// file's own time says nothing of when the hook ran (a clock set back), so the capture is empty.
    public static let maxClockShift: TimeInterval = 1

    let core: HelperCore
    let lifecycleQueue: DispatchQueue
    let environment: Environment
    var queue: DispatchQueue { environment.recordQueue }

    struct Watched {
        var pid: pid_t
        var runDir: String
        /// The launch's directory, opened and checked at the launch: every read and publication of its capture goes
        /// through it, never the path, which a later launch's directory may take.
        var dir: EvidenceDirectory
        /// The launch's identifier, in its snapshot and its capture.
        var launchID: String
        var watch: Cancellable?
        /// The wall clock less the monotonic one at the launch.
        var clockOffset: TimeInterval
        /// When `routes.env` counts as written (`SessionRoutes.envWritten`), once seen.
        var envSeen: TimeInterval?
        /// The observer's own copy of the session log's descriptor: closed only once nothing holds it any more, so a note
        /// written on the record queue never goes through a number that was closed and reused meanwhile.
        var outputFD: OwnedDescriptor?
    }

    private let lock = NSLock()
    /// The sessions whose capture is still to come, by session.
    private var watched: [Session: Watched] = [:]

    public init(runRoot: String, lifecycleQueue: DispatchQueue, environment: Environment) {
        core = HelperCore(runRoot: runRoot)
        self.lifecycleQueue = lifecycleQueue
        self.environment = environment
    }

    private func locked<T>(_ body: () -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        return body()
    }

    /// Whether `session`'s capture is still being waited for.
    public func isWatching(_ session: Session) -> Bool { locked { watched[session] != nil } }

    // MARK: a session's life

    /// Right before the verified tool (`pid`) is resumed: the snapshot (`SessionRoutes.snapshot`: at most
    /// `SessionRoutes.maxBeforeRoutes` entries, all of it within `maxSnapshotTime`, else never published), and, once it
    /// is there, the watch on `runDir`, armed now, before the tool runs, and looked through once it is registered. A
    /// watch that cannot be armed means no observation for the launch at all. Never throws; waits at most
    /// `maxSnapshotTime`.
    public func launching(_ session: Session, runDir: String, pid: pid_t) {
        let system = environment.system()
        let launchID = SessionRoutes.newLaunchID()
        guard let dir = EvidenceDirectory(path: runDir) else {
            return environment.notice("not observing \(session.profileID) of uid \(session.uid): its directory cannot be opened as one")
        }
        guard
            SessionRoutes.snapshot(
                within: Self.maxSnapshotTime, in: dir, launch: pid, launchID: launchID,
                read: { [system] in system.sessionRoutes(limit: SessionRoutes.maxBeforeRoutes) })
        else { return }
        let offset = environment.now().timeIntervalSince1970 - environment.clock()
        locked { watched[session] = Watched(pid: pid, runDir: runDir, dir: dir, launchID: launchID, clockOffset: offset) }
        guard let watch = environment.watch(runDir, queue, { [weak self] in self?.changed(session, pid: pid) }) else {
            locked { watched[session] = nil }
            environment.notice("not observing \(session.profileID) of uid \(session.uid): its directory cannot be watched")
            return
        }
        let kept = locked { () -> Bool in
            guard watched[session]?.pid == pid else { return false }
            watched[session]?.watch = watch
            return true
        }
        if !kept { watch.cancel() }
    }

    /// The tool was resumed and its job is tracked: its log for what the records say (the observer's own copy), and one
    /// more look, on the record queue.
    public func started(_ session: Session, pid: pid_t, outputFD: Int32?) {
        let copy = outputFD.map { fcntl($0, F_DUPFD_CLOEXEC, 0) }.flatMap { $0 >= 0 ? OwnedDescriptor($0) : nil }
        // A copy not kept closes with its last reference, here.
        locked {
            if watched[session]?.pid == pid { watched[session]?.outputFD = copy }
        }
        queue.async { [weak self] in self?.changed(session, pid: pid) }
    }

    /// The start failed after `launching`: the watch ends, nothing is recorded.
    public func abandoned(_ session: Session, pid: pid_t) {
        stopWatching(session, pid: pid)
    }

    /// A change in `session`'s directory (or a look): once `routes.env` is there, the capture (`SessionRoutes.observe`)
    /// within `SessionRoutes.captureWindow` of when it was written; again every `retryInterval` while the table cannot be
    /// read and the window lasts. The watch ends with the capture. On the record queue.
    func changed(_ session: Session, pid: pid_t) {
        dispatchPrecondition(condition: .onQueue(queue))
        guard let job = locked({ watched[session] }), job.pid == pid else { return }
        guard SessionRoutes.readBefore(job.dir)?.launchID == job.launchID else { return stopWatching(session, pid: pid) }
        let clock = environment.clock
        guard
            var seen = job.envSeen ?? SessionRoutes.envWritten(job.dir, observed: clock(), clock: clock, now: environment.now)
        else { return }
        // The wall clock moved against the monotonic one since the launch: the file's time proves nothing (too late).
        if abs(environment.now().timeIntervalSince1970 - clock() - job.clockOffset) > Self.maxClockShift {
            seen = min(seen, clock() - SessionRoutes.captureWindow - 1)
        }
        locked { watched[session]?.envSeen = seen }
        let observation = SessionRoutes.observe(
            in: job.dir, uid: session.uid, profileID: session.profileID, runRoot: core.runRoot, system: environment.system(),
            launch: pid, launchID: job.launchID, envSeen: seen, clock: clock, now: environment.now)
        if report(observation, session: session, outputFD: job.outputFD) { return stopWatching(session, pid: pid) }
        environment.after(Self.retryInterval) { [weak self] in self?.changed(session, pid: pid) }
    }

    /// The session ended (or the helper stops it): the watch ends. Nothing else: a capture is recorded when it is made
    /// (`changed`, through the launch's own directory, also when it is still under way now), so nothing of the session
    /// directory, which its clean-up removes next, is needed any more.
    public func ended(_ session: Session, pid: pid_t?) {
        if let pid { stopWatching(session, pid: pid) }
    }

    /// A tool adopted from an earlier helper, or one that ended while no helper ran: import only, never a capture. Its
    /// snapshot and capture are opened now, through its directory opened and checked now, before anything can clean the
    /// directory up; they are read and the capture recorded on the record queue (`SessionRoutes.parseCapture`): only a capture
    /// that carries its snapshot's launch identifier, of `pid`'s launch.
    public func adopted(_ session: Session, runDir: String, pid: pid_t?) {
        guard let dir = EvidenceDirectory(path: runDir) else { return }
        let flags = O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC
        let before = openat(dir.fd, SessionRoutes.beforeName, flags)
        let added = openat(dir.fd, SessionRoutes.addedName, flags)
        guard before >= 0, added >= 0 else {
            if before >= 0 { close(before) }
            if added >= 0 { close(added) }
            return
        }
        let runRoot = core.runRoot
        queue.async { [weak self] in
            defer {
                close(before)
                close(added)
            }
            guard let snapshot = EvidenceDirectory.read(before, maxBytes: SessionRoutes.maxBeforeBytes).flatMap(SessionRoutes.parseSnapshot),
                let text = EvidenceDirectory.read(added, maxBytes: SessionRoutes.maxBeforeBytes)
            else { return }
            if let recorded = snapshot.launch, let pid, recorded != pid { return }
            let observation = SessionRoutes.record(
                SessionRoutes.parseCapture(text, launchID: snapshot.launchID), uid: session.uid, profileID: session.profileID,
                runRoot: runRoot)
            self?.report(observation, session: session, outputFD: nil)
        }
    }

    private func stopWatching(_ session: Session, pid: pid_t) {
        let job = locked { () -> Watched? in
            guard watched[session]?.pid == pid else { return nil }
            return watched.removeValue(forKey: session)
        }
        job?.watch?.cancel()
        // The log's copy closes with its last reference: a change handler still running keeps it open until it is done.
    }

    /// Says what was recorded; false while there is nothing to tell yet.
    @discardableResult
    private func report(_ observation: SessionRoutes.Observation, session: Session, outputFD: OwnedDescriptor?) -> Bool {
        guard case .recorded(let routes, let refused) = observation else { return observation == .impossible }
        for route in routes { environment.notice("recorded \(route), added by \(session.profileID) of uid \(session.uid)") }
        if !refused.isEmpty {
            environment.notice("\(refused.count) routes of \(session.profileID) of uid \(session.uid) not recorded: the records are full")
            Self.writeLine(
                "PassTunnel helper: \(refused.count) routes this session added are not recorded (the records are full), so they are never removed automatically",
                to: outputFD?.fd)
        }
        return true
    }

    /// One line of a session's log (none without one). Not "PassTunnel: ", which `VPNLog.isFatal` reads as a failed start.
    static func writeLine(_ line: String, to fd: Int32?) {
        guard let fd else { return }
        let text = line + "\n"
        _ = text.withCString { write(fd, $0, strlen($0)) }
    }

    // MARK: the repair

    /// `removeSessionRoutes` from `uid`, on the record queue: removes the routes of `uid`'s records that lead nowhere
    /// now (`HelperCore.repairRecordedRoutes`), all within `timeout` (at most `HelperRequest.maxRouteRepairTimeout`) of
    /// `received`, the request's arrival on `environment.clock`, and calls `reply` there. `running`: the user's profiles
    /// whose session runs or starts, left alone; asked on `lifecycleQueue`, once at the start and again right before
    /// each delete, which runs there too (the final preflight, the command and its check), so no start or stop comes in
    /// between. A request whose time is up is answered without doing anything.
    public func repair(
        uid: uid_t, profileID: String, received: TimeInterval, timeout: TimeInterval, acknowledged: String?,
        running: @escaping () -> Set<String>, reply: @escaping (HelperResponse) -> Void
    ) {
        queue.async { [self] in
            guard HelperCore.isValidProfileID(profileID) else { return reply(.failure(HelperCore.Failure.invalidProfileID(profileID))) }
            let deadline = received + min(timeout, HelperRequest.maxRouteRepairTimeout)
            guard deadline - environment.clock() > 0.2 else { return reply(.failure("The request waited too long.")) }
            if let acknowledged { SessionRoutes.acknowledgeNotRecorded(acknowledged, runRoot: core.runRoot, uid: uid) }
            let lifecycle = lifecycleQueue
            let outcome = core.repairRecordedRoutes(
                uid: uid, first: profileID, running: lifecycle.sync(execute: running), system: environment.system(), deadline: deadline,
                clock: environment.clock, serialize: { body in lifecycle.sync(execute: body) },
                isRunning: { [core] profile in
                    running().contains { SessionRoutes.sameRecord($0, profile, runRoot: core.runRoot, uid: uid) }
                })
            for (profile, route) in outcome.removed {
                environment.notice("removed \(route), added by \(profile) of uid \(uid): it led nowhere")
            }
            if outcome.recordFailed { environment.notice("a route record of uid \(uid) could not be rewritten; the old one stays") }
            reply(HelperCore.repairResponse(outcome, notRecorded: SessionRoutes.notRecorded(runRoot: core.runRoot, uid: uid)))
        }
    }
}

#if os(macOS)
extension DirectoryWatch: SessionRouteObserver.Cancellable {}

extension SessionRouteObserver.Environment {
    /// The Mac's: `MacOpenConnectSystem`, `DirectoryWatch`, the record queue's own timer.
    public static func mac(notice: @escaping (String) -> Void) -> Self {
        let queue = SessionRoutes.recordQueue
        var environment = Self(
            system: { MacOpenConnectSystem() }, watch: { DirectoryWatch(path: $0, queue: $1, onChange: $2) },
            after: { delay, body in queue.asyncAfter(deadline: .now() + delay, execute: body) })
        environment.notice = notice
        return environment
    }
}
#endif

/// A file descriptor closed when its last reference goes (`SessionRouteObserver.Watched.outputFD`).
public final class OwnedDescriptor: @unchecked Sendable {
    public let fd: Int32

    public init(_ fd: Int32) { self.fd = fd }

    deinit { close(fd) }
}
