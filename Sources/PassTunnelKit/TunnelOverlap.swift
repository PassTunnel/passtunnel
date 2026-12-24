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

    public init(address: String, routes: [String], dnsServers: [String] = [], dnsDomains: [String] = []) {
        self.address = address
        self.routes = routes
        self.dnsServers = dnsServers
        self.dnsDomains = dnsDomains
    }

    public var claims: NetworkClaims {
        NetworkClaims(routes: routes.compactMap { CIDR($0) }, dnsServers: dnsServers, dnsDomains: dnsDomains)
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
    /// Set when both give this computer an address in the same network: that one.
    public var addressNetwork: CIDR?
    public var dnsServers: [String]
    public var otherDNSServers: [String]

    /// - Parameters:
    ///   - config: the profile's OpenVPN config.
    ///   - last: what its tunnel had the last time; nil if that is not known.
    ///   - other: the tunnel that is up.
    public init(config: String, last: TunnelNetwork?, other: TunnelNetwork) {
        let written = OVPNAnalyzer.networkClaims(config)
        let had = last?.claims
        // The server has the last word about DNS. A route that was left out the last time is still one of the profile's.
        let dns = had ?? written
        let mine = NetworkClaims(
            routes: written.ipv4Routes + (had?.ipv4Routes ?? []), fullTunnel: written.fullTunnel || had?.fullTunnel == true,
            dnsServers: dns.dnsServers, dnsDomains: dns.dnsDomains)
        let theirs = NetworkClaims(
            routes: other.claims.ipv4Routes, fullTunnel: other.claims.fullTunnel, dnsServers: other.claims.dnsServers,
            dnsDomains: other.claims.dnsDomains)

        let summary = OverlapSummary(mine.overlaps(with: theirs))
        routes = summary.routes
        domains = summary.domains
        takesAllTraffic = summary.firstTakesAllTraffic
        otherTakesAllTraffic = summary.secondTakesAllTraffic
        everyName = Self.takesEveryName(mine) && Self.takesEveryName(theirs)
        dnsServers = mine.dnsServers
        otherDNSServers = theirs.dnsServers
        if let mine = last?.ownNetwork, let theirs = other.ownNetwork, let a = CIDR.host(last?.address ?? ""), let b = CIDR.host(other.address),
            mine.contains(b) || theirs.contains(a)
        {
            addressNetwork = mine.prefixLength <= theirs.prefixLength ? mine : theirs
        }
    }

    private static func takesEveryName(_ claims: NetworkClaims) -> Bool { !claims.dnsServers.isEmpty && claims.dnsDomains.isEmpty }
}
