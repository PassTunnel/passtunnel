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
        let omitted = max(0, removed.count - maxReplyRoutes) + max(0, kept.count - maxReplyRoutes)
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

    /// Removes exactly `route` before `deadline`, every kernel read within it: reads the table; if no entry of that
    /// destination is `route` (gateway, interface, kind of entry, metric), the record has no route any more (`gone`:
    /// another route took its place, or it went); with any competitor of that destination (`ServerRoutes.competitors`)
    /// it is ambiguous and kept; asks `allowed` about the entry and that table (nil: go on), which reads what it needs
    /// anew; then, as the last step before the command, reads the table once more and asks the same of it: the same
    /// single entry, no competitor, `allowed` again (any disagreement keeps the route); starts the command
    /// (`ServerRoutes.removal`) only with time left for it and for reading the table again afterwards
    /// (`verificationReserve`); and removed only once that reading holds no entry of that identity.
    static func removeExactly(
        _ route: SessionRoutes.Route, system: OpenConnectSystem, deadline: Date, allowed: (KernelRoute, [KernelRoute]) -> String?
    ) -> Removal {
        let floor: TimeInterval = 0.2
        guard deadline.timeIntervalSinceNow > floor else { return .kept(KeptRoute.Reason.outOfTime) }
        system.limitReads(until: deadline)
        defer { system.limitReads(until: nil) }
        func check() -> Removal? {
            guard let table = system.routes() else { return .kept(KeptRoute.Reason.unreadable) }
            let same = ServerRoutes.competitors(of: route.network, in: table)
            guard let entry = same.first(where: route.matches) else { return .gone }
            guard same.count == 1 else { return .kept(KeptRoute.Reason.ambiguous) }
            return allowed(entry, table).map { .kept($0) }
        }
        if let result = check() { return result }
        // The final preflight: what the first reading allowed must still hold now.
        if let result = check() { return result == .gone ? .kept(KeptRoute.Reason.notDead) : result }
        guard let command = ServerRoutes.removal(route, tools: system.tools) else { return .gone }
        let left = deadline.timeIntervalSinceNow - verificationReserve
        guard left > floor else { return .kept(KeptRoute.Reason.outOfTime) }
        let result = system.run(command, timeout: min(3, left))
        guard let after = system.routes() else { return .kept(KeptRoute.Reason.unreadable) }
        guard after.contains(where: route.matches) else { return .removed }
        return .kept(KeptRoute.Reason.failed, detail: result.succeeded ? "still there" : result.summary)
    }

    /// Goes through every record of `uid` (`profileID`'s first) but those of `running` profiles (a session of theirs
    /// runs or starts: their routes are all kept, `sessionRunning`): each route is removed (`removeExactly`) only when,
    /// read anew right before its delete, the routing rules are plain (`OpenConnectSystem.routingIsPlain`) and it is
    /// known to lead nowhere (`ServerRoutes.isDead`, from the interfaces and the table read just then); one the table no
    /// longer holds as recorded is dropped; the rest stay. A record that cannot be rewritten keeps its old content
    /// (`recordFailed`). Profile IDs are compared as the records keep them (`SessionRoutes.recordKey`).
    public func repairRecordedRoutes(
        uid: uid_t, first profileID: String? = nil, running: Set<String> = [], system: OpenConnectSystem, deadline: Date
    ) -> RepairOutcome {
        var outcome = RepairOutcome()
        var profiles = SessionRoutes.ledgerProfiles(runRoot: runRoot, uid: uid)
        if let profileID, let i = profiles.firstIndex(of: SessionRoutes.recordKey(profileID)) { profiles.insert(profiles.remove(at: i), at: 0) }
        let skipped = Set(running.map(SessionRoutes.recordKey))
        for profile in profiles {
            let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profile)
            if skipped.contains(profile) {
                outcome.kept += ledger.map { (profile, $0, KeptRoute.Reason.sessionRunning, nil) }
                continue
            }
            // Out of time: no more work is started; what is left stays as it is.
            if deadline.timeIntervalSinceNow <= 0.2 {
                outcome.kept += ledger.map { (profile, $0, KeptRoute.Reason.outOfTime, nil) }
                continue
            }
            var keep: [SessionRoutes.Route] = []
            for route in ledger {
                let result = Self.removeExactly(route, system: system, deadline: deadline) { entry, table in
                    if system.routingIsPlain() != true { return KeptRoute.Reason.policyRouting }
                    return ServerRoutes.isDead(route, entry: entry, table: table, states: system.interfaceStates()) ? nil : KeptRoute.Reason.notDead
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
