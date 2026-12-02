import Foundation

/// Removing what the records hold (`SessionRoutes`, #325), on the Mac only: only a route of the user's own ledgers, only
/// while it leads nowhere (`ServerRoutes.isDead`), and only exactly that entry (`removeExactly`). A route that may still carry traffic is
/// never removed, so no running session can depend on one that is: nothing here asks who else may use it.
extension HelperCore {
    /// What became of the routes of a user's ledgers.
    public struct RepairOutcome: Sendable {
        public var removed: [(profileID: String, route: SessionRoutes.Route)] = []
        /// Still there and kept in the ledger, each with why (`KeptRoute.Reason`) and, for a failed command, what it said.
        public var kept: [(profileID: String, route: SessionRoutes.Route, reason: String, detail: String?)] = []
        /// A ledger could not be brought up to date: its old content stays, for a later try.
        public var recordFailed = false
        /// The time was up before every record was read: the reply counts that as routes left out (`routesOmitted`).
        public var unread = false

        public init() {}
    }

    /// The most routes a `removeSessionRoutes` reply names in `removedRoutes` and in `keptRoutes` each; the rest are
    /// counted (`routesOmitted`), so a reply stays far below a client's limit however full the records are.
    public static let maxReplyRoutes = 64

    /// The reply to `removeSessionRoutes`: what `outcome` removed and kept, at most `maxReplyRoutes` of each (the
    /// rest counted), and the records' note (`SessionRoutes.notRecorded`).
    public static func repairResponse(_ outcome: RepairOutcome, notRecorded: String?) -> HelperResponse {
        var response = HelperResponse.success()
        let removed = outcome.removed.map(\.route.serverRoute)
        let kept = outcome.kept.map { KeptRoute(route: $0.route.serverRoute, reason: $0.reason) }
        if !removed.isEmpty { response.removedRoutes = Array(removed.prefix(maxReplyRoutes)) }
        if !kept.isEmpty { response.keptRoutes = Array(kept.prefix(maxReplyRoutes)) }
        let omitted = max(0, removed.count - maxReplyRoutes) + max(0, kept.count - maxReplyRoutes) + (outcome.unread ? 1 : 0)
        if omitted > 0 { response.routesOmitted = omitted }
        response.routesNotRecorded = notRecorded
        return response
    }

    /// How one exact removal ended.
    enum Removal: Equatable {
        case removed
        /// The table no longer holds that route (with that identity): nothing to remove, the record goes.
        case gone
        case kept(String, detail: String? = nil)
    }

    /// The time a removal keeps for reading the table again after its command.
    static let verificationReserve: TimeInterval = 0.5

    /// The Mac: removes exactly `route` before `deadline` (on `clock`, monotonic: `SessionRoutes.bootClock`). First
    /// reading: the table, then the interfaces; the route must be there exactly (else the record has no route any more:
    /// `gone`), without a competitor (`ServerRoutes.competitors`; else `ambiguous`), and known dead
    /// (`ServerRoutes.isDead`; else `notDead`). Final preflight, the table read last: the interfaces again, then the
    /// table again; the entry, its competitors and the dead result must all be what the first reading found, else the
    /// route is kept. The command (`ServerRoutes.removal`) starts only with time left for it and for reading the table
    /// again afterwards (`verificationReserve`), and the route counts as removed only once that reading holds no entry of
    /// that identity.
    static func removeExactly(
        _ route: SessionRoutes.Route, system: OpenConnectSystem, deadline: TimeInterval, clock: @escaping () -> TimeInterval
    ) -> Removal {
        let floor: TimeInterval = 0.2
        func left() -> TimeInterval { deadline - clock() }
        guard left() > floor else { return .kept(KeptRoute.Reason.outOfTime) }
        let read = { system.sessionRoutes(limit: SessionRoutes.maxBeforeRoutes) }
        guard let first = read() else { return .kept(KeptRoute.Reason.unreadable) }
        let competitors = ServerRoutes.competitors(of: route.network, in: first)
        guard let entry = competitors.first(where: route.matches) else { return .gone }
        guard competitors.count == 1 else { return .kept(KeptRoute.Reason.ambiguous) }
        guard ServerRoutes.isDead(route, entry: entry, table: first, states: system.interfaceStates()) else {
            return .kept(KeptRoute.Reason.notDead)
        }
        // The final preflight: the interfaces, then the table, which is the last thing read before the command.
        let states = system.interfaceStates()
        guard let last = read() else { return .kept(KeptRoute.Reason.unreadable) }
        let now = ServerRoutes.competitors(of: route.network, in: last)
        guard now == competitors, ServerRoutes.isDead(route, entry: entry, table: last, states: states) else {
            return .kept(KeptRoute.Reason.notDead)
        }
        guard let command = ServerRoutes.removal(route, tools: system.tools) else { return .gone }
        guard left() - verificationReserve > floor else { return .kept(KeptRoute.Reason.outOfTime) }
        let result = system.run(command, until: min(clock() + 3, deadline - verificationReserve), clock: clock)
        guard let after = read() else { return .kept(KeptRoute.Reason.unreadable) }
        guard after.contains(where: route.matches) else { return .removed }
        return .kept(KeptRoute.Reason.failed, detail: result.succeeded ? "still there" : result.summary)
    }

    /// The Mac: goes through every record of `uid` (`profileID`'s first) but those of `running` profiles (a session of
    /// theirs runs or starts: their routes are all kept, `sessionRunning`): each route is removed exactly
    /// (`removeExactly`) only when it is known to lead nowhere; one the table no longer holds as recorded is dropped; the
    /// rest stay. Once `deadline` (on `clock`) is over no more work is started and no further record read (`unread`). A record that cannot be rewritten keeps
    /// its old content (`recordFailed`). Profile IDs are compared as the records keep them (`SessionRoutes.recordKey`).
    public func repairRecordedRoutes(
        uid: uid_t, first profileID: String? = nil, running: Set<String> = [], system: OpenConnectSystem, deadline: TimeInterval,
        clock: @escaping () -> TimeInterval = SessionRoutes.bootClock
    ) -> RepairOutcome {
        var outcome = RepairOutcome()
        var profiles = SessionRoutes.ledgerProfiles(runRoot: runRoot, uid: uid)
        if let profileID, let i = profiles.firstIndex(of: SessionRoutes.recordKey(profileID)) { profiles.insert(profiles.remove(at: i), at: 0) }
        let skipped = Set(running.map(SessionRoutes.recordKey))
        for profile in profiles {
            // Out of time: no further record is read; those left are neither looked at nor reported.
            guard deadline - clock() > 0.2 else {
                outcome.unread = true
                break
            }
            let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profile)
            if skipped.contains(profile) {
                outcome.kept += ledger.map { (profile, $0, KeptRoute.Reason.sessionRunning, nil) }
                continue
            }
            var keep: [SessionRoutes.Route] = []
            for route in ledger {
                // Out of time: no more work is started; what is left stays as it is.
                let result =
                    deadline - clock() > 0.2
                    ? Self.removeExactly(route, system: system, deadline: deadline, clock: clock) : .kept(KeptRoute.Reason.outOfTime)
                switch result {
                case .removed: outcome.removed.append((profile, route))
                case .gone: break
                case .kept(let reason, let detail):
                    keep.append(route)
                    outcome.kept.append((profile, route, reason, detail))
                }
            }
            if keep.count != ledger.count {
                do {
                    try SessionRoutes.setLedger(keep, runRoot: runRoot, uid: uid, profileID: profile)
                } catch {
                    outcome.recordFailed = true
                }
            }
        }
        return outcome
    }

    /// Linux: every route of `uid`'s records, kept with `notSupportedHere` (PassTunnel records and reports there, and
    /// removes nothing).
    public func reportRecordedRoutes(uid: uid_t) -> RepairOutcome {
        var outcome = RepairOutcome()
        for profile in SessionRoutes.ledgerProfiles(runRoot: runRoot, uid: uid) {
            outcome.kept += SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profile).map {
                (profile, $0, KeptRoute.Reason.notSupportedHere, nil)
            }
        }
        return outcome
    }
}
