import Foundation

/// Removing the routes a profile's sessions added and left (`SessionRoutes`, #325): when a session's tool has exited, and
/// before the profile's next try. Only routes of the profile's own ledger are ever touched; each is removed exactly
/// (`removeExactly`) and only while nothing that runs may hold it.
extension HelperCore {
    /// The address of `text` if a VPN server can have it: an IP address (`IPAddress`, strict), not special, not
    /// link-local and not an IPv6 address that stands for an IPv4 one; nil otherwise (a name too).
    public static func serverAddress(_ text: String) -> IPAddress? {
        guard let address = IPAddress(text), !address.isSpecial, !address.isLinkLocal, !address.isIPv4Embedded else { return nil }
        return address
    }

    /// What became of the routes of a profile's ledger.
    public struct SessionRoutesOutcome: Equatable, Sendable {
        public var removed: [SessionRoutes.Route] = []
        /// Still there and kept in the ledger, each with why.
        public var kept: [(route: SessionRoutes.Route, reason: String)] = []
        /// The ledger could not be brought up to date: its old content stays, for a later try.
        public var recordFailed = false

        public init() {}

        public static func == (a: Self, b: Self) -> Bool {
            a.removed == b.removed && a.kept.map(\.route) == b.kept.map(\.route) && a.kept.map(\.reason) == b.kept.map(\.reason)
                && a.recordFailed == b.recordFailed
        }
    }

    /// How one exact removal ended.
    enum Removal: Equatable {
        case removed
        /// The table no longer holds that route (with that identity): nothing to remove.
        case gone
        case kept(String)
    }

    /// Removes exactly `route` before `deadline`: reads the table right before, requires one entry of that destination
    /// and prefix that holds it, and that this entry is `route` (gateway, interface); asks `allowed` about that entry and
    /// table (nil: go on); runs the platform's exact command (`ServerRoutes.removal`, with the entry's metric on Linux);
    /// and reads the table again: removed only once no entry of that identity is left.
    static func removeExactly(
        _ route: SessionRoutes.Route, system: OpenConnectSystem, deadline: Date, allowed: (KernelRoute, [KernelRoute]) -> String?
    ) -> Removal {
        guard deadline.timeIntervalSinceNow > 0.2 else { return .kept("out of time") }
        guard let table = system.routes() else { return .kept("the routing table could not be read") }
        let same = table.filter { $0.network == route.network && $0.holdsDestination && !$0.reject }
        guard !same.isEmpty else { return .gone }
        guard same.count == 1, let entry = same.first, route.matches(entry) else {
            return same.contains(where: route.matches) ? .kept("more than one route to it") : .gone
        }
        if let reason = allowed(entry, table) { return .kept(reason) }
        guard let command = ServerRoutes.removal(route, metric: entry.metric, tools: system.tools) else { return .kept("not a route it removes") }
        let result = system.run(command, timeout: min(3, max(0.2, deadline.timeIntervalSinceNow)))
        guard let after = system.routes() else { return .kept("the routing table could not be read afterwards") }
        guard after.contains(where: route.matches) else { return .removed }
        return .kept(result.succeeded ? "still there" : result.summary)
    }

    /// The routes of the ledger of `profileID` (user `uid`) handled one by one (`removeExactly`), with `live` the sessions
    /// running now, and the ledger replaced by what stays. Nothing while the profile's own session runs. `requireDead`:
    /// only a route that leads nowhere now (`ServerRoutes.isDead`) goes (before a try); without it every one goes (the
    /// session is over: the record is exact). Always kept: a route a running session may hold (`SessionRoutes.holder`),
    /// any while a VPN takes all traffic, one the table holds more than once or not exactly, one whose removal failed.
    /// Dropped: one the table no longer holds. A table that cannot be read changes nothing; a ledger that cannot be
    /// written keeps its old content (`recordFailed`).
    public func settleSessionRoutes(
        uid: uid_t, profileID: String, live: [SessionRoutes.LiveSession], system: OpenConnectSystem, requireDead: Bool,
        deadline: Date = Date().addingTimeInterval(5)
    ) -> SessionRoutesOutcome {
        var outcome = SessionRoutesOutcome()
        let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profileID)
        guard !ledger.isEmpty else { return outcome }
        if live.contains(where: { $0.uid == uid && $0.profileID == profileID }) {
            outcome.kept = ledger.map { ($0, "its session runs") }
            return outcome
        }
        let states = system.interfaceStates()
        let tunnels = ServerRoutes.tunnels(states)
        for route in ledger {
            let result = Self.removeExactly(route, system: system, deadline: deadline) { entry, table in
                if let holder = SessionRoutes.holder(of: route, among: live, runRoot: self.runRoot) {
                    return "the session of “\(holder)” may use it"
                }
                if let tunnel = ServerRoutes.fullTunnel(in: table, tunnels: tunnels) { return "a VPN takes all traffic through \(tunnel)" }
                if requireDead && !ServerRoutes.isDead(route, entry: entry, table: table, states: states) {
                    return states == nil ? "whether it still works cannot be told" : "it may still work"
                }
                return nil
            }
            switch result {
            case .removed: outcome.removed.append(route)
            case .gone: break
            case .kept(let reason): outcome.kept.append((route, reason))
            }
        }
        if outcome.kept.count != ledger.count {
            do {
                try SessionRoutes.setLedger(outcome.kept.map(\.route), runRoot: runRoot, uid: uid, profileID: profileID)
            } catch {
                outcome.recordFailed = true
            }
        }
        return outcome
    }
}
