using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// The DNS of a tunnel, checked. `Domains` are the only names that go to the servers; empty means every name.
internal sealed record DnsSettings(IPAddress[] Servers, string[] Search, string[] Domains, string[] LeftOut)
{
    /// Every name although it has `Domains`.
    public bool IsForEveryName { get; init; }

    /// A server that is not reached through the tunnel is not asked at all.
    public bool OnlyThroughTunnel { get; init; }
}

/// Reads `dns` and `dhcp-option` as OpenVPN and PassTunnel on the Mac do (docs/ARCHITECTURE.md, docs/LINUX.md). The values
/// come from the server or the profile, so they are hostile input: they end up in the registry and decide where names are asked.
internal static partial class DnsPolicy
{
    /// As on Linux (`DNSSettings`).
    public const int MaxServers = 8, MaxDomains = 16;

    /// What an AnyConnect server may name.
    public const int MaxNames = 256, MaxSearch = 64;

    private sealed class Server
    {
        public List<string> Addresses { get; } = [];
        public List<string> Domains { get; } = [];
        public string Transport { get; set; } = "plain";
    }

    /// Labels of 1 to 63 letters, digits, `-` and `_`, none starting or ending with `-` (`DomainName` in Swift).
    [GeneratedRegex(@"\A(?!-)[a-z0-9_-]{1,63}(?<!-)(?:\.(?!-)[a-z0-9_-]{1,63}(?<!-))*\z")]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"\A(?:\[(?<v6>[0-9A-Fa-f:.]+)\]|(?<v4>[0-9.]+)):(?<port>\d{1,5})\z")]
    private static partial Regex PortPattern();

    /// `profile` has the words of each option, `pushed` the text of those the profile lets through. Null when nobody names a server:
    /// then DNS stays as it is.
    public static DnsSettings? Read(string[][] profile, IEnumerable<string> pushed)
    {
        var search = new List<string>();
        var (dhcpServers, dhcpDomains) = (new List<string>(), new List<string>());
        string? dhcpDomain = null;

        SortedDictionary<int, Server> ReadAll(IEnumerable<string[]> options, int lowest)
        {
            var servers = new SortedDictionary<int, Server>();
            foreach (var words in options)
            {
                if (words is ["dhcp-option", "DNS" or "DNS6", var address]) dhcpServers.Add(address);
                else if (words is ["dhcp-option", "DNS" or "DNS6", ..]) throw Refuse(words);
                else if (words is ["dhcp-option", "DOMAIN" or "ADAPTER_DOMAIN_SUFFIX", var domain]) dhcpDomain = domain;
                else if (words is ["dhcp-option", "DOMAIN-SEARCH", var more]) dhcpDomains.Add(more);
                else if (words is ["dhcp-option", ..]) { /* WINS, NTP and others are not DNS. */ }
                else if (words is ["dns", "search-domains", _, ..]) search.AddRange(words[2..]);
                else if (words is ["dns", "server", var number, var what, _, ..]
                    && int.TryParse(number, out var priority) && priority >= lowest && priority <= 127)
                {
                    if (!servers.TryGetValue(priority, out var server)) servers[priority] = server = new Server();
                    if (what == "address") server.Addresses.AddRange(words[4..]);
                    else if (what == "resolve-domains") server.Domains.AddRange(words[4..]);
                    else if (what == "transport") server.Transport = words[4].ToLowerInvariant();
                    // `dnssec` and `sni` change nothing on Linux either.
                }
                else throw Refuse(words);
            }
            return servers;
        }

        var all = ReadAll(profile, lowest: -128);
        // A pushed server replaces the profile's with the same number.
        foreach (var (priority, server) in ReadAll(pushed.Select(Words), lowest: 0)) all[priority] = server;

        if (all.Count == 0)
        {
            if (dhcpServers.Count == 0) return null;
            return Check(dhcpServers, dhcpDomain == null ? dhcpDomains : [dhcpDomain, .. dhcpDomains], []);
        }
        if (all.Values.Any(server => server.Addresses.Count == 0)) throw new RefusedException("dns_not_allowed", "a server without an address");
        // The first that plain DNS on port 53 reaches.
        var usable = all.Values.FirstOrDefault(server => server.Transport == "plain" && server.Addresses.All(address => Port(address) == 53))
            ?? throw new RefusedException("dns_not_supported", "no server speaks plain DNS on port 53");
        return Check(usable.Addresses, search, usable.Domains);
    }

    /// What an AnyConnect server says, as the Mac takes it (`OpenConnectPlan`): its default domains belong to its servers as well as the names it sends there. Null without a server.
    public static DnsSettings? Read(string[] servers, string[] search, string[] names, bool isForEveryName)
    {
        if (servers.Length == 0) return null;
        var read = Check([.. servers], [.. search], [.. names], MaxSearch, MaxNames);
        return read with { Domains = [.. read.Domains.Union(read.Search)], IsForEveryName = isForEveryName, OnlyThroughTunnel = true };
    }

    /// Only plain words: OpenVPN's rules for quotes and escapes are not repeated here, and no address or domain needs them.
    private static string[] Words(string option)
    {
        if (option.Any(c => c is < ' ' or > '~' or '"' or '\'' or '\\' or '#' or ';')) throw Refuse([option]);
        return option.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static int Port(string address) =>
        PortPattern().Match(address) is { Success: true } match ? int.Parse(match.Groups["port"].Value) : 53;

    private static DnsSettings Check(List<string> addresses, List<string> search, List<string> domains, int maxSearch = MaxDomains, int maxDomains = MaxDomains)
    {
        var servers = new List<IPAddress>();
        var leftOut = new List<string>();
        foreach (var text in addresses.Distinct())
        {
            var match = PortPattern().Match(text);
            var plain = !match.Success ? text : match.Groups["v4"].Success ? match.Groups["v4"].Value : match.Groups["v6"].Value;
            if (plain.Contains(':') && IPAddress.TryParse(plain, out var other) && other.AddressFamily == AddressFamily.InterNetworkV6)
                leftOut.Add($"DNS server {other} (IPv6)");
            else if (Ipv4.Parse(plain) is { } address && !Ipv4.IsReserved(new IPNetwork(address, 32))) servers.Add(address);
            else throw Refuse(["DNS server", text]);
        }
        if (servers.Count == 0) throw new RefusedException("dns_not_supported", "every DNS server has an IPv6 address");
        if (servers.Count > MaxServers) throw new RefusedException("dns_not_allowed", $"more than {MaxServers} DNS servers");
        return new DnsSettings([.. servers.Distinct()], Normalize(search, maxSearch), Normalize(domains, maxDomains), [.. leftOut]);
    }

    private static string[] Normalize(List<string> names, int most)
    {
        var domains = names.Select(name =>
        {
            var domain = name.ToLowerInvariant();
            if (domain.EndsWith('.')) domain = domain[..^1];
            return domain.Length <= 253 && DomainPattern().IsMatch(domain) ? domain : throw Refuse(["domain", name]);
        }).Distinct().ToArray();
        return domains.Length <= most ? domains : throw new RefusedException("dns_not_allowed", $"more than {most} domains");
    }

    private static RefusedException Refuse(string[] words) => new("dns_not_allowed", OpenVpnControl.Clean(string.Join(' ', words)));
}
