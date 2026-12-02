import Foundation

/// Removing what the records hold (`SessionRoutes`, #325): only a route of the user's own ledgers, only while it leads
/// nowhere (`ServerRoutes.isDead`), and only exactly that entry (`removeExactly`). A route that may still carry traffic is
/// never removed, so no running session can depend on one that is: nothing here asks who else may use it.
extension HelperCore {
    /// What became of the routes of a user's ledgers.
    public struct RepairOutcome: Sendable {
        public var removed: [(profileID: String, route: SessionRoutes.Route)] = []
        /// Still there and kept in the ledger, each with why (`KeptRoute.Reason`) and, for a failed command, what it said.
        public var kept: [(profileID: String, route: SessionRoutes.Route, reason: String, detail: String?)] = []
        /// A ledger could not be brought up to date: its old content stays, for a later try.
        public var recordFailed = false

        public init() {}
    }

    /// How one exact removal ended.
    enum Removal: Equatable {
        case removed
        /// The table no longer holds that route (with that identity): nothing to remove, the record goes.
        case gone
        case kept(String, detail: String? = nil)
    }

    /// Removes exactly `route` before `deadline`: reads the table right before; requires one entry of that destination
    /// that holds it, and that this entry is `route` (gateway, interface, kind of entry, metric), else the record has no
    /// route any more (`gone`: another route took its place, or it went) or it is ambiguous (kept); asks `allowed` about
    /// that entry and table (nil: go on); runs the platform's exact command (`ServerRoutes.removal`); and reads the table
    /// again: removed only once no entry of that identity is left.
    static func removeExactly(
        _ route: SessionRoutes.Route, system: OpenConnectSystem, deadline: Date, allowed: (KernelRoute, [KernelRoute]) -> String?
    ) -> Removal {
        guard deadline.timeIntervalSinceNow > 0.2 else { return .kept(KeptRoute.Reason.outOfTime) }
        guard let table = system.routes() else { return .kept(KeptRoute.Reason.unreadable) }
        let same = table.filter { $0.network == route.network && $0.holdsDestination && !$0.reject }
        guard same.contains(where: route.matches) else { return .gone }
        guard same.count == 1, let entry = same.first else { return .kept(KeptRoute.Reason.ambiguous) }
        if let reason = allowed(entry, table) { return .kept(reason) }
        guard let command = ServerRoutes.removal(route, tools: system.tools) else { return .gone }
        let result = system.run(command, timeout: min(3, max(0.2, deadline.timeIntervalSinceNow)))
        guard let after = system.routes() else { return .kept(KeptRoute.Reason.unreadable) }
        guard after.contains(where: route.matches) else { return .removed }
        return .kept(KeptRoute.Reason.failed, detail: result.succeeded ? "still there" : result.summary)
    }

    /// Goes through every ledger of `uid` (`profileID`'s first): each route is removed (`removeExactly`) only when the
    /// routing rules are plain (`OpenConnectSystem.routingIsPlain`) and it leads nowhere now (`ServerRoutes.isDead`, from
    /// the interfaces read once); one the table no longer holds as recorded is dropped; the rest stay. A ledger that
    /// cannot be rewritten keeps its old content (`recordFailed`).
    public func repairRecordedRoutes(uid: uid_t, first profileID: String? = nil, system: OpenConnectSystem, deadline: Date) -> RepairOutcome {
        var outcome = RepairOutcome()
        var profiles = SessionRoutes.ledgerProfiles(runRoot: runRoot, uid: uid)
        if let profileID, let i = profiles.firstIndex(of: profileID) { profiles.insert(profiles.remove(at: i), at: 0) }
        guard !profiles.isEmpty else { return outcome }
        let states = system.interfaceStates()
        let plain = system.routingIsPlain()
        for profile in profiles {
            let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profile)
            var keep: [SessionRoutes.Route] = []
            for route in ledger {
                let result = Self.removeExactly(route, system: system, deadline: deadline) { entry, table in
                    if plain != true { return KeptRoute.Reason.policyRouting }
                    return ServerRoutes.isDead(route, entry: entry, table: table, states: states) ? nil : KeptRoute.Reason.notDead
                }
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
}
