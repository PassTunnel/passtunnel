import Foundation

/// The routes a session PassTunnel started put through the computer's own gateway rather than its tunnel, as root itself
/// observed them, and their removal once the session is over (#325). Root deletes a route only when this record says a
/// session of its own added exactly that route; nothing a profile, a server or a name lookup says is enough.
///
/// Evidence, all written by root:
/// - `routes.before` (session directory): the routes through a gateway the table held right before the helper launched
///   the tool (`writeBefore`).
/// - `routes.env` (session directory, OpenVPN): the route variables OpenVPN hands its `--route-up` hook, which runs as root
///   once OpenVPN has added its routes (the Mac's `route-hook` wrapper, passtunneld's own hook on Linux): `route_network_N`,
///   `route_netmask_N`, `route_gateway_N`, `route_net_gateway`, `trusted_ip` (numbers OpenVPN formats itself).
/// - the profile's ledger (`<run root>/routes/<uid>/<profile ID>`): the routes `observe` found the session added, kept
///   until they are removed or gone.
///
/// A route is the session's (`observe`) only when it was absent from `routes.before`, and present with the same identity
/// (destination, prefix, gateway, interface) when root looked right after the session came up: for OpenVPN right after its
/// route-up hook ran, and only among the routes OpenVPN declared through its original gateway; for openfortivpn with an
/// address as its host, the host route to that address. A route the config or the server declares that was there already
/// is never the session's. Root cannot tell from the hook's variables or OpenVPN's exit status whether OpenVPN's own
/// `route add` succeeded, so one window stays: a route of exactly that identity another program added between the
/// snapshot and OpenVPN's add (seconds) would be taken for the session's.
public enum SessionRoutes {
    public static let beforeName = "routes.before"
    public static let envName = "routes.env"
    /// The route hook's name in the session directory (the Mac's wrapper; Linux's link to passtunneld is `dns-hook`).
    public static let hookName = "route-hook"
    static let maxBeforeRoutes = 4096
    static let maxBeforeBytes = 1 << 20
    static let maxEnvBytes = 256 << 10
    /// OpenVPN's route list is capped at 100 by default; more are not read.
    static let maxRoutes = 1024

    /// A route through a gateway, as the records keep it: `203.0.113.0/24 192.168.1.1 en0`.
    public struct Route: Hashable, Sendable, CustomStringConvertible {
        public var network: IPNetwork
        public var gateway: IPAddress
        public var interface: String

        public init(network: IPNetwork, gateway: IPAddress, interface: String) {
            self.network = network
            self.gateway = gateway
            self.interface = interface
        }

        /// A line of a record; nil unless it is a route `ServerRoutes.isEligible` takes, written as the records write it.
        public init?(line: Substring) {
            let parts = line.split(separator: " ", omittingEmptySubsequences: false)
            guard parts.count == 3, let network = IPNetwork(String(parts[0])), network.address.masked(network.prefixLength) == network.address,
                let gateway = IPAddress(String(parts[1])),
                ServerRoutes.isEligible(network: network, gateway: gateway, interface: String(parts[2]))
            else { return nil }
            self.init(network: network, gateway: gateway, interface: String(parts[2]))
        }

        public var description: String { "\(network) \(gateway) \(interface)" }

        public var serverRoute: ServerRoute {
            ServerRoute(address: network.address.description, gateway: gateway.description, interface: interface, prefixLength: network.prefixLength)
        }

        /// The kernel's entry for it: the same destination, prefix, gateway and interface, holding its destination.
        public func matches(_ entry: KernelRoute) -> Bool {
            entry.network == network && entry.gateway == gateway && entry.interface == interface && entry.holdsDestination && !entry.reject
        }
    }

    /// The routes of `routes` the records deal with, with their entries: through a gateway address, holding their
    /// destination, no reject route, not one of several next hops, on an interface that is no tunnel (`tunnels`, or by
    /// name), and eligible (`ServerRoutes.isEligible`).
    public static func candidates(_ routes: [KernelRoute], tunnels: Set<String> = []) -> [(route: Route, entry: KernelRoute)] {
        var out: [(route: Route, entry: KernelRoute)] = []
        for entry in routes where entry.holdsDestination && !entry.reject && !entry.multipath {
            guard let gateway = entry.gateway, ServerRoutes.isEligible(network: entry.network, gateway: gateway, interface: entry.interface),
                !ServerRoutes.isTunnelInterface(entry.interface), !tunnels.contains(entry.interface)
            else { continue }
            let route = Route(network: entry.network, gateway: gateway, interface: entry.interface)
            if !out.contains(where: { $0.route == route }) { out.append((route, entry)) }
        }
        return out
    }

    // MARK: evidence in the session directory

    /// Writes `routes.before` into the session directory: every route through a gateway the table holds now that the
    /// records could ever deal with (`candidates`, tunnels included: absent before means absent from everything).
    public static func writeBefore(_ routes: [KernelRoute], runDir: String) throws {
        let lines = candidates(routes).prefix(maxBeforeRoutes).map { $0.route.description + "\n" }
        let text = lines.joined()
        try HelperCore.checkLines(text, count: lines.count, file: beforeName)
        try HelperCore.writeNewFile(runDir + "/" + beforeName, Data(text.utf8), mode: 0o600)
    }

    /// The routes of a file of routes root wrote (`routes.before`, a ledger); nil when it is not there, not one root
    /// wrote (`HelperCore.readOwnFile`), or any line of it is not a route the records take.
    static func readRoutes(_ path: String, maxBytes: Int) -> [Route]? {
        guard let data = try? HelperCore.readOwnFile(path, maxBytes: maxBytes), let text = String(data: data, encoding: .utf8) else {
            return nil
        }
        var out: [Route] = []
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let route = Route(line: line) else { return nil }
            out.append(route)
        }
        return out
    }

    /// What OpenVPN declared through its original gateway, from `routes.env` (`name=value` lines): each network with its
    /// gateway. Only the names above count, each once; a value that is not an IPv4 address voids only the entry it is
    /// part of (an empty `trusted_ip` over IPv6 transport voids nothing else). nil when the text has a line without `=`.
    public static func declared(env text: String) -> [(network: IPNetwork, gateway: IPAddress)]? {
        var values: [String: String] = [:]
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let eq = line.firstIndex(of: "=") else { return nil }
            let name = String(line[..<eq])
            guard isRouteVariable(name), values[name] == nil else { continue }
            values[name] = String(line[line.index(after: eq)...])
        }
        func address(_ name: String) -> IPAddress? {
            values[name].flatMap(IPAddress.init).flatMap { $0.family == .ipv4 ? $0 : nil }
        }
        guard let net = address("route_net_gateway"), !net.isSpecial else { return [] }
        var out: [(network: IPNetwork, gateway: IPAddress)] = []
        for n in 1...maxRoutes {
            guard values["route_network_\(n)"] != nil else { break }
            guard let network = address("route_network_\(n)"), let mask = address("route_netmask_\(n)"),
                let gateway = address("route_gateway_\(n)"), gateway == net, let length = mask.maskLength,
                let destination = IPNetwork(address: network.masked(length), prefixLength: length)
            else { continue }
            out.append((destination, gateway))
        }
        if let server = address("trusted_ip"), !server.isSpecial { out.append((IPNetwork.host(server), net)) }
        return out
    }

    static func isRouteVariable(_ name: String) -> Bool {
        if name == "route_net_gateway" || name == "trusted_ip" { return true }
        for prefix in ["route_network_", "route_netmask_", "route_gateway_"] where name.hasPrefix(prefix) {
            let number = name.dropFirst(prefix.count)
            return !number.isEmpty && number.count <= 4 && number.allSatisfy { $0.isASCII && $0.isNumber } && number.first != "0"
        }
        return false
    }

    /// `declared` of the session directory's `routes.env`; nil when there is none or it is not one root wrote.
    static func declared(runDir: String) -> [(network: IPNetwork, gateway: IPAddress)]? {
        guard let data = try? HelperCore.readOwnFile(runDir + "/" + envName, maxBytes: maxEnvBytes) else { return nil }
        return declared(env: String(decoding: data, as: UTF8.self))
    }

    /// The text of `routes.env` the Linux hook writes: the route variables of `environment` that have a value, one
    /// `name=value` per line, sorted; values are checked when they are read.
    public static func envText(_ environment: [String: String]) -> String {
        environment.filter { isRouteVariable($0.key) && !$0.value.contains("\n") && !$0.value.isEmpty && $0.value.utf8.count <= 64 }
            .sorted { $0.key < $1.key }.map { "\($0.key)=\($0.value)\n" }.joined()
    }

    /// Writes `routes.env` into a session directory (the Linux hook, as root).
    public static func writeEnv(_ environment: [String: String], runDir: String) throws {
        try replace(runDir + "/" + envName, directory: runDir, name: envName, with: envText(environment))
    }

    /// The Mac's `route-hook` (`--route-up`, 0700): writes the route variables OpenVPN set (none it left unset or
    /// empty) into `routes.env` next to it, then exits 0 (a failure to write only loses the record).
    public static let macHookText = """
        #!/bin/bash
        # Written by the PassTunnel helper. Records the routes OpenVPN added through the original gateway, so that
        # the helper can remove those a killed session leaves behind.
        umask 077
        dir=${0%/*}
        for name in route_net_gateway trusted_ip ${!route_network_@} ${!route_netmask_@} ${!route_gateway_@}; do
            if [ -n "${!name}" ]; then printf '%s=%s\\n' "$name" "${!name}"; fi
        done > "$dir/.\(envName).new" && /bin/mv -f "$dir/.\(envName).new" "$dir/\(envName)"
        exit 0

        """

    // MARK: what a session added

    /// What root expects a session to add through the original gateway.
    public enum Expectation: Equatable, Sendable {
        /// OpenVPN: what its route-up hook declares (`routes.env`).
        case openVPN
        /// openfortivpn with an address as its host: the host route to that address, through any gateway.
        case hostRoute(IPAddress)
    }

    public enum Observation: Equatable {
        /// The session's routes, added to the profile's ledger (none: it added none through the original gateway).
        case recorded([Route])
        /// Not yet: the hook has not run, the route is not there yet, or the table could not be read.
        case notYet
        /// Nothing can be said: there is no `routes.before`.
        case impossible
    }

    /// Looks, right after the session came up, at what it added (see the type), and keeps it in the profile's ledger.
    /// The caller calls it until it is no longer `notYet`, from the session's start on, and only for a session it launched
    /// and watched from before its hook could run.
    public static func observe(
        _ expectation: Expectation, runDir: String, uid: uid_t, profileID: String, runRoot: String, system: OpenConnectSystem
    ) -> Observation {
        guard let before = readRoutes(runDir + "/" + beforeName, maxBytes: maxBeforeBytes) else { return .impossible }
        let wanted: (Route) -> Bool
        switch expectation {
        case .openVPN:
            guard let declared = declared(runDir: runDir) else { return .notYet }
            wanted = { route in declared.contains { $0.network == route.network && $0.gateway == route.gateway } }
        case .hostRoute(let address):
            wanted = { $0.network == IPNetwork.host(address) }
        }
        guard let table = system.routes() else { return .notYet }
        let added = candidates(table, tunnels: ServerRoutes.tunnels(system.interfaceStates())).map(\.route).filter { wanted($0) && !before.contains($0) }
        if case .hostRoute = expectation, added.isEmpty { return .notYet }
        if !added.isEmpty {
            do {
                try setLedger(ledger(runRoot: runRoot, uid: uid, profileID: profileID) + added, runRoot: runRoot, uid: uid, profileID: profileID)
            } catch {
                return .notYet
            }
        }
        return .recorded(added)
    }

    // MARK: who may hold a route

    /// A session running now, as the checks of a route see it.
    public struct LiveSession: Equatable, Sendable {
        public enum Kind: Equatable, Sendable {
            case openVPN
            /// Cisco AnyConnect, GlobalProtect: its hook's journal (`OpenConnectRecord`) in `runDir`.
            case openConnect
            /// openfortivpn: the host route to its host when that is an address.
            case hostRoute(IPAddress?)
        }

        public var uid: uid_t
        public var profileID: String
        public var runDir: String
        public var kind: Kind

        public init(uid: uid_t, profileID: String, runDir: String, kind: Kind) {
            self.uid = uid
            self.profileID = profileID
            self.runDir = runDir
            self.kind = kind
        }

        /// The kind of a session from its tool's executable and, for openfortivpn, the address it was pinned to.
        public static func kind(executable: String, host: IPAddress? = nil) -> Kind {
            switch (executable as NSString).lastPathComponent {
            case HelperCore.Tool.openvpn.rawValue: return .openVPN
            case HelperCore.Tool.openconnect.rawValue: return .openConnect
            default: return .hostRoute(host)
            }
        }
    }

    /// The profile of the session among `sessions` that may hold `route`, from root's own records only (never a profile's
    /// files or a name lookup): its ledger has it; an OpenVPN session declared it (or its declaration exists and cannot
    /// be read); an openconnect session's journal has a route of that destination in any state but failed or reverted (or
    /// cannot be read); an openfortivpn session pinned to that host. nil when none.
    public static func holder(of route: Route, among sessions: [LiveSession], runRoot: String) -> String? {
        for session in sessions {
            if ledger(runRoot: runRoot, uid: session.uid, profileID: session.profileID).contains(route) { return session.profileID }
            switch session.kind {
            case .openVPN:
                let path = session.runDir + "/" + envName
                var st = stat()
                guard lstat(path, &st) == 0 else { continue }
                guard let declared = declared(runDir: session.runDir) else { return session.profileID }
                if declared.contains(where: { $0.network == route.network && $0.gateway == route.gateway }) { return session.profileID }
            case .openConnect:
                let found: OpenConnectRecord?
                do { found = try OpenConnectJournal.read(OpenConnectJournal.path(runDir: session.runDir)) } catch { return session.profileID }
                let holds = found?.states.contains { change, state in
                    guard case .route(let r) = change, r.network == route.network else { return false }
                    return state != .failed && state != .reverted
                }
                if holds == true { return session.profileID }
            case .hostRoute(let host):
                if let host, route.network == IPNetwork.host(host) { return session.profileID }
            }
        }
        return nil
    }

    // MARK: the ledger

    /// `<run root>/routes/<uid>/<profile ID>`: one route per line, root only (directories 0700, files 0600), replaced
    /// atomically through a temporary name no profile ID can have (it starts with a dot), at most `maxLedgerRoutes` per
    /// profile and `maxLedgerProfiles` profiles per user (the oldest go). Emptied at every system start with the run
    /// root, as the routes are; it outlives a restart of the helper or daemon.
    public static let ledgerDirName = "routes"
    static let maxLedgerRoutes = 256
    static let maxLedgerProfiles = 64

    public static func ledgerPath(runRoot: String, uid: uid_t, profileID: String) -> String {
        runRoot + "/" + ledgerDirName + "/\(uid)/" + profileID
    }

    /// The routes kept for the profile; empty when there are none or the file is not one root wrote (as a whole).
    public static func ledger(runRoot: String, uid: uid_t, profileID: String) -> [Route] {
        guard HelperCore.isValidProfileID(profileID) else { return [] }
        return readRoutes(ledgerPath(runRoot: runRoot, uid: uid, profileID: profileID), maxBytes: maxBeforeBytes) ?? []
    }

    /// Replaces the routes kept for the profile (none: the file goes).
    public static func setLedger(_ routes: [Route], runRoot: String, uid: uid_t, profileID: String) throws {
        guard HelperCore.isValidProfileID(profileID) else { throw HelperCore.Failure.invalidProfileID(profileID) }
        let directory = runRoot + "/" + ledgerDirName + "/\(uid)"
        let path = directory + "/" + profileID
        var unique: [Route] = []
        for route in routes where !unique.contains(route) { unique.append(route) }
        guard !unique.isEmpty else {
            if unlink(path) != 0, errno != ENOENT { throw HelperCore.Failure.system("remove \(path)", errno) }
            return
        }
        try HelperCore.ensureRootOwnedDir(runRoot)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + ledgerDirName, mode: 0o700)
        try HelperCore.ensureRootOwnedDir(directory, mode: 0o700)
        let kept = Array(unique.suffix(maxLedgerRoutes))
        let text = kept.map { $0.description + "\n" }.joined()
        try HelperCore.checkLines(text, count: kept.count, file: profileID)
        try replace(path, directory: directory, name: profileID, with: text)
        prune(directory, keeping: profileID)
    }

    /// Writes `text` to `path` through `.<name>.new` in `directory` (a name no profile ID can have), renamed over it.
    static func replace(_ path: String, directory: String, name: String, with text: String) throws {
        let temporary = directory + "/." + name + ".new"
        if unlink(temporary) != 0, errno != ENOENT { throw HelperCore.Failure.system("remove \(temporary)", errno) }
        do {
            try HelperCore.writeNewFile(temporary, Data(text.utf8), mode: 0o600)
            guard rename(temporary, path) == 0 else { throw HelperCore.Failure.system("rename \(temporary)", errno) }
        } catch {
            unlink(temporary)
            throw error
        }
    }

    /// Keeps at most `maxLedgerProfiles` ledgers in a user's directory: the least recently changed go first, never
    /// `keeping`'s.
    static func prune(_ directory: String, keeping: String) {
        let names = ((try? FileManager.default.contentsOfDirectory(atPath: directory)) ?? []).filter(HelperCore.isValidProfileID)
        guard names.count > maxLedgerProfiles else { return }
        let dated = names.filter { $0 != keeping }.map { name -> (String, Int) in
            var st = stat()
            return (name, lstat(directory + "/" + name, &st) == 0 ? Int(st.st_mtimespec_seconds) : 0)
        }
        for (name, _) in dated.sorted(by: { $0.1 < $1.1 }).prefix(names.count - maxLedgerProfiles) {
            unlink(directory + "/" + name)
        }
    }
}

extension stat {
    /// The last change of the file's data, in whole seconds, on the Mac and on Linux.
    var st_mtimespec_seconds: Int64 {
        #if os(Linux)
        return Int64(st_mtim.tv_sec)
        #else
        return Int64(st_mtimespec.tv_sec)
        #endif
    }
}
