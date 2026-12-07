import Foundation
import PassTunnelShared
import PassTunnelVPNConfig

/// The kernel's route for each numeric address of a target.
public struct RouteReport: Encodable {
    public enum ResolveError: String, Encodable {
        case timeout = "resolve_timeout"
        case failed = "resolve_failed"
    }

    public struct Route: Encodable {
        public var destination: String
        public var prefixLength: Int
    }

    public struct Address: Encodable {
        public enum Via: String, Encodable { case tunnel, outside, none }

        public var address: String
        public var via: Via
        public var interface: String?
        public var gateway: String?
        public var route: Route?
        public var profileID: String?
        public var profileName: String?
        public var bypassEntry: String?
        public var bypassProfileID: String?
    }

    public var target: String
    public var addresses: [Address]
    public var resolveError: ResolveError?
}

final class ResolverSlots: Sendable {
    static let shared = ResolverSlots(capacity: 8)

    private let semaphore: DispatchSemaphore

    init(capacity: Int) {
        semaphore = DispatchSemaphore(value: capacity)
    }

    func tryAcquire() -> Bool {
        semaphore.wait(timeout: .now()) == .success
    }

    func release() {
        semaphore.signal()
    }
}

public struct RouteLookup: Sendable {
    static let maxTargetLength = 253
    static let maxAddresses = 8
    private static let maxBypassNames = 8

    struct ConnectedProfile {
        var id: String
        var name: String
        var interface: String?
        var bypassEntries: [RouteEntry] = []
    }

    struct Match: Sendable {
        var network: IPNetwork
        var interface: String
        var gateway: String?
    }

    private let resolve: @Sendable (String) -> [IPAddress]
    private let readRoute: @Sendable (IPAddress) throws -> Match?
    private let resolveTimeout: TimeInterval
    private let resolverSlots: ResolverSlots

    public init() {
        self.init(
            resolve: { HostResolver.lookup($0) },
            readRoute: { try KernelRouteLookup.get($0) })
    }

    init(
        resolve: @escaping @Sendable (String) -> [IPAddress],
        readRoute: @escaping @Sendable (IPAddress) throws -> Match?,
        resolveTimeout: TimeInterval = 3,
        resolverSlots: ResolverSlots = .shared
    ) {
        self.resolve = resolve
        self.readRoute = readRoute
        self.resolveTimeout = min(resolveTimeout, 3)
        self.resolverSlots = resolverSlots
    }

    static func entry(_ target: String) throws -> RouteEntry {
        guard target.utf8.count <= maxTargetLength, let entry = RouteEntry.parse(target) else {
            throw AutomationError(.invalidArgument, String(localized: "Target must be an address, network or host name (at most 253 characters)."))
        }
        return entry
    }

    @MainActor
    func lookup(_ target: String, connectedProfiles: () async -> [ConnectedProfile]) async throws -> RouteReport {
        let entry = try Self.entry(target)
        let addresses: [IPAddress]
        if let network = entry.network {
            addresses = [network.address]
        } else {
            guard let resolved = await resolve(entry.text, until: .now() + resolveTimeout) else {
                return RouteReport(target: target, addresses: [], resolveError: .timeout)
            }
            guard !resolved.isEmpty else { return RouteReport(target: target, addresses: [], resolveError: .failed) }
            var seen = Set<IPAddress>()
            var unique: [IPAddress] = []
            for address in resolved where seen.insert(address).inserted {
                unique.append(address)
                if unique.count == Self.maxAddresses { break }
            }
            addresses = unique
        }

        try Task.checkCancellation()
        async let routeMatches = readRoutes(addresses)
        let profiles = await connectedProfiles()
        let matches = try await routeMatches
        var result = zip(addresses, matches).map { address, match -> RouteReport.Address in
            guard let match else {
                return RouteReport.Address(address: address.description, via: .none)
            }
            let profile = profiles.first { $0.interface == match.interface }
            let tunnel = profile != nil || ServerRoutes.isTunnelInterface(match.interface)
            return RouteReport.Address(
                address: address.description, via: tunnel ? .tunnel : .outside, interface: match.interface,
                gateway: match.gateway,
                route: RouteReport.Route(destination: match.network.address.description, prefixLength: match.network.prefixLength),
                profileID: profile?.id, profileName: profile?.name)
        }
        let outside = result.indices.filter { result[$0].via == .outside && addresses[$0].family == .ipv4 }
        if !outside.isEmpty {
            let bypasses = profiles.flatMap { profile in profile.bypassEntries.map { (profile.id, $0) } }
            let targetAddresses = entry.network == nil ? [entry.text: addresses] : [:]
            let resolved = await resolveBypass(bypasses.map { $0.1 }, reusing: targetAddresses)
            for index in outside {
                let address = addresses[index]
                if let (id, bypass) = bypasses.first(where: { _, bypass in
                    bypass.network?.contains(address) == true || resolved[bypass.text]?.contains(address) == true
                }) {
                    result[index].bypassEntry = bypass.text
                    result[index].bypassProfileID = id
                }
            }
        }
        try Task.checkCancellation()
        return RouteReport(target: target, addresses: result)
    }

    private func readRoutes(_ addresses: [IPAddress]) async throws -> [Match?] {
        try await withThrowingTaskGroup(of: (Int, Match?).self) { group in
            for (index, address) in addresses.enumerated() {
                group.addTask {
                    let match: Match? = try await withCheckedThrowingContinuation { continuation in
                        DispatchQueue.global().async {
                            continuation.resume(with: Result { try readRoute(address) })
                        }
                    }
                    return (index, match)
                }
            }
            var matches = [Match?](repeating: nil, count: addresses.count)
            for try await (index, match) in group { matches[index] = match }
            return matches
        }
    }

    private func resolveBypass(_ entries: [RouteEntry], reusing cached: [String: [IPAddress]]) async -> [String: [IPAddress]] {
        let deadline = DispatchTime.now() + resolveTimeout
        var seen = Set(cached.keys)
        return await withTaskGroup(of: (String, [IPAddress]?).self) { group in
            var count = 0
            for entry in entries where entry.network == nil && seen.insert(entry.text).inserted {
                let name = entry.text
                group.addTask { (name, await resolve(name, until: deadline)) }
                count += 1
                if count == Self.maxBypassNames { break }
            }
            var resolved = cached
            for await (name, addresses) in group { resolved[name] = addresses }
            return resolved
        }
    }

    /// The deadline releases the client; the worker returns its slot when the system resolver exits.
    /// Reject immediately if all slots are still occupied by earlier calls.
    private func resolve(_ name: String, until deadline: DispatchTime) async -> [IPAddress]? {
        await withCheckedContinuation { continuation in
            guard DispatchTime.now() < deadline, resolverSlots.tryAcquire() else {
                continuation.resume(returning: nil)
                return
            }
            let once = OnceContinuation(continuation)
            DispatchQueue.global().asyncAfter(deadline: deadline) { once.resume(nil) }
            DispatchQueue.global().async {
                let addresses = DispatchTime.now() < deadline ? resolve(name) : nil
                resolverSlots.release()
                once.resume(DispatchTime.now() < deadline ? addresses : nil)
            }
        }
    }
}

/// Per-destination kernel queries. RoutingTable's dumps are for full-tunnel detection and do
/// not contain gateways, or all destinations on both platforms.
enum KernelRouteLookup {
    static func get(_ address: IPAddress, runner: ToolRunning = SystemToolRunner()) throws -> RouteLookup.Match? {
        let target = address.description
        let deadline = DispatchTime.now() + 2
        #if os(macOS)
        let family = address.family == .ipv4 ? "-inet" : "-inet6"
        guard let data = try run("/sbin/route", ["-n", "get", family, target], until: deadline, with: runner) else { return nil }
        return parseMac(String(decoding: data, as: UTF8.self), target: address)
        #elseif os(Linux)
        guard let ip = ["/usr/sbin/ip", "/sbin/ip", "/usr/bin/ip", "/bin/ip"].first(where: FileManager.default.isExecutableFile(atPath:))
        else { throw unavailable() }
        let family = address.family == .ipv4 ? "-4" : "-6"
        let args = ["-j", family, "route", "get"]
        // The resolved reply has the selected next hop, even for multipath. fibmatch has its prefix.
        guard let resolved = try run(ip, args + [target], until: deadline, with: runner),
            let matched = try run(ip, args + ["fibmatch", target], until: deadline, with: runner)
        else { return nil }
        return parseLinux(resolved: resolved, matched: matched, target: address)
        #else
        throw unavailable()
        #endif
    }

    private static func run(_ path: String, _ args: [String], until deadline: DispatchTime, with runner: ToolRunning) throws -> Data? {
        let now = DispatchTime.now().uptimeNanoseconds
        guard now < deadline.uptimeNanoseconds else { return nil }
        let remaining = TimeInterval(deadline.uptimeNanoseconds - now) / 1_000_000_000
        do {
            let result = try runner.run(path, args, environment: ["LC_ALL": "C"], input: Data(), timeout: remaining)
            return result.status == 0 ? result.output : nil
        } catch is ToolTimeout {
            return nil
        } catch {
            throw unavailable()
        }
    }

    private static func unavailable() -> AutomationError {
        AutomationError(.internal, String(localized: "Could not run the system route tool."))
    }

    static func parseMac(_ output: String, target: IPAddress) -> RouteLookup.Match? {
        var fields: [String: String] = [:]
        for line in output.split(whereSeparator: \.isNewline) {
            let parts = line.split(separator: ":", maxSplits: 1)
            if parts.count == 2 {
                fields[parts[0].trimmingCharacters(in: .whitespaces)] = parts[1].trimmingCharacters(in: .whitespaces)
            }
        }
        guard let destination = fields["destination"], let interface = fields["interface"], !interface.isEmpty else { return nil }
        // route prints "default" for an all-zero IPv4 destination even with a nonzero mask.
        let zero = target.masked(0)
        guard let address = destination == "default" ? zero : numericAddress(destination) else { return nil }
        let prefixLength: Int
        if let text = fields["mask"] {
            guard let mask = text == "default" ? zero : numericAddress(text), mask.family == address.family else { return nil }
            prefixLength = mask.bytes.reduce(0) { $0 + $1.nonzeroBitCount }
            guard IPAddress.mask(family: mask.family, length: prefixLength) == mask else { return nil }
        } else {
            prefixLength = destination == "default" ? 0 : address.family.bits
        }
        guard let network = IPNetwork(address: address, prefixLength: prefixLength), network.contains(target) else { return nil }
        let gateway = fields["gateway"].flatMap { numericAddress($0) == nil ? nil : $0 }
        return RouteLookup.Match(network: network, interface: interface, gateway: gateway)
    }

    private struct LinuxReply: Decodable {
        var dst: String?
        var dev: String?
        var gateway: String?
        var via: Via?

        struct Via: Decodable { var host: String }
    }

    static func parseLinux(resolved: Data, matched: Data, target: IPAddress) -> RouteLookup.Match? {
        let decoder = JSONDecoder()
        guard let hop = (try? decoder.decode([LinuxReply].self, from: resolved))?.first,
            let interface = hop.dev, !interface.isEmpty,
            let route = (try? decoder.decode([LinuxReply].self, from: matched))?.first,
            let destination = route.dst
        else { return nil }
        let network: IPNetwork?
        if destination == "default" {
            network = IPNetwork(address: target, prefixLength: 0)
        } else {
            network = IPNetwork(destination) ?? IPAddress(destination).map(IPNetwork.host)
        }
        guard let network, network.contains(target) else { return nil }
        return RouteLookup.Match(network: network, interface: interface, gateway: hop.gateway ?? hop.via?.host)
    }

    private static func numericAddress(_ text: String) -> IPAddress? {
        IPAddress(String(text.prefix { $0 != "%" }))
    }
}
