import Foundation

/// What a tunnel has on this computer once it is up, as the service on Windows reports it (`TunnelInfo` in
/// windows/PassTunnel.ServiceClient/Protocol.cs).
public struct TunnelNetwork: Decodable, Sendable {
    /// Of this computer in the tunnel, without a prefix.
    public var address: String
    /// The tunnel's own network first. `0.0.0.0/0` alone stands for all traffic.
    public var routes: [String]
    /// Empty: DNS is as it was.
    public var dnsServers: [String]
    /// The only names the DNS servers are asked for. Empty: every name.
    public var dnsDomains: [String]
    /// The service has left something out, because of another tunnel for example.
    public var isPart: Bool?
    /// What that is, in the service's words: "route 10.90.0.0/16 (past the tunnel of …)". Only asked of a tunnel that is up.
    public var leftOut: [String]?
    /// Networks that go past the tunnel although they are within `routes`: what a Cisco AnyConnect server excludes.
    public var excluded: [String]?

    public init(
        address: String, routes: [String], dnsServers: [String] = [], dnsDomains: [String] = [], isPart: Bool? = nil, leftOut: [String]? = nil,
        excluded: [String]? = nil
    ) {
        self.address = address
        self.routes = routes
        self.dnsServers = dnsServers
        self.dnsDomains = dnsDomains
        self.isPart = isPart
        self.leftOut = leftOut
        self.excluded = excluded
    }

    public var claims: NetworkClaims {
        NetworkClaims(routes: routes.compactMap { CIDR($0) }, dnsServers: dnsServers, dnsDomains: dnsDomains, maxRoutes: .max)
    }

    /// The network the address is in. The address alone when all traffic goes through the tunnel, because then nobody says it.
    var ownNetwork: CIDR? {
        guard let host = CIDR.host(address) else { return nil }
        if let first = routes.first.flatMap({ CIDR($0) }), first.prefixLength > 0, first.contains(host) { return first }
        return host
    }
}

/// What a profile that is about to connect and a tunnel that is up would both take, on Windows. The Mac asks
/// `ConnectionManager.overlaps`, which knows what the server pushed; here only what the tunnel had the last time is known.
/// IPv6 does not count: the tunnels on Windows do not carry it.
public struct TunnelOverlap: Equatable, Sendable {
    public var routes: [CIDR]
    public var domains: [String]
    /// Both want every name of this computer asked at their own servers.
    public var everyName: Bool
    /// Which of the two carries all traffic, if that meets something of the other.
    public var takesAllTraffic: Bool
    public var otherTakesAllTraffic: Bool
    /// One carries all traffic, and the other does too, or takes more than a /8 of the public internet. Or the profile carries all
    /// traffic, and the tunnel that is up has routes past it: the other way round the service leaves those out. It refuses the
    /// second one (`RoutePolicy`).
    public var trafficConflict: Bool
    /// Set when one gives this computer an address in a network that the other uses too: that network. The service then
    /// refuses the second one (`AddressPolicy.CheckBeside`). It also does for a VPN server in it, which nobody knows here.
    public var addressNetwork: CIDR?
    public var dnsServers: [String]
    public var otherDNSServers: [String]

    /// - Parameters:
    ///   - config: the profile's OpenVPN config. For Cisco AnyConnect, which has none, a line `remote` with its server.
    ///   - last: what its tunnel had the last time; nil if that is not known.
    ///   - other: the tunnel that is up.
    ///   - otherConfig: the OpenVPN config of its profile; nil if that is not known. Only this, `other.leftOut` and
    ///     `other.excluded` say which routes go past the tunnel, and not those that an OpenVPN server gave.
    public init(config: String, last: TunnelNetwork?, other: TunnelNetwork, otherConfig: String? = nil) {
        let written = OVPNAnalyzer.networkClaims(config, ignoresNoexec: true)
        let had = last?.claims
        let isFull = written.fullTunnel || had?.fullTunnel == true
        let writtenDNS = Self.dns(of: config, isFull: isFull)
        // The server has the last word about DNS, if all of that was set. A route that was left out the last time is still one of the profile's.
        let dns = last?.isPart == true ? Self.together(had, writtenDNS) : had ?? writtenDNS
        let mine = NetworkClaims(
            routes: written.ipv4Routes + (had?.ipv4Routes ?? []), fullTunnel: isFull,
            dnsServers: dns.dnsServers, dnsDomains: dns.dnsDomains, maxRoutes: .max)
        let theirs = NetworkClaims(
            routes: other.claims.ipv4Routes, fullTunnel: other.claims.fullTunnel, dnsServers: other.claims.dnsServers,
            dnsDomains: other.claims.dnsDomains, maxRoutes: .max)

        let summary = OverlapSummary(mine.overlaps(with: theirs))
        routes = summary.routes
        domains = summary.domains
        takesAllTraffic = summary.firstTakesAllTraffic
        otherTakesAllTraffic = summary.secondTakesAllTraffic
        everyName = Self.takesEveryName(mine) && Self.takesEveryName(theirs)
        dnsServers = mine.dnsServers
        otherDNSServers = theirs.dnsServers
        let (carriesAll, isOtherFull) = (Self.carriesAll(mine), Self.carriesAll(theirs))
        let otherPast = RoutesPastTunnel(otherConfig ?? "", leftOut: other.leftOut ?? [], excluded: other.excluded ?? [], beside: config)
        trafficConflict =
            carriesAll && (isOtherFull || Self.isLarge(theirs) || !otherPast.exceptToServers.isEmpty)
            || isOtherFull && Self.isLarge(mine)
        if let network = last?.ownNetwork, let otherNetwork = other.ownNetwork {
            if network.overlaps(otherNetwork) {
                addressNetwork = network.contains(otherNetwork) ? network : otherNetwork
            } else if (theirs.ipv4Routes + otherPast.all + theirs.dnsServers.compactMap { CIDR.host($0) }).contains(where: { network.contains($0) }) {
                addressNetwork = network
            }
        }
    }

    /// Addresses that never leave the computer or its own network: `Ipv4.Reserved` of the service.
    private static let reserved = ["0.0.0.0/8", "127.0.0.0/8", "169.254.0.0/16", "224.0.0.0/3"].compactMap { CIDR($0) }

    /// What nobody on the internet has: these, those for private networks, for providers (CGNAT), for examples and for measurements.
    private static let notPublic =
        reserved
        + [
            "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "192.0.0.0/24", "192.0.2.0/24", "198.18.0.0/15",
            "198.51.100.0/24", "203.0.113.0/24"
        ].compactMap { CIDR($0) }

    /// More of the public internet than a /8, all routes together.
    private static func isLarge(_ claims: NetworkClaims) -> Bool {
        size(claims.ipv4Routes + notPublic) - size(notPublic) > 1 << 24
    }

    /// Some servers push all addresses in many parts, or leave out those that never leave a network.
    private static func carriesAll(_ claims: NetworkClaims) -> Bool {
        claims.fullTunnel || size(claims.ipv4Routes + reserved) == 1 << 32
    }

    /// How many IPv4 addresses these have together, each counted once.
    private static func size(_ networks: [CIDR]) -> UInt64 {
        var (size, next): (UInt64, UInt64) = (0, 0)
        for network in networks.sorted() {
            let end = network.low + 1 << UInt64(32 - network.prefixLength)
            guard end > next else { continue }
            size += end - max(next, network.low)
            next = end
        }
        return size
    }

    /// The DNS lines of a config as the service reads them (`DnsPolicy`), and not as the Mac does: `DOMAIN-ROUTE` says nothing there, a
    /// `dns server` counts before all of `dhcp-option`, and only the first that plain DNS on port 53 reaches. All traffic means every name.
    private static func dns(of config: String, isFull: Bool) -> NetworkClaims {
        var plain: [String] = []
        var servers: [Int: (addresses: [String], domains: [String], isPlain: Bool)] = [:]
        for words in OVPNAnalyzer.directives(config) {
            if words[0] == "dhcp-option", words.count == 3, words[1] == "DNS" {
                plain.append(words[2])
            } else if words[0] == "dns", words.count > 4, words[1] == "server", let number = Int(words[2]) {
                var server = servers[number] ?? ([], [], true)
                switch words[3] {
                case "address": server.addresses += words[4...]
                case "resolve-domains": server.domains += words[4...]
                case "transport": server.isPlain = words[4].lowercased() == "plain"
                default: break
                }
                servers[number] = server
            }
        }
        let hasPort53 = { (address: String) in OVPNAnalyzer.dnsAddress(address) == address || address.hasSuffix(":53") }
        let first = servers.sorted { $0.key < $1.key }.map(\.value).first { $0.isPlain && $0.addresses.allSatisfy(hasPort53) }
        let addresses = servers.isEmpty ? plain : first?.addresses ?? []
        return NetworkClaims(
            dnsServers: addresses.map(OVPNAnalyzer.dnsAddress).filter { CIDR.host($0)?.isIPv6 == false },
            dnsDomains: isFull ? [] : first?.domains ?? [])
    }

    /// The DNS of both. Without a name it is for every name.
    private static func together(_ had: NetworkClaims?, _ written: NetworkClaims) -> NetworkClaims {
        guard let had, !had.dnsServers.isEmpty else { return written }
        guard !written.dnsServers.isEmpty else { return had }
        let isForAll = takesEveryName(had) || takesEveryName(written)
        return NetworkClaims(dnsServers: had.dnsServers, dnsDomains: isForAll ? [] : had.dnsDomains + written.dnsDomains)
    }

    private static func takesEveryName(_ claims: NetworkClaims) -> Bool { !claims.dnsServers.isEmpty && claims.dnsDomains.isEmpty }
}

/// The `route … net_gateway` lines of a config that the service has set: what the computer reaches as if there was no tunnel.
private struct RoutesPastTunnel {
    let all: [CIDR]
    /// Without the ways to the servers of both profiles: the service sees to those anyway. One with a name can have any address, so for each
    /// of those one single address counts as that.
    let exceptToServers: [CIDR]

    /// - Parameters:
    ///   - leftOut: what the service has not set of it.
    ///   - excluded: what the server excludes, which has no line.
    ///   - other: the config of the other profile.
    init(_ config: String, leftOut: [String], excluded: [String], beside other: String) {
        let lines = OVPNAnalyzer.directives(config)
        let notSet = leftOut.compactMap { line in
            let words = line.split(separator: " ")
            return words.count > 1 && words[0] == "route" ? CIDR(String(words[1])) : nil
        }
        let written = lines.compactMap { words -> CIDR? in
            guard words[0] == "route", words.count > 3, words[3] == "net_gateway" else { return nil }
            let route = CIDR(address: words[1], netmask: words[2] == "default" ? "255.255.255.255" : words[2])
            return notSet.contains { $0 == route } ? nil : route
        }
        all = written + excluded.compactMap { CIDR($0) }
        let servers = (lines + OVPNAnalyzer.directives(other)).filter { $0[0] == "remote" && $0.count > 1 }.map { CIDR.host($0[1]) }
        let others = Set(all).subtracting(servers.compactMap { $0 })
        exceptToServers = others.filter { !$0.isHost } + others.filter(\.isHost).sorted().dropFirst(servers.filter { $0 == nil }.count)
    }
}
