import Foundation

/// The Mac helper's part of #325 for the OpenVPN sessions it starts (`Supervisor` in PassTunnelHelper calls it; the
/// system parts are injected, so tests run it on fakes): the snapshot right before the tool is resumed, the watch on
/// the session directory armed then too, the capture once the route-up hook published `routes.env`, the import at
/// the session's end or an adoption, and the repair a client asks for. Everything is best effort and bounded: a step
/// that fails or takes too long leaves the session as it would be without it, with no record.
///
/// Not thread-safe: every call, and every change event (`watch`), runs on the one queue the helper serializes its
/// sessions on.
public final class SessionRouteObserver {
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
        /// Watches a directory and calls back on `queue` after each change; nil when it cannot. The returned object ends
        /// the watch when released or cancelled (`DirectoryWatch` on the Mac).
        public var watch: (_ path: String, _ queue: DispatchQueue, _ onChange: @escaping () -> Void) -> Cancellable?
        /// The monotonic clock deadlines and the capture's window are measured on.
        public var clock: () -> TimeInterval = SessionRoutes.bootClock
        public var now: () -> Date = Date.init
        /// Runs `body` on `queue` after `delay` seconds.
        public var after: (_ delay: TimeInterval, _ body: @escaping () -> Void) -> Void
        /// What the observer has to say (a route recorded or removed, records full), for the helper's log.
        public var notice: (String) -> Void = { _ in }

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

    /// The longest the snapshot's reading of the table may take: a slower one is dropped (no record), so the tool's
    /// start is never held up for longer.
    public static let maxSnapshotTime: TimeInterval = 0.5
    /// How soon a capture that could not read the table is tried again, within its window.
    public static let retryInterval: TimeInterval = 0.5

    let core: HelperCore
    let queue: DispatchQueue
    var environment: Environment

    struct Watched {
        var pid: pid_t
        var runDir: String
        var watch: Cancellable?
        /// When `routes.env` counts as written (`SessionRoutes.envWritten`), once seen.
        var envSeen: TimeInterval?
        var outputFD: Int32?
    }

    /// The sessions whose capture is still to come, by session.
    private(set) var watched: [Session: Watched] = [:]

    public init(runRoot: String, queue: DispatchQueue, environment: Environment) {
        core = HelperCore(runRoot: runRoot)
        self.queue = queue
        self.environment = environment
    }

    /// Whether `session`'s capture is still being waited for.
    public func isWatching(_ session: Session) -> Bool { watched[session] != nil }

    // MARK: a session's life

    /// Right before the verified tool (`pid`) is resumed: the snapshot (`SessionRoutes.writeBefore`, at most
    /// `SessionRoutes.maxBeforeRoutes` entries read within `maxSnapshotTime`, else none), and the watch on `runDir`
    /// armed now, so no publication of `routes.env` can come before it. Never throws, never waits.
    public func launching(_ session: Session, runDir: String, pid: pid_t) {
        let start = environment.clock()
        let table = environment.system().sessionRoutes(limit: SessionRoutes.maxBeforeRoutes)
        guard environment.clock() - start <= Self.maxSnapshotTime, SessionRoutes.writeBefore(table, runDir: runDir, launch: pid) else { return }
        let watch = environment.watch(runDir, queue) { [weak self] in self?.changed(session, pid: pid) }
        watched[session] = Watched(pid: pid, runDir: runDir, watch: watch)
    }

    /// The tool was resumed and its job is tracked: its log for what the records say, and one look now, for a
    /// `routes.env` published before the first change event was handled.
    public func started(_ session: Session, pid: pid_t, outputFD: Int32?) {
        guard watched[session]?.pid == pid else { return }
        watched[session]?.outputFD = outputFD
        changed(session, pid: pid)
    }

    /// The start failed after `launching`: the watch ends, nothing is recorded.
    public func abandoned(_ session: Session, pid: pid_t) {
        guard watched[session]?.pid == pid else { return }
        stopWatching(session)
    }

    /// A change in `session`'s directory (or the first look): once `routes.env` is there, the capture
    /// (`SessionRoutes.observe`) within `SessionRoutes.captureWindow` of when it was written; again every
    /// `retryInterval` while the table cannot be read and the window lasts. The watch ends with the capture.
    func changed(_ session: Session, pid: pid_t) {
        dispatchPrecondition(condition: .onQueue(queue))
        guard let job = watched[session], job.pid == pid else { return }
        guard SessionRoutes.readBefore(runDir: job.runDir) != nil else { return stopWatching(session) }
        guard
            let seen = job.envSeen
                ?? SessionRoutes.envWritten(
                    runDir: job.runDir, observed: environment.clock(), clock: environment.clock, now: environment.now)
        else { return }
        watched[session]?.envSeen = seen
        let observation = SessionRoutes.observe(
            runDir: job.runDir, uid: session.uid, profileID: session.profileID, runRoot: core.runRoot, system: environment.system(),
            launch: pid, envSeen: seen, clock: environment.clock, now: environment.now)
        if report(observation, session: session, outputFD: job.outputFD) { return stopWatching(session) }
        environment.after(Self.retryInterval) { [weak self] in self?.changed(session, pid: pid) }
    }

    /// The session ended (or the helper stops it): the watch ends, and what the launch's capture fixed goes into the
    /// record (`SessionRoutes.importCaptured`). Nothing is captured or removed here.
    public func ended(_ session: Session, runDir: String, pid: pid_t?, outputFD: Int32?) {
        if let pid, watched[session]?.pid == pid { stopWatching(session) }
        report(
            SessionRoutes.importCaptured(runDir: runDir, uid: session.uid, profileID: session.profileID, runRoot: core.runRoot, launch: pid),
            session: session, outputFD: outputFD)
    }

    /// A tool adopted from an earlier helper, or one that ended while no helper ran: import only (`ended` without a
    /// watch); no capture is started for it.
    public func adopted(_ session: Session, runDir: String, pid: pid_t?) {
        ended(session, runDir: runDir, pid: pid, outputFD: nil)
    }

    private func stopWatching(_ session: Session) {
        watched[session]?.watch?.cancel()
        watched[session] = nil
    }

    /// Says what was recorded; false while there is nothing to tell yet.
    @discardableResult
    private func report(_ observation: SessionRoutes.Observation, session: Session, outputFD: Int32?) -> Bool {
        guard case .recorded(let routes, let refused) = observation else { return observation == .impossible }
        for route in routes { environment.notice("recorded \(route), added by \(session.profileID) of uid \(session.uid)") }
        if !refused.isEmpty {
            environment.notice("\(refused.count) routes of \(session.profileID) of uid \(session.uid) not recorded: the records are full")
            Self.writeLine(
                "PassTunnel helper: \(refused.count) routes this session added are not recorded (the records are full), so they are never removed automatically",
                to: outputFD)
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

    /// `removeSessionRoutes` from `uid`: removes the routes of `uid`'s records that lead nowhere now
    /// (`HelperCore.repairRecordedRoutes`), all within `timeout` (at most `HelperRequest.maxRouteRepairTimeout`) of
    /// `received`, the request's arrival on `environment.clock`; `running`: the user's profiles whose session runs or
    /// starts, left alone. A request whose time is up is answered without doing anything.
    public func repair(
        uid: uid_t, profileID: String, running: Set<String>, received: TimeInterval, timeout: TimeInterval, acknowledged: String?
    ) -> HelperResponse {
        guard HelperCore.isValidProfileID(profileID) else { return .failure(HelperCore.Failure.invalidProfileID(profileID)) }
        let deadline = received + min(timeout, HelperRequest.maxRouteRepairTimeout)
        guard deadline - environment.clock() > 0.2 else { return .failure("The request waited too long.") }
        if let acknowledged { SessionRoutes.acknowledgeNotRecorded(acknowledged, runRoot: core.runRoot, uid: uid) }
        let outcome = core.repairRecordedRoutes(
            uid: uid, first: profileID, running: running, system: environment.system(), deadline: deadline, clock: environment.clock)
        for (profile, route) in outcome.removed {
            environment.notice("removed \(route), added by \(profile) of uid \(uid): it led nowhere")
        }
        if outcome.recordFailed { environment.notice("a route record of uid \(uid) could not be rewritten; the old one stays") }
        return HelperCore.repairResponse(outcome, notRecorded: SessionRoutes.notRecorded(runRoot: core.runRoot, uid: uid))
    }
}

#if os(macOS)
extension DirectoryWatch: SessionRouteObserver.Cancellable {}

extension SessionRouteObserver.Environment {
    /// The Mac's: `MacOpenConnectSystem`, `DirectoryWatch`, the queue's own timer.
    public static func mac(queue: DispatchQueue, notice: @escaping (String) -> Void) -> Self {
        var environment = Self(
            system: { MacOpenConnectSystem() }, watch: { DirectoryWatch(path: $0, queue: $1, onChange: $2) },
            after: { delay, body in queue.asyncAfter(deadline: .now() + delay, execute: body) })
        environment.notice = notice
        return environment
    }
}
#endif
