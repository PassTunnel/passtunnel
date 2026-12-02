import Foundation

/// The routes an OpenVPN session PassTunnel started put through the computer's own gateway rather than its tunnel, as
/// root itself observed them (#325). Root removes a route only when this record holds it for the user and it is known to
/// lead nowhere (`HelperCore.repairRecordedRoutes`); nothing a profile, a server or a name lookup says is enough, and a
/// route that may still carry traffic is never removed, also not when its session ends.
///
/// Evidence, all written by root, bound to one launch:
/// - `routes.before` (session directory): right before root lets the tool run, the launch (`launch <pid>` on the Mac,
///   where the pid is known by then), the default gateways and every route through a gateway the table holds
///   (`writeBefore`); none at all when the table cannot be read whole or is too large.
/// - `routes.env` (session directory): the route variables OpenVPN hands its `--route-up` hook, which runs as root once
///   OpenVPN has added its routes (the Mac's `route-hook` wrapper, which writes only when OpenVPN is the launch's process;
///   passtunneld's own hook on Linux, which checks its parent is the session's tool): `route_network_N`,
///   `route_netmask_N`, `route_gateway_N`, `route_net_gateway`, `route_redirect_gateway_ipv4`, `trusted_ip`.
/// - `routes.added` (session directory): the one capture (`capture`), right after the hook ran (the Linux hook itself,
///   else the helper or daemon within `captureWindow` of `routes.env`): the routes declared, through a default gateway of
///   the snapshot, absent from it and present then. Written once, possibly empty, and never reconsidered.
/// - the user's records (`<run root>/.routes/<uid>/<profile ID>`, `ledgerPath`): what the captures held, kept until the route is gone
///   from the table, removed, or the system restarts.
public enum SessionRoutes {
    public static let beforeName = "routes.before"
    public static let envName = "routes.env"
    public static let addedName = "routes.added"
    /// The longest after the hook wrote `routes.env` that the routes may still be captured: later, what the table holds
    /// says nothing of what OpenVPN added, and the capture is empty.
    public static let captureWindow: TimeInterval = 5
    /// The route hook's name in the session directory (the Mac's wrapper; Linux's link to passtunneld is `dns-hook`).
    public static let hookName = "route-hook"
    /// A table with more entries than this is not snapshotted at all: an incomplete snapshot would make a route that was
    /// there look new. Root's other readings (the capture, the repair) take no more either, so each stays short on the
    /// queue sessions start and stop on; a launch with a larger table has no snapshot, so nothing to read for.
    public static let maxBeforeRoutes = 4096
    static let maxBeforeBytes = 1 << 20
    /// The most routes the client's reading of the whole table for a report takes (`OpenConnectSystem.sessionRoutes`).
    public static let maxTableRoutes = 100_000
    static let maxEnvBytes = 256 << 10
    /// OpenVPN's route list is capped at 100 by default; more are not read.
    static let maxRoutes = 1024

    /// A route through a gateway, as the records keep it: `203.0.113.0/24 192.168.1.1 en0`, then `host` for a Mac host
    /// entry (`KernelRoute.hostEntry`) and `metric=100` for a Linux metric.
    public struct Route: Hashable, Sendable, CustomStringConvertible {
        public var network: IPNetwork
        public var gateway: IPAddress
        public var interface: String
        /// The Mac: a host entry (`RTF_HOST`), not a network entry of a full-length prefix.
        public var hostEntry: Bool
        /// Linux: its metric.
        public var metric: UInt32?

        public init(network: IPNetwork, gateway: IPAddress, interface: String, hostEntry: Bool = false, metric: UInt32? = nil) {
            self.network = network
            self.gateway = gateway
            self.interface = interface
            self.hostEntry = hostEntry && network.prefixLength == network.family.bits
            self.metric = metric
        }

        /// A line of a record; nil unless it is a route `ServerRoutes.isEligible` takes, written as the records write it.
        public init?(line: Substring) {
            let parts = line.split(separator: " ", omittingEmptySubsequences: false)
            guard (3...5).contains(parts.count), let network = IPNetwork(String(parts[0])), let gateway = IPAddress(String(parts[1])),
                ServerRoutes.isEligible(network: network, gateway: gateway, interface: String(parts[2]))
            else { return nil }
            var host = false
            var metric: UInt32?
            for part in parts.dropFirst(3) {
                if part == "host", !host, metric == nil, network.prefixLength == network.family.bits {
                    host = true
                } else if part.hasPrefix("metric="), metric == nil, let value = UInt32(part.dropFirst(7)), String(value) == part.dropFirst(7) {
                    metric = value
                } else {
                    return nil
                }
            }
            self.init(network: network, gateway: gateway, interface: String(parts[2]), hostEntry: host, metric: metric)
        }

        /// The route of `entry`; nil when it is none the records take.
        init?(_ entry: KernelRoute) {
            guard let gateway = entry.gateway, ServerRoutes.isEligible(network: entry.network, gateway: gateway, interface: entry.interface)
            else { return nil }
            self.init(network: entry.network, gateway: gateway, interface: entry.interface, hostEntry: entry.hostEntry, metric: entry.metric)
        }

        public var description: String {
            "\(network) \(gateway) \(interface)" + (hostEntry ? " host" : "") + (metric.map { " metric=\($0)" } ?? "")
        }

        public var serverRoute: ServerRoute {
            var route = ServerRoute(
                address: network.address.description, gateway: gateway.description, interface: interface, prefixLength: network.prefixLength)
            route.hostEntry = hostEntry
            route.metric = metric
            return route
        }

        /// The kernel's entry for it: the same destination, prefix, gateway, interface, kind of entry and metric,
        /// holding its destination.
        public func matches(_ entry: KernelRoute) -> Bool {
            entry.network == network && entry.gateway == gateway && entry.interface == interface && entry.hostEntry == hostEntry
                && entry.metric == metric && entry.holdsDestination && !entry.reject
        }

        /// The same destination through the same gateway on the same interface, whatever else: what "it was there before"
        /// compares, so that a route merely re-added with another metric or entry kind is never taken for new.
        func samePlace(_ other: Route) -> Bool { other.network == network && other.gateway == gateway && other.interface == interface }
    }

    /// A default gateway: the next hop of a `default` route on an interface that is no tunnel.
    public struct Gateway: Hashable, Sendable {
        public var address: IPAddress
        public var interface: String
    }

    /// The routes of `routes` the records deal with, with their entries: through a gateway address, holding their
    /// destination, no reject route, not one of several next hops, on an interface that is no tunnel (`tunnels`, or by
    /// name), and eligible (`ServerRoutes.isEligible`).
    public static func candidates(_ routes: [KernelRoute], tunnels: Set<String> = []) -> [(route: Route, entry: KernelRoute)] {
        var out: [(route: Route, entry: KernelRoute)] = []
        for entry in routes where entry.holdsDestination && !entry.reject && !entry.multipath {
            guard let route = Route(entry), !ServerRoutes.isTunnelInterface(entry.interface), !tunnels.contains(entry.interface) else { continue }
            if !out.contains(where: { $0.route == route }) { out.append((route, entry)) }
        }
        return out
    }

    /// The default gateways of `routes`: `default` routes through a gateway address, holding their destination, on an
    /// interface that is no tunnel by name.
    public static func defaultGateways(_ routes: [KernelRoute]) -> [Gateway] {
        var out: [Gateway] = []
        for entry in routes where entry.network.prefixLength == 0 && entry.holdsDestination && !entry.reject {
            guard let address = entry.gateway, !address.isSpecial, OpenConnectPlan.Gateway.isInterfaceName(entry.interface),
                !ServerRoutes.isTunnelInterface(entry.interface)
            else { continue }
            let gateway = Gateway(address: address, interface: entry.interface)
            if !out.contains(gateway) { out.append(gateway) }
        }
        return out
    }

    // MARK: evidence in the session directory

    /// What `routes.before` holds.
    public struct Snapshot: Equatable, Sendable {
        /// The tool's pid, when it was known when the snapshot was taken (the Mac).
        public var launch: pid_t?
        /// The launch's own identifier (`id <hex>`, the Mac): what its capture carries too (`imported`).
        public var launchID: String?
        public var gateways: [Gateway]
        public var routes: [Route]

        public init(launch: pid_t? = nil, launchID: String? = nil, gateways: [Gateway], routes: [Route]) {
            self.launch = launch
            self.launchID = launchID
            self.gateways = gateways
            self.routes = routes
        }
    }

    /// A new launch identifier (`Snapshot.launchID`).
    public static func newLaunchID() -> String { String(UInt64.random(in: 1...UInt64.max), radix: 16) }

    /// Writes `routes.before` into the session directory: `launch <pid>` when `launch` is known, `gateway <address>
    /// <interface>` for each default gateway, then every route through a gateway the table holds now that the records
    /// could ever deal with (`candidates`, tunnels included: absent before means absent from everything). Nothing at all,
    /// and false, when the table could not be read whole, holds more than `maxBeforeRoutes` entries (counted before any
    /// filtering) or has no default gateway: no snapshot, no record.
    /// `gate`: asked right before the snapshot is published; false keeps it unpublished (`snapshot`'s time was up).
    @discardableResult
    public static func writeBefore(
        _ table: [KernelRoute]?, runDir: String, launch: pid_t? = nil, launchID: String? = nil, gate: PublishGate? = nil
    ) -> Bool {
        guard let dir = EvidenceDirectory(path: runDir) else { return false }
        return writeBefore(table, in: dir, launch: launch, launchID: launchID, gate: gate)
    }

    /// `writeBefore` into the launch's opened directory; `launchID` (with `launch`) as the second line, `id <hex>`.
    @discardableResult
    public static func writeBefore(
        _ table: [KernelRoute]?, in dir: EvidenceDirectory, launch: pid_t? = nil, launchID: String? = nil, gate: PublishGate? = nil
    ) -> Bool {
        guard let table, table.count <= maxBeforeRoutes else { return false }
        let gateways = defaultGateways(table)
        let routes = candidates(table)
        guard !gateways.isEmpty, launchID.map(isLaunchID) ?? true, launchID == nil || launch != nil else { return false }
        var lines: [String] = []
        if let launch { lines.append("launch \(launch)\n") }
        if let launchID { lines.append("id \(launchID)\n") }
        lines += gateways.map { "gateway \($0.address) \($0.interface)\n" }
        lines += routes.map { $0.route.description + "\n" }
        lines.append(endLine + "\n")
        let text = lines.joined()
        do {
            try HelperCore.checkLines(text, count: lines.count, file: beforeName)
            return try dir.publish(text, as: beforeName, gate: gate)
        } catch {
            return false
        }
    }

    static func isLaunchID(_ text: String) -> Bool { !text.isEmpty && text.count <= 16 && text.allSatisfy(\.isHexDigit) }

    /// The last line of `routes.before` and `routes.added`: a file without it was not written whole.
    static let endLine = "end"

    /// `EvidenceDirectory.publish` into the directory at `directory` (tests).
    static func publish(_ text: String, directory: String, name: String, gate: PublishGate? = nil) throws -> Bool {
        guard let dir = EvidenceDirectory(path: directory) else { throw HelperCore.Failure.system("open \(directory)", errno) }
        return try dir.publish(text, as: name, gate: gate)
    }

    /// Decides once whether a snapshot still gets published (`snapshot`): the writer's `begin` before its link, or the
    /// waiter's `close` when its time is up, whichever comes first.
    public final class PublishGate: @unchecked Sendable {
        private let lock = NSLock()
        private var state = 0  // 0 open, 1 publishing, 2 closed

        public init() {}

        /// The writer: true when it may publish (and then the gate can no longer be closed).
        func begin() -> Bool {
            lock.lock()
            defer { lock.unlock() }
            guard state == 0 else { return false }
            state = 1
            return true
        }

        /// The waiter: true when nothing will be published any more; false when the writer is already publishing.
        func close() -> Bool {
            lock.lock()
            defer { lock.unlock() }
            guard state == 0 else { return state == 2 }
            state = 2
            return true
        }
    }

    /// The snapshot before a launch (`writeBefore` of `read()`), all of it (reading the table, writing the file,
    /// publishing it) on another thread and waited for once, at most `seconds`: when the time is up first, the caller goes
    /// on at once and the launch has no snapshot (false: nothing observes it), and the snapshot is never published unless
    /// its publication had already begun (one rename, of a file read before the tool runs, which then serves nothing).
    /// True only when it was published within that time.
    @discardableResult
    public static func snapshot(
        within seconds: TimeInterval, in dir: EvidenceDirectory, launch: pid_t? = nil, launchID: String? = nil,
        read: @escaping @Sendable () -> [KernelRoute]?
    ) -> Bool {
        let gate = PublishGate()
        let done = DispatchSemaphore(value: 0)
        let published = Flag()
        DispatchQueue.global(qos: .userInitiated).async {
            if writeBefore(read(), in: dir, launch: launch, launchID: launchID, gate: gate) { published.set() }
            done.signal()
        }
        if done.wait(timeout: .now() + seconds) == .success { return published.value }
        _ = gate.close()
        return false
    }

    /// A flag one thread sets and another reads.
    final class Flag: @unchecked Sendable {
        private let lock = NSLock()
        private var _value = false
        var value: Bool {
            lock.lock()
            defer { lock.unlock() }
            return _value
        }
        func set() {
            lock.lock()
            _value = true
            lock.unlock()
        }
    }

    /// Runs `work` on another thread and returns its result, or nil once `seconds` pass first (the work ends on its own;
    /// its result is dropped). For the readings of a repair, each bounded by the time left.
    public static func within<T>(_ seconds: TimeInterval, _ work: @escaping () -> T?) -> T? {
        guard seconds > 0 else { return nil }
        let done = DispatchSemaphore(value: 0)
        let box = ResultBox<T>()
        DispatchQueue.global(qos: .userInitiated).async {
            box.set(work())
            done.signal()
        }
        guard done.wait(timeout: .now() + seconds) == .success else { return nil }
        return box.value
    }

    final class ResultBox<T>: @unchecked Sendable {
        private let lock = NSLock()
        private var _value: T?
        var value: T? {
            lock.lock()
            defer { lock.unlock() }
            return _value
        }
        func set(_ value: T?) {
            lock.lock()
            _value = value
            lock.unlock()
        }
    }

    /// The one queue a process's record keeping runs on (capture, record, import, the repair's readings and record
    /// writes; the Mac helper's): never a session's start or stop queue, and serial, so the records are written one at a
    /// time.
    public static let recordQueue = DispatchQueue(label: "com.furkanprlk.passtunnel.session-routes")

    /// The lines of a file `publish` wrote, without its `end`; nil when the file is missing, not one root wrote, or
    /// does not end with `end`.
    static func publishedLines(_ dir: EvidenceDirectory, _ name: String) -> [Substring]? {
        dir.text(name, maxBytes: maxBeforeBytes).flatMap(publishedLines)
    }

    static func publishedLines(_ text: String) -> [Substring]? {
        var lines = text.split(separator: "\n", omittingEmptySubsequences: true)
        guard text.hasSuffix("\n"), lines.last == Substring(endLine) else { return nil }
        lines.removeLast()
        return lines
    }

    /// `routes.before` of a session directory; nil when there is none, it is not one root wrote, or any line of it is
    /// not one `writeBefore` writes.
    public static func readBefore(runDir: String) -> Snapshot? {
        EvidenceDirectory(path: runDir).flatMap(readBefore)
    }

    public static func readBefore(_ dir: EvidenceDirectory) -> Snapshot? {
        dir.text(beforeName, maxBytes: maxBeforeBytes).flatMap(parseSnapshot)
    }

    /// The snapshot of `routes.before`'s text; nil when any line is not one `writeBefore` writes.
    static func parseSnapshot(_ text: String) -> Snapshot? {
        guard let lines = publishedLines(text) else { return nil }
        var snapshot = Snapshot(gateways: [], routes: [])
        for (n, line) in lines.enumerated() {
            if n == 0, line.hasPrefix("launch ") {
                guard let pid = pid_t(line.dropFirst(7)), pid > 0, String(pid) == line.dropFirst(7) else { return nil }
                snapshot.launch = pid
            } else if n == 1, snapshot.launch != nil, line.hasPrefix("id ") {
                guard isLaunchID(String(line.dropFirst(3))) else { return nil }
                snapshot.launchID = String(line.dropFirst(3))
            } else if line.hasPrefix("gateway ") {
                let parts = line.split(separator: " ", omittingEmptySubsequences: false)
                guard parts.count == 3, let address = IPAddress(String(parts[1])), OpenConnectPlan.Gateway.isInterfaceName(String(parts[2]))
                else { return nil }
                snapshot.gateways.append(Gateway(address: address, interface: String(parts[2])))
            } else {
                guard let route = Route(line: line) else { return nil }
                snapshot.routes.append(route)
            }
        }
        return snapshot.gateways.isEmpty ? nil : snapshot
    }

    static func readOwnText(_ path: String, maxBytes: Int) -> String? {
        guard let data = try? HelperCore.readOwnFile(path, maxBytes: maxBytes) else { return nil }
        return String(data: data, encoding: .utf8)
    }

    /// The routes of a ledger; nil when it is not there, not one root wrote (`HelperCore.readOwnFile`), or any line of
    /// it is not a route the records take.
    static func readRoutes(_ path: String, maxBytes: Int) -> [Route]? {
        guard let text = readOwnText(path, maxBytes: maxBytes) else { return nil }
        var out: [Route] = []
        for line in text.split(separator: "\n", omittingEmptySubsequences: true) {
            guard let route = Route(line: line) else { return nil }
            out.append(route)
        }
        return out
    }

    /// What OpenVPN declared through its original gateway, from `routes.env` (`name=value` lines): each network with its
    /// gateway, and the server's host route (`trusted_ip`) only when OpenVPN says it redirects the default gateway
    /// (`redirect_gateway=1`, or `route_redirect_gateway_ipv4` 1 or 2; any other value says nothing): only then does it
    /// add that route. Only the names above count, each once;
    /// a value that is not an IPv4 address voids only the entry it is part of (an empty `trusted_ip` over IPv6 transport
    /// voids nothing else). nil when the text has a line without `=`.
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
        // OpenVPN 2.6 and 2.7 set `redirect_gateway` (0 or 1, from `route_did_redirect_default_gateway`) in `do_route`
        // right before route-up; 2.7 also `route_redirect_gateway_ipv4` (1, or 2 with block-local) when it reads
        // `redirect-gateway`. Neither tells `local` (no server route) apart: that stays the documented window.
        let redirects =
            values["redirect_gateway"] == "1" || (values["route_redirect_gateway_ipv4"].map { $0 == "1" || $0 == "2" } ?? false)
        if redirects, let server = address("trusted_ip"), !server.isSpecial { out.append((IPNetwork.host(server), net)) }
        return out
    }

    static func isRouteVariable(_ name: String) -> Bool {
        if ["route_net_gateway", "trusted_ip", "route_redirect_gateway_ipv4", "redirect_gateway"].contains(name) { return true }
        for prefix in ["route_network_", "route_netmask_", "route_gateway_"] where name.hasPrefix(prefix) {
            let number = name.dropFirst(prefix.count)
            return !number.isEmpty && number.count <= 4 && number.allSatisfy { $0.isASCII && $0.isNumber } && number.first != "0"
        }
        return false
    }

    /// The launch identifier the hook wrote into `routes.env` (`passtunnel_launch=<hex>`); nil without one.
    static func envLaunchID(_ text: String) -> String? {
        for line in text.split(separator: "\n") where line.hasPrefix(envLaunchName + "=") {
            let id = String(line.dropFirst(envLaunchName.count + 1))
            return isLaunchID(id) ? id : nil
        }
        return nil
    }

    static let envLaunchName = "passtunnel_launch"

    /// The Mac's `route-hook` (`--route-up`, 0700): writes the route variables OpenVPN set (none it left unset or
    /// empty) into `routes.env` next to it, then exits 0 (a failure to write only loses the record).
    public static let macHookText = """
        #!/bin/bash
        # Written by the PassTunnel helper. Records the routes OpenVPN added through the original gateway, so that
        # the helper can remove those a killed session leaves behind once they lead nowhere.
        umask 077
        # Everything relative to the working directory OpenVPN was started in, the launch's session directory: never
        # its path, which a later launch's directory may take.
        # Only the launch's own OpenVPN: an earlier one of the profile writes nothing here.
        { read -r launch; read -r id; } < \(beforeName) 2>/dev/null || exit 0
        [ "$launch" = "launch $PPID" ] || exit 0
        case "$id" in "id "*) ;; *) exit 0 ;; esac
        {
            printf '\(envLaunchName)=%s\\n' "${id#id }"
            for name in route_net_gateway redirect_gateway route_redirect_gateway_ipv4 trusted_ip ${!route_network_@} ${!route_netmask_@} ${!route_gateway_@}; do
                if [ -n "${!name}" ]; then printf '%s=%s\\n' "$name" "${!name}"; fi
            done
        } > .\(envName).new && /bin/mv -f .\(envName).new \(envName)
        exit 0

        """

    // MARK: what a session added

    public enum Capture: Equatable, Sendable {
        /// The launch's routes, fixed (`routes.added`); possibly none.
        case captured([Route])
        /// Not yet: the hook has not run, or the table could not be read and `captureWindow` is still open.
        case notYet
        /// Nothing can be said: no complete `routes.before`, another launch's, or a capture that cannot be read.
        case impossible
    }

    /// A boot-relative clock in seconds that does not move with the wall clock (`CLOCK_BOOTTIME` on Linux,
    /// `CLOCK_MONOTONIC_RAW`-like uptime on the Mac).
    public static func bootClock() -> TimeInterval {
        var t = timespec()
        #if os(Linux)
        clock_gettime(CLOCK_BOOTTIME, &t)
        #else
        clock_gettime(CLOCK_MONOTONIC, &t)
        #endif
        return Double(t.tv_sec) + Double(t.tv_nsec) / 1e9
    }

    /// The capture step, the only one that ever creates `routes.added` (see the type): once `routes.env` is there, the
    /// routes OpenVPN declared, through a default gateway of the snapshot, to whose destination the snapshot had no route
    /// through that gateway and interface, and that the table (`routes`, with `states` for the tunnels) holds, written
    /// to `routes.added` (`publish`: whole, once). The table must be read within `captureWindow` of `envSeen`, the
    /// moment, on `clock` (boot-relative), the hook wrote `routes.env` as root knows it: the Linux hook itself, right
    /// after writing it; on the Mac the helper, from the session directory's change event (`HelperCore`'s watch), not a
    /// later look; and, by the file's own time, of the hook (a negative age counts as too late): else the capture is
    /// empty. What `routes.added`
    /// holds when it is there already. `launch`: the tool's pid, which a snapshot that names one must name. Only ever
    /// writes evidence: nothing is removed here.
    public static func capture(
        runDir: String, launch: pid_t? = nil, envSeen: TimeInterval, routes: () -> [KernelRoute]?,
        states: () -> [String: InterfaceState]?, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> Capture {
        guard let dir = EvidenceDirectory(path: runDir) else { return .impossible }
        return capture(in: dir, launch: launch, envSeen: envSeen, routes: routes, states: states, clock: clock, now: now)
    }

    /// `capture` in the launch's opened directory: every read and the publication through it (`EvidenceDirectory`).
    /// `launchID`: the launch's identifier, which its snapshot must carry (the Mac); the capture carries it too.
    public static func capture(
        in dir: EvidenceDirectory, launch: pid_t? = nil, launchID: String? = nil, envSeen: TimeInterval, routes: () -> [KernelRoute]?,
        states: () -> [String: InterfaceState]?, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> Capture {
        guard let before = readBefore(dir) else { return .impossible }
        if let recorded = before.launch, let launch, recorded != launch { return .impossible }
        if let launchID, before.launchID != launchID { return .impossible }
        if let captured = imported(dir, launchID: before.launchID) { return captured }
        guard let st = dir.status(envName) else { return .notYet }
        let envText = dir.text(envName, maxBytes: maxEnvBytes)
        // The hook writes the launch identifier it read from `routes.before` (`macHookText`): another launch's is none.
        if let id = before.launchID, let envText, envLaunchID(envText) != id { return .impossible }
        // The file's own time, to the nanosecond: neither age may pass the window, also when the readings are over.
        func inTime() -> Bool {
            (0...captureWindow).contains(clock() - envSeen)
                && (0...captureWindow).contains(now().timeIntervalSince1970 - st.st_mtime_precise)
        }
        var added: [Route] = []
        if let declared = envText.flatMap({ declared(env: $0) }), inTime() {
            // A table that could not be read: another look while the window is open; past it the capture is empty.
            let table = routes()
            if table == nil, inTime() { return .notYet }
            added = candidates(table ?? [], tunnels: ServerRoutes.tunnels(states())).map(\.route).filter { route in
                declared.contains { $0.network == route.network && $0.gateway == route.gateway }
                    && before.gateways.contains(Gateway(address: route.gateway, interface: route.interface))
                    && !before.routes.contains(where: route.samePlace)
            }
            // Readings that ended past the window say nothing of what OpenVPN added: the capture is empty.
            if !inTime() { added = [] }
        }
        let text = (before.launchID.map { "id \($0)\n" } ?? "") + added.map { $0.description + "\n" }.joined() + endLine + "\n"
        _ = try? dir.publish(text, as: addedName)
        // What is published counts, this capture's or one another writer published first.
        return imported(dir, launchID: before.launchID) ?? .impossible
    }

    /// The import step: what an earlier capture fixed in `routes.added`, never a new capture; nil when there is none
    /// (also a file that is not one root wrote whole: then `.impossible`).
    public static func imported(runDir: String) -> Capture? {
        guard let dir = EvidenceDirectory(path: runDir) else { return nil }
        return imported(dir, launchID: readBefore(dir)?.launchID)
    }

    /// `imported` from the launch's opened directory: the capture must carry `launchID` (its snapshot's), or none when
    /// that is nil; else it is another launch's, `.impossible`.
    public static func imported(_ dir: EvidenceDirectory, launchID: String?) -> Capture? {
        guard dir.exists(addedName) else { return nil }
        guard let text = dir.text(addedName, maxBytes: maxBeforeBytes) else { return .impossible }
        return parseCapture(text, launchID: launchID)
    }

    /// The routes of a capture's text, which must end with `end` and carry `launchID` (`id <hex>` first) or none.
    static func parseCapture(_ text: String, launchID: String?) -> Capture {
        var lines = text.split(separator: "\n", omittingEmptySubsequences: true)
        guard text.hasSuffix("\n"), lines.last == Substring(endLine) else { return .impossible }
        lines.removeLast()
        var carried: String?
        if let first = lines.first, first.hasPrefix("id ") {
            carried = String(first.dropFirst(3))
            lines.removeFirst()
        }
        guard carried == launchID else { return .impossible }
        var out: [Route] = []
        for line in lines {
            guard let route = Route(line: line) else { return .impossible }
            out.append(route)
        }
        return .captured(out)
    }

    public enum Observation: Equatable {
        /// The launch's captured routes, added to the user's record for the profile; `notRecorded`: those the records had
        /// no room for.
        case recorded([Route], notRecorded: [Route])
        case notYet
        case impossible
    }

    /// While the launch runs: `capture` with `system`'s table, then the captured routes into the user's record for
    /// `profileID` (again when called again: a record holds each route once).
    public static func observe(
        runDir: String, uid: uid_t, profileID: String, runRoot: String, system: OpenConnectSystem, launch: pid_t? = nil,
        envSeen: TimeInterval, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> Observation {
        guard let dir = EvidenceDirectory(path: runDir) else { return .impossible }
        return observe(
            in: dir, uid: uid, profileID: profileID, runRoot: runRoot, system: system, launch: launch, envSeen: envSeen, clock: clock,
            now: now)
    }

    public static func observe(
        in dir: EvidenceDirectory, uid: uid_t, profileID: String, runRoot: String, system: OpenConnectSystem, launch: pid_t? = nil,
        launchID: String? = nil, envSeen: TimeInterval, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> Observation {
        let captured = capture(
            in: dir, launch: launch, launchID: launchID, envSeen: envSeen, routes: { system.sessionRoutes(limit: maxBeforeRoutes) },
            states: system.interfaceStates, clock: clock, now: now)
        return record(captured, uid: uid, profileID: profileID, runRoot: runRoot)
    }

    /// Only what a capture fixed (`imported`, carrying its snapshot's launch identifier) goes into the record; without
    /// one, nothing. The same checks the helper's import of an adopted tool makes from its opened files
    /// (`SessionRouteObserver.adopted`); kept for tests.
    static func importCaptured(runDir: String, uid: uid_t, profileID: String, runRoot: String, launch: pid_t? = nil) -> Observation {
        guard let dir = EvidenceDirectory(path: runDir) else { return .impossible }
        return importCaptured(dir, uid: uid, profileID: profileID, runRoot: runRoot, launch: launch)
    }

    static func importCaptured(
        _ dir: EvidenceDirectory, uid: uid_t, profileID: String, runRoot: String, launch: pid_t? = nil, launchID: String? = nil
    ) -> Observation {
        guard let before = readBefore(dir) else { return .impossible }
        if let recorded = before.launch, let launch, recorded != launch { return .impossible }
        if let launchID, before.launchID != launchID { return .impossible }
        return record(imported(dir, launchID: before.launchID) ?? .notYet, uid: uid, profileID: profileID, runRoot: runRoot)
    }

    /// What `capture` gave, into the user's record for `profileID` (as `observe` does).
    public static func record(_ capture: Capture, uid: uid_t, profileID: String, runRoot: String) -> Observation {
        switch capture {
        case .notYet: return .notYet
        case .impossible: return .impossible
        case .captured(let added):
            guard !added.isEmpty else { return .recorded([], notRecorded: []) }
            let refused = record(added, runRoot: runRoot, uid: uid, profileID: profileID)
            return .recorded(added.filter { !refused.contains($0) }, notRecorded: refused)
        }
    }

    /// The moment on `clock` that `routes.env` counts as written, seen at `observed` (on `clock`; a change event's
    /// handler, which may run late): the earlier of that and the file's own time taken onto `clock` (`now` minus its
    /// age), so that a late look never widens the capture's window. nil when the file is not there.
    public static func envWritten(
        runDir: String, observed: TimeInterval, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> TimeInterval? {
        EvidenceDirectory(path: runDir).flatMap { envWritten($0, observed: observed, clock: clock, now: now) }
    }

    public static func envWritten(
        _ dir: EvidenceDirectory, observed: TimeInterval, clock: () -> TimeInterval = bootClock, now: () -> Date = Date.init
    ) -> TimeInterval? {
        guard let st = dir.status(envName) else { return nil }
        let age = now().timeIntervalSince1970 - st.st_mtime_precise
        return min(observed, clock() - max(0, age))
    }

    // MARK: the ledgers

    /// `<run root>/.routes/<uid>/<profile ID>`: one route per line, root only (directories 0700, files 0600), replaced
    /// atomically through a temporary name no profile ID can have (it starts with a dot), at most `maxLedgerRoutes` per
    /// profile and `maxLedgerProfiles` profiles per user. A full ledger takes no new route (`record`), and nothing in one
    /// is evicted for room: an entry goes only when its route is gone or removed. Emptied at every system start with the
    /// run root, as the routes are; it outlives a restart of the helper or daemon.
    /// A name no profile ID can have (it starts with a dot), so the run root's profile directories never meet it.
    public static let ledgerDirName = ".routes"
    static let maxLedgerRoutes = 256
    static let maxLedgerProfiles = 64
    /// In a user's ledger directory: routes were added that no ledger had room for, since a client last heard of it.
    static let notRecordedName = ".not-recorded"

    /// The name a profile's record has: its ID as it is, in the run root next to its run directory, so that two IDs
    /// share a record exactly when the volume makes them share a run directory (one that folds case); `sameRecord` tells.
    public static func recordKey(_ profileID: String) -> String { profileID }

    public static func ledgerPath(runRoot: String, uid: uid_t, profileID: String) -> String {
        runRoot + "/" + ledgerDirName + "/\(uid)/" + recordKey(profileID)
    }

    /// Whether `a` and `b` name one record: the same ID, or two whose record files are one file (the same device and
    /// inode: a volume that folds case).
    public static func sameRecord(_ a: String, _ b: String, runRoot: String, uid: uid_t) -> Bool {
        if a == b { return true }
        var sa = stat()
        var sb = stat()
        guard lstat(ledgerPath(runRoot: runRoot, uid: uid, profileID: a), &sa) == 0,
            lstat(ledgerPath(runRoot: runRoot, uid: uid, profileID: b), &sb) == 0
        else { return false }
        return sa.st_dev == sb.st_dev && sa.st_ino == sb.st_ino
    }

    static func ledgerDirectory(runRoot: String, uid: uid_t) -> String { runRoot + "/" + ledgerDirName + "/\(uid)" }

    /// The routes kept for the profile; empty when there are none or the file is not one root wrote (as a whole).
    public static func ledger(runRoot: String, uid: uid_t, profileID: String) -> [Route] {
        guard HelperCore.isValidProfileID(profileID) else { return [] }
        return readRoutes(ledgerPath(runRoot: runRoot, uid: uid, profileID: profileID), maxBytes: maxBeforeBytes) ?? []
    }

    /// The profiles the user has a record for, by their record files' names, sorted.
    public static func ledgerProfiles(runRoot: String, uid: uid_t) -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: ledgerDirectory(runRoot: runRoot, uid: uid))) ?? [])
            .filter { HelperCore.isValidProfileID($0) }.sorted()
    }

    /// Adds `routes` to the profile's ledger as far as there is room; returns those there was none for (and notes that
    /// for the user, `takeNotRecorded`). Nothing already kept is ever dropped for room.
    @discardableResult
    public static func record(_ routes: [Route], runRoot: String, uid: uid_t, profileID: String) -> [Route] {
        guard HelperCore.isValidProfileID(profileID) else { return routes }
        let path = ledgerPath(runRoot: runRoot, uid: uid, profileID: profileID)
        let existing = ledger(runRoot: runRoot, uid: uid, profileID: profileID)
        var kept = existing
        var refused: [Route] = []
        let isNew = !HelperCore.isRegularFile(path)
        let room = isNew && ledgerProfiles(runRoot: runRoot, uid: uid).count >= maxLedgerProfiles ? 0 : maxLedgerRoutes - existing.count
        for route in routes where !kept.contains(route) {
            if kept.count - existing.count < room { kept.append(route) } else { refused.append(route) }
        }
        if kept.count != existing.count {
            do {
                try setLedger(kept, runRoot: runRoot, uid: uid, profileID: profileID)
            } catch {
                refused = routes.filter { !existing.contains($0) }
            }
        }
        if !refused.isEmpty { markNotRecorded(runRoot: runRoot, uid: uid) }
        return refused
    }

    /// Replaces the routes kept for the profile (none: the file goes). For `record` and the repair, which only ever keep
    /// fewer.
    public static func setLedger(_ routes: [Route], runRoot: String, uid: uid_t, profileID: String) throws {
        guard HelperCore.isValidProfileID(profileID) else { throw HelperCore.Failure.invalidProfileID(profileID) }
        let directory = ledgerDirectory(runRoot: runRoot, uid: uid)
        let key = recordKey(profileID)
        let path = directory + "/" + key
        var unique: [Route] = []
        for route in routes where !unique.contains(route) { unique.append(route) }
        guard !unique.isEmpty else {
            if unlink(path) != 0, errno != ENOENT { throw HelperCore.Failure.system("remove \(path)", errno) }
            return
        }
        guard unique.count <= maxLedgerRoutes else { throw HelperCore.Failure.system("record \(profileID)", ENOSPC) }
        try ensureLedgerDirectory(runRoot: runRoot, uid: uid)
        let text = unique.map { $0.description + "\n" }.joined()
        try HelperCore.checkLines(text, count: unique.count, file: key)
        try replace(path, directory: directory, name: key, with: text)
    }

    static func ensureLedgerDirectory(runRoot: String, uid: uid_t) throws {
        try HelperCore.ensureRootOwnedDir(runRoot)
        try HelperCore.ensureRootOwnedDir(runRoot + "/" + ledgerDirName, mode: 0o700)
        try HelperCore.ensureRootOwnedDir(ledgerDirectory(runRoot: runRoot, uid: uid), mode: 0o700)
    }

    /// Notes, with a new token each time, that routes went unrecorded: a client's acknowledgement of an older token
    /// never clears a newer note.
    static func markNotRecorded(runRoot: String, uid: uid_t) {
        guard (try? ensureLedgerDirectory(runRoot: runRoot, uid: uid)) != nil else { return }
        let directory = ledgerDirectory(runRoot: runRoot, uid: uid)
        let token = String(UInt64.random(in: 1...UInt64.max), radix: 16)
        try? replace(directory + "/" + notRecordedName, directory: directory, name: notRecordedName, with: token + "\n")
    }

    /// The token of the note that routes went unrecorded for the user, until a client acknowledges it; nil without one.
    public static func notRecorded(runRoot: String, uid: uid_t) -> String? {
        guard let text = readOwnText(ledgerDirectory(runRoot: runRoot, uid: uid) + "/" + notRecordedName, maxBytes: 64) else { return nil }
        let token = text.trimmingCharacters(in: .whitespacesAndNewlines)
        return token.isEmpty || !token.allSatisfy(\.isHexDigit) ? nil : token
    }

    /// A client recorded the note with `token` in its activity: the note goes, unless a newer one replaced it.
    public static func acknowledgeNotRecorded(_ token: String, runRoot: String, uid: uid_t) {
        guard notRecorded(runRoot: runRoot, uid: uid) == token else { return }
        unlink(ledgerDirectory(runRoot: runRoot, uid: uid) + "/" + notRecordedName)
    }

    /// Writes `text` to `path` through `.<name>.<pid>.<random>.new` in `directory` (a name no profile ID can have),
    /// renamed over it; not synced (see `publish`).
    static func replace(_ path: String, directory: String, name: String, with text: String) throws {
        // A temporary name of this writer's own: the Linux hooks of two sessions (two processes) may write at once.
        let temporary = directory + "/." + name + ".\(getpid()).\(String(UInt64.random(in: 0...UInt64.max), radix: 16)).new"
        do {
            try HelperCore.writeNewFile(temporary, Data(text.utf8), mode: 0o600)
            guard rename(temporary, path) == 0 else { throw HelperCore.Failure.system("rename \(temporary)", errno) }
        } catch {
            unlink(temporary)
            throw error
        }
    }
}

extension stat {
    /// The last change of the file's data, with its nanoseconds, on the Mac and on Linux.
    var st_mtime_precise: Double {
        #if os(Linux)
        return Double(st_mtim.tv_sec) + Double(st_mtim.tv_nsec) / 1e9
        #else
        return Double(st_mtimespec.tv_sec) + Double(st_mtimespec.tv_nsec) / 1e9
        #endif
    }
}
