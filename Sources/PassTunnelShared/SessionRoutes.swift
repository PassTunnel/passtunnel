import Foundation

/// The routes an OpenVPN session put through the computer's own gateway rather than its tunnel, as root established
/// them, and what is done with them once the session is over (#325): its `route … net_gateway` lines (in the config or
/// pushed by the server) and, with `redirect-gateway`, the host route to the server. OpenVPN removes them when it ends
/// normally; a killed or crashed one leaves them, and on another network they black-hole those destinations until the
/// computer restarts.
///
/// Root's evidence, all in the root-owned session directory, which the user cannot write:
/// - `routes.before`: the routes through a gateway the routing table held right before the helper started the tool
///   (`snapshot`), written by the helper;
/// - `routes.env`: the route variables OpenVPN hands its `--route-up` hook once it has added its routes (the hook runs
///   as root: on the Mac the helper's `route-hook` wrapper, on Linux passtunneld's own hook), numeric values OpenVPN
///   formats itself: `route_network_N`, `route_netmask_N`, `route_gateway_N`, `route_net_gateway`, `trusted_ip`.
///
/// A route counts as the session's (`added`) only when OpenVPN declared it through its original gateway (`route_gateway_N`
/// equal to `route_net_gateway`; the server's host route: `trusted_ip`/32 through `route_net_gateway`), the table holds
/// exactly it now (destination, prefix, gateway; unscoped, on an interface that is no tunnel), and it was not there before
/// the start. A route another program added between the snapshot and OpenVPN's own `route add` of the same destination
/// would be taken for the session's: that window is the seconds of a connect.
public enum SessionRoutes {
    public static let beforeName = "routes.before"
    public static let envName = "routes.env"
    /// The route hook's name in the session directory (the Mac's wrapper; Linux's link to passtunneld is `dns-hook`).
    public static let hookName = "route-hook"
    static let maxBeforeRoutes = 4096
    static let maxBeforeBytes = 1 << 20
    static let maxEnvBytes = 256 << 10
    /// OpenVPN's route list is capped at 100 by default (`max-routes` is gone since 2.4); more are not read.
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

        public init?(line: Substring) {
            let parts = line.split(separator: " ", omittingEmptySubsequences: false)
            guard parts.count == 3, let network = IPNetwork(String(parts[0])), network.address.masked(network.prefixLength) == network.address,
                let gateway = IPAddress(String(parts[1])), gateway.family == network.family,
                OpenConnectPlan.Gateway.isInterfaceName(String(parts[2]))
            else { return nil }
            self.init(network: network, gateway: gateway, interface: String(parts[2]))
        }

        public var description: String { "\(network) \(gateway) \(interface)" }

        /// As `ServerRoute`, the form replies and reports use.
        public var serverRoute: ServerRoute {
            ServerRoute(address: network.address.description, gateway: gateway.description, interface: interface, prefixLength: network.prefixLength)
        }

        /// The kernel's entry for it: the same destination, prefix, gateway and interface, holding its destination.
        func matches(_ entry: KernelRoute) -> Bool {
            entry.network == network && entry.gateway == gateway && entry.interface == interface && entry.holdsDestination && !entry.reject
        }
    }

    /// The routes of `routes` the records are about: through a gateway address, holding their destination, not a
    /// reject route, not capturing all traffic (`default`, `0/1`, `128/1`), on an interface that is no tunnel.
    public static func throughGateways(_ routes: [KernelRoute], tunnels: Set<String> = []) -> [Route] {
        var out: [Route] = []
        for entry in routes where entry.holdsDestination && !entry.reject && entry.network.prefixLength > 1 {
            guard let gateway = entry.gateway, gateway.family == entry.network.family,
                OpenConnectPlan.Gateway.isInterfaceName(entry.interface), !ServerRoutes.isTunnelInterface(entry.interface),
                !tunnels.contains(entry.interface)
            else { continue }
            let route = Route(network: entry.network, gateway: gateway, interface: entry.interface)
            if !out.contains(route) { out.append(route) }
        }
        return out
    }

    // MARK: records

    /// The text of `routes.before`: one route per line, at most `maxBeforeRoutes`.
    public static func beforeText(_ routes: [Route]) -> String {
        routes.prefix(maxBeforeRoutes).map { $0.description + "\n" }.joined()
    }

    /// Writes `routes.before` into the session directory (root's, before the tool starts).
    public static func writeBefore(_ routes: [Route], runDir: String) throws {
        let text = beforeText(routes)
        try HelperCore.checkLines(text, count: min(routes.count, maxBeforeRoutes), file: beforeName)
        try HelperCore.writeNewFile(runDir + "/" + beforeName, Data(text.utf8), mode: 0o600)
    }

    /// The routes of a session directory's file of routes (`routes.before`, a ledger); nil when it is not there, not
    /// one root wrote (`HelperCore.readOwnFile`), or any line of it is not a route.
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

    /// What OpenVPN declared through its original gateway, from `routes.env` (`name=value` lines). Only the names
    /// above count, each once, every value a strict IP address; a line of another name is skipped, anything else
    /// (a repeated name, a value that is no address) makes the whole record count for nothing. Each entry: the
    /// network and the gateway, without an interface (the table says which).
    public static func declared(env text: String) -> [(network: IPNetwork, gateway: IPAddress)]? {
        var values: [String: IPAddress] = [:]
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let eq = line.firstIndex(of: "=") else { return nil }
            let name = String(line[..<eq])
            guard isRouteVariable(name) else { continue }
            guard values[name] == nil, let address = IPAddress(String(line[line.index(after: eq)...])), address.family == .ipv4 else {
                return nil
            }
            values[name] = address
        }
        guard let net = values["route_net_gateway"], !net.isSpecial else { return [] }
        var out: [(network: IPNetwork, gateway: IPAddress)] = []
        for n in 1...maxRoutes {
            guard let network = values["route_network_\(n)"], let mask = values["route_netmask_\(n)"],
                let gateway = values["route_gateway_\(n)"]
            else { break }
            guard gateway == net, let length = mask.maskLength, length > 1,
                let destination = IPNetwork(address: network.masked(length), prefixLength: length)
            else { continue }
            out.append((destination, gateway))
        }
        if let server = values["trusted_ip"], !server.isSpecial { out.append((IPNetwork.host(server), net)) }
        return out
    }

    static func isRouteVariable(_ name: String) -> Bool {
        if name == "route_net_gateway" || name == "trusted_ip" { return true }
        for prefix in ["route_network_", "route_netmask_", "route_gateway_"] where name.hasPrefix(prefix) {
            let number = name.dropFirst(prefix.count)
            return !number.isEmpty && number.count <= 4 && number.allSatisfy(\.isASCII) && number.allSatisfy(\.isNumber) && number.first != "0"
        }
        return false
    }

    /// The routes of the session in `runDir` that the table `now` still holds: declared by OpenVPN through its original
    /// gateway (`declared`), present exactly, absent from `routes.before`. Nil when the directory has no `routes.before`
    /// or no `routes.env` (the tool never got that far, or the session is no OpenVPN one): nothing can be said then.
    public static func added(runDir: String, now: [KernelRoute], tunnels: Set<String> = []) -> [Route]? {
        guard let before = readRoutes(runDir + "/" + beforeName, maxBytes: maxBeforeBytes),
            let data = try? HelperCore.readOwnFile(runDir + "/" + envName, maxBytes: maxEnvBytes),
            let declared = declared(env: String(decoding: data, as: UTF8.self))
        else { return nil }
        return added(declared: declared, before: before, now: now, tunnels: tunnels)
    }

    static func added(
        declared: [(network: IPNetwork, gateway: IPAddress)], before: [Route], now: [KernelRoute], tunnels: Set<String>
    ) -> [Route] {
        let present = throughGateways(now, tunnels: tunnels)
        return present.filter { route in
            !before.contains(route) && declared.contains { $0.network == route.network && $0.gateway == route.gateway }
        }
    }

    /// The server OpenVPN connected to (`trusted_ip` of `routes.env`, the peer address it hands its hook), when the
    /// session got as far as its routes; nil otherwise or when the record is not one root wrote.
    public static func trustedAddress(runDir: String) -> IPAddress? {
        guard let data = try? HelperCore.readOwnFile(runDir + "/" + envName, maxBytes: maxEnvBytes),
            SessionRoutes.declared(env: String(decoding: data, as: UTF8.self)) != nil
        else { return nil }
        for line in String(decoding: data, as: UTF8.self).split(separator: "\n") where line.hasPrefix("trusted_ip=") {
            return try? HelperCore.serverAddress(String(line.dropFirst("trusted_ip=".count)))
        }
        return nil
    }

    /// Whether the OpenVPN session in `runDir` declared `route` (`routes.env`), whatever the table holds: what a running
    /// session holds. True when there is no record that can be read (its hook has not run yet, or it was tampered with:
    /// it may hold it).
    public static func declares(_ route: Route, runDir: String) -> Bool {
        guard let data = try? HelperCore.readOwnFile(runDir + "/" + envName, maxBytes: maxEnvBytes),
            let declared = declared(env: String(decoding: data, as: UTF8.self))
        else { return true }
        return declared.contains { $0.network == route.network && $0.gateway == route.gateway }
    }

    // MARK: the ledger

    /// Routes a session left that could not be removed when it ended (`<run root>/routes/<uid>/<profile ID>`), kept for
    /// the removal before the profile's next try (`HelperCore.removeSessionRoutes`). Root only, as `ServerLedger`.
    public static let ledgerDirName = "routes"
    static let maxLedgerRoutes = 256

    public static func ledgerPath(runRoot: String, uid: uid_t, profileID: String) -> String {
        runRoot + "/" + ledgerDirName + "/\(uid)/" + profileID
    }

    /// The routes kept for the profile; empty when there are none or the file is not one root wrote.
    public static func ledger(runRoot: String, uid: uid_t, profileID: String) -> [Route] {
        guard HelperCore.isValidProfileID(profileID) else { return [] }
        return readRoutes(ledgerPath(runRoot: runRoot, uid: uid, profileID: profileID), maxBytes: maxBeforeBytes) ?? []
    }

    /// The text of `routes.env` the hook writes: the route variables of `environment` (`isRouteVariable`), one
    /// `name=value` per line, sorted; values are not checked here (the helper checks them when it reads them).
    public static func envText(_ environment: [String: String]) -> String {
        environment.filter { isRouteVariable($0.key) && !$0.value.contains("\n") && !$0.value.isEmpty && $0.value.utf8.count <= 64 }
            .sorted { $0.key < $1.key }.map { "\($0.key)=\($0.value)\n" }.joined()
    }

    /// Writes `routes.env` into a session directory (the Linux hook, as root).
    public static func writeEnv(_ environment: [String: String], runDir: String) throws {
        try OpenConnectJournal.replace(runDir + "/" + envName, with: envText(environment))
    }

    /// The Mac's `route-hook` (`--route-up`, 0700): writes the route variables OpenVPN passes into `routes.env` next
    /// to it, then exits 0 (a failure to write only loses the record).
    public static let macHookText = """
        #!/bin/bash
        # Written by the PassTunnel helper. Records the routes OpenVPN added through the original gateway, so that
        # the helper can remove those a killed session leaves behind.
        umask 077
        dir=${0%/*}
        for name in route_net_gateway trusted_ip ${!route_network_@} ${!route_netmask_@} ${!route_gateway_@}; do
            printf '%s=%s\n' "$name" "${!name}"
        done > "$dir/\(envName).new" && /bin/mv -f "$dir/\(envName).new" "$dir/\(envName)"
        exit 0

        """

    /// Replaces the routes kept for the profile (none: the file goes).
    public static func setLedger(_ routes: [Route], runRoot: String, uid: uid_t, profileID: String) throws {
        guard HelperCore.isValidProfileID(profileID) else { throw HelperCore.Failure.invalidProfileID(profileID) }
        let path = ledgerPath(runRoot: runRoot, uid: uid, profileID: profileID)
        var unique: [Route] = []
        for route in routes where !unique.contains(route) { unique.append(route) }
        guard !unique.isEmpty else {
            HelperCore.removeEntry(path)
            return
        }
        try HelperCore.ensureRootOwnedDir(runRoot)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + ledgerDirName, mode: 0o700)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + ledgerDirName + "/\(uid)", mode: 0o700)
        let kept = Array(unique.suffix(maxLedgerRoutes))
        let text = kept.map { $0.description + "\n" }.joined()
        try HelperCore.checkLines(text, count: kept.count, file: profileID)
        try OpenConnectJournal.replace(path, with: text)
    }
}
