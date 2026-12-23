using System.Net;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Everything a session sets besides the address: decided in one place, before anything is changed. `LeftOut` is what the user can miss. `Log` has
/// all that was not set.
internal sealed record TunnelSetup(Change[] Changes, FilterRule[] Filters, string Summary, string[] LeftOut, TunnelInfo Tunnel, string[] Log)
{
    private const int MaxLeftOut = 20, MaxLogged = 50;

    /// `others` and `toServer` are as for `RoutePolicy.Plan`, `pushed` is what `PushedOptions` found.
    public static TunnelSetup Make(
        TunnelAddress tunnel, TunnelAdapter adapter, CheckedConfig config, ReportedRoutes reported, string[] pushed,
        IReadOnlyCollection<Route> others, Route? toServer, NameResolution resolution)
    {
        // OpenVPN would have dropped these itself, had the service not been first.
        pushed = config.IgnoresPushedRoutes ? [] : [.. pushed.Where(option => PullFilters.LetThrough(config.PullFilters, option))];
        string[] Arguments(string name) =>
            [.. pushed.Where(option => option.StartsWith(name + " ")).Select(option => option.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "")];

        var plan = RoutePolicy.Plan(
            tunnel, adapter.Luid, reported with { Ipv6Routes = [.. reported.Ipv6Routes, .. Arguments("route-ipv6")] }, others, toServer);
        var leftOut = new List<string>(plan.LeftOut);
        leftOut.AddRange(Arguments("ifconfig-ipv6").Select(address => $"address {OpenVpnControl.Clean(address)} (IPv6)"));
        var changes = new List<Change>(plan.Routes.Select(RouteChange.From));
        var summary = plan.IsFull ? "all IPv4 traffic" : $"{plan.Routes.Count(route => route.Adapter == adapter.Luid)} routes";

        string[] through = plan.IsFull ? ["0.0.0.0/0"]
            : [$"{tunnel.Network}", .. plan.Routes.Where(route => route.Adapter == adapter.Luid).Select(route => $"{route.Prefix}")];
        var info = new TunnelInfo($"{tunnel.Address}", through, [], []);

        var dns = DnsPolicy.Read(config.DnsOptions, pushed.Where(option => option.StartsWith("dns ") || option.StartsWith("dhcp-option ")));
        if (dns == null) summary += plan.IsFull ? "; no DNS server, so names do not resolve" : "; DNS as before";
        else
        {
            leftOut.AddRange(dns.LeftOut);
            bool IsReached(IPAddress server) => RoutePolicy.GoesThroughTunnel(server, tunnel, adapter.Luid, plan, others);
            var servers = dns.Servers;
            if (plan.IsFull)
            {
                // The filter lets no other through.
                servers = [.. servers.Where(IsReached)];
                leftOut.AddRange(dns.Servers.Except(servers).Select(server => $"DNS server {server} (not reached through the tunnel)"));
                if (servers.Length == 0) throw new RefusedException("dns_not_reachable", "no DNS server is reached through the tunnel");
            }
            else if (servers.Where(server => !IsReached(server)).ToArray() is { Length: > 0 } outside)
                summary += $"; outside the tunnel: {string.Join(", ", outside.AsEnumerable())}";

            // With a full tunnel, the servers of other adapters cannot be asked for the other names.
            var isForAll = plan.IsFull || dns.Domains.Length == 0;
            // With the dot a name stands for everything below it, without it for itself.
            string[] wanted = isForAll ? ["."] : [.. dns.Domains.SelectMany(domain => new[] { domain, "." + domain })];
            // Names that somebody else has a rule for stay with them. Group policy leaves none.
            var hasPolicy = resolution.HasPolicy;
            var taken = hasPolicy ? ["."] : resolution.NamesOfOthers();
            string[] names = [.. wanted.Where(name => !taken.Any(rule => NameResolution.IsCovered(name, rule)))];
            var reason = hasPolicy ? "group policy has rules for names" : "another program has a rule for it";
            if (plan.IsFull && names.Length == 0) throw new RefusedException("dns_conflict", hasPolicy ? reason : "another program has a rule for every name");
            leftOut.AddRange(wanted.Except(names).Select(name => name.TrimStart('.')).Distinct()
                .Select(name => $"DNS for {(name == "" ? "every name" : name)} ({reason})"));
            if (names.Length == 0) summary += "; DNS as before";
            else
            {
                // The rule is first, and so goes last: names below a search domain are never asked for elsewhere because of it.
                changes.Add(NameResolution.NewRule(names, string.Join(';', servers.AsEnumerable())));
                if (isForAll) changes.Add(new AdapterDnsChange(adapter.Id, string.Join(',', servers.AsEnumerable()), string.Join(',', dns.Search)));
                // With split DNS the adapter gets nothing. Windows may ask its servers for any name, and would add its search domains to short
                // names that are not the VPN's, among them "wpad", by which it looks for a proxy.
                else leftOut.AddRange(dns.Search.Select(domain => $"search domain {domain} (only some names go to the VPN)"));
                info = info with
                {
                    DnsServers = [.. servers.Select(server => $"{server}")], DnsDomains = isForAll ? [] : [.. names.Select(name => name.TrimStart('.')).Distinct()]
                };
                summary += $"; DNS {string.Join(", ", info.DnsServers)} for {(isForAll ? "every name" : string.Join(", ", info.DnsDomains))}";
            }
        }

        // A server can send the same thing twice.
        leftOut = [.. leftOut.Distinct()];
        string[] log = [.. leftOut.Select(text => $"left out: {text}"), .. plan.NotNeeded.Distinct().Select(text => $"not needed: {text}")];
        if (log.Length > MaxLogged) log = [.. log.Take(MaxLogged), $"{log.Length - MaxLogged} more"];
        if (leftOut.Count > MaxLeftOut) leftOut = [.. leftOut.Take(MaxLeftOut), $"{leftOut.Count - MaxLeftOut} more"];
        return new TunnelSetup(
            [.. changes],
            plan.IsFull || plan.BlocksIpv6 ? TunnelFilter.Rules(adapter.Luid, reported.Server, plan.IsFull, plan.BlocksIpv6) : [],
            summary, [.. leftOut], info, log);
    }
}
