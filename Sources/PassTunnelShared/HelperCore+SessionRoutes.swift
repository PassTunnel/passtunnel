import Foundation

/// The routes an OpenVPN session put through the original gateway, once it is over (`SessionRoutes`, #325): removed
/// when the session ends (the record is exact then), or kept in the profile's ledger and removed before its next try
/// once they lead nowhere.
extension HelperCore {
    /// What became of a session's routes, or of a profile's ledger.
    public struct SessionRoutesOutcome: Equatable, Sendable {
        public var removed: [SessionRoutes.Route] = []
        /// Still there and kept for later (`SessionRoutes.ledger`), each with why.
        public var kept: [(route: SessionRoutes.Route, reason: String)] = []

        public init() {}

        public static func == (a: Self, b: Self) -> Bool {
            a.removed == b.removed && a.kept.map(\.route) == b.kept.map(\.route) && a.kept.map(\.reason) == b.kept.map(\.reason)
        }
    }

    /// Why a running session may hold `route`, or nil: an openconnect session whose record has a route of that
    /// destination (in any state but failed or reverted) or cannot be read; an OpenVPN session that declared it or whose
    /// record cannot be read yet; any other session (openfortivpn) for a host route, as it adds one to its gateway.
    static func holder(of route: SessionRoutes.Route, among sessions: [ServerRouteSession]) -> String? {
        for session in sessions {
            if session.isOpenConnect {
                let found: OpenConnectRecord?
                do { found = try OpenConnectJournal.read(OpenConnectJournal.path(runDir: session.runDir)) } catch { return session.profileID }
                guard let record = found else { continue }
                let holds = record.states.contains { change, state in
                    guard case .route(let r) = change, r.network == route.network else { return false }
                    return state != .failed && state != .reverted
                }
                if holds { return session.profileID }
            } else if session.isOpenVPN {
                if SessionRoutes.declares(route, runDir: session.runDir) { return session.profileID }
            } else if route.network.prefixLength == route.network.family.bits {
                return session.profileID
            }
        }
        return nil
    }

    /// Removes `route` (`ServerRoutes.removal`, at most `timeout`) and reads the table again; nil once it is gone, else
    /// why not.
    static func remove(_ route: SessionRoutes.Route, system: OpenConnectSystem, timeout: TimeInterval) -> String? {
        guard let command = ServerRoutes.removal(route, tools: system.tools) else { return "not a route it removes" }
        let result = system.run(command, timeout: timeout)
        guard let after = system.routes() else { return "the routing table could not be read" }
        guard after.contains(where: route.matches) else { return nil }
        return result.succeeded ? "still there" : result.summary
    }

    /// When the session of `profileID` (user `uid`) in `runDir` has ended (its tool has exited: on its own, stopped,
    /// killed or crashed): every route `SessionRoutes.added` finds still there (declared by OpenVPN through its original
    /// gateway, absent before the start, present exactly now) is removed, whether or not it still works, unless a running
    /// session (`sessions`: those running now, the ended one not among them) may hold it or a VPN takes all traffic.
    /// What stays is added to the profile's ledger. Nothing for a session without both records (not OpenVPN, or its
    /// tool never added routes).
    public func settleSessionRoutes(
        uid: uid_t, profileID: String, runDir: String, sessions: [ServerRouteSession], system: OpenConnectSystem, timeout: TimeInterval = 5
    ) -> SessionRoutesOutcome {
        var outcome = SessionRoutesOutcome()
        // The server OpenVPN reached, as its hook saw it: one of the profile's servers from now on (`ServerLedger`),
        // also when a later try goes to it by its last known address.
        if let server = SessionRoutes.trustedAddress(runDir: runDir) {
            try? ServerLedger.record(server, runRoot: runRoot, uid: uid, profileID: profileID)
        }
        guard let now = system.routes() else { return outcome }
        let tunnels = system.tunnelInterfaces()
        guard let added = SessionRoutes.added(runDir: runDir, now: now, tunnels: tunnels), !added.isEmpty else { return outcome }
        let fullTunnel = ServerRoutes.fullTunnel(in: now, tunnels: tunnels)
        for route in added {
            if let holder = Self.holder(of: route, among: sessions) {
                outcome.kept.append((route, "the session of “\(holder)” may use it"))
            } else if let fullTunnel {
                outcome.kept.append((route, "a VPN takes all traffic through \(fullTunnel)"))
            } else if let failure = Self.remove(route, system: system, timeout: timeout) {
                outcome.kept.append((route, failure))
            } else {
                outcome.removed.append(route)
            }
        }
        if !outcome.kept.isEmpty {
            let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profileID)
            try? SessionRoutes.setLedger(ledger + outcome.kept.map(\.route), runRoot: runRoot, uid: uid, profileID: profileID)
        }
        return outcome
    }

    /// Before a try of `profileID` (user `uid`; `removeSessionRoutes`): each route of the profile's ledger that the table
    /// no longer holds exactly is dropped from it; one it holds is removed when it leads nowhere (its gateway is on no
    /// network attached to its interface now), no running session (`sessions`, the profile's own included) may hold it and
    /// no VPN takes all traffic; the others stay. Only the ledger's routes are ever touched, never another user's or
    /// profile's, and never one that still works.
    public func removeSessionRoutes(
        uid: uid_t, profileID: String, sessions: [ServerRouteSession], system: OpenConnectSystem, timeout: TimeInterval = 5
    ) -> SessionRoutesOutcome {
        var outcome = SessionRoutesOutcome()
        let ledger = SessionRoutes.ledger(runRoot: runRoot, uid: uid, profileID: profileID)
        guard !ledger.isEmpty, let now = system.routes() else { return outcome }
        let tunnels = system.tunnelInterfaces()
        let attached = system.attachedNetworks()
        let fullTunnel = ServerRoutes.fullTunnel(in: now, tunnels: tunnels)
        for route in ledger {
            guard now.contains(where: route.matches) else { continue }
            if ServerRoutes.isAttached(route.gateway, on: route.interface, attached) {
                outcome.kept.append((route, "it still works"))
            } else if ServerRoutes.isTunnelInterface(route.interface) || tunnels.contains(route.interface) {
                outcome.kept.append((route, "it goes through a tunnel"))
            } else if let holder = Self.holder(of: route, among: sessions) {
                outcome.kept.append((route, "the session of “\(holder)” may use it"))
            } else if let fullTunnel {
                outcome.kept.append((route, "a VPN takes all traffic through \(fullTunnel)"))
            } else if let failure = Self.remove(route, system: system, timeout: timeout) {
                outcome.kept.append((route, failure))
            } else {
                outcome.removed.append(route)
            }
        }
        try? SessionRoutes.setLedger(outcome.kept.map(\.route), runRoot: runRoot, uid: uid, profileID: profileID)
        return outcome
    }
}
