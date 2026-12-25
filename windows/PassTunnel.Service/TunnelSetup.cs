using System.Net;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Everything a session sets besides the address: decided in one place, before anything is changed. `LeftOut` is what the user can miss. `Log` has
/// all that was not set. `Ways` are the routes to VPN servers among `Changes`. `Names` are those that no later connection gets, as in `NameRuleChange`.
internal sealed record TunnelSetup(
    Change[] Changes, bool IsFull, bool BlocksIpv6, string Summary, string[] LeftOut, TunnelInfo Tunnel, string[] Log, RouteChange[] Ways, string[] Names)
{
    private const int MaxLeftOut = 20, MaxLogged = 50;

    /// Names without a dot that companies use inside. Any other is a part of the internet, such as "com".
    private static readonly string[] Inside = ["corp", "home", "internal", "intranet", "lan", "local", "private"];

    /// <param name="name">With or without a dot in front.</param>
    private static bool IsTopLevel(string name) => name.TrimStart('.') is { Length: > 0 } label && !label.Contains('.') && !Inside.Contains(label);

    /// `others`, `toServer` and `neighbours` are as for `RoutePolicy.Plan`, `pushed` is what `PushedOptions` found.
    public static TunnelSetup Make(
        TunnelAddress tunnel, TunnelAdapter adapter, CheckedConfig config, ReportedRoutes reported, string[] pushed,
        IReadOnlyCollection<Route> others, Route? toServer, NameResolution resolution, IReadOnlyCollection<Neighbour>? neighbours = null)
    {
        // OpenVPN would have dropped these itself, had the service not been first.
        pushed = config.IgnoresPushedRoutes ? [] : [.. pushed.Where(option => PullFilters.LetThrough(config.PullFilters, option))];
        string[] Arguments(string name) =>
            [.. pushed.Where(option => option.StartsWith(name + " ")).Select(option => option.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? "")];

        return Make(
            tunnel, adapter, reported with { Ipv6Routes = [.. reported.Ipv6Routes, .. Arguments("route-ipv6")] },
            () => DnsPolicy.Read(config.DnsOptions, pushed.Where(option => option.StartsWith("dns ") || option.StartsWith("dhcp-option "))),
            [.. Arguments("ifconfig-ipv6").Select(address => $"address {OpenVpnControl.Clean(address)} (IPv6)")], others, toServer, resolution, neighbours);
    }

    /// <param name="readDns">What the server wants of DNS, or null. Called once the routes are decided.</param>
    /// <param name="alsoLeftOut">What the caller has left out.</param>
    public static TunnelSetup Make(
        TunnelAddress tunnel, TunnelAdapter adapter, ReportedRoutes reported, Func<DnsSettings?> readDns, string[] alsoLeftOut,
        IReadOnlyCollection<Route> others, Route? toServer, NameResolution resolution, IReadOnlyCollection<Neighbour>? neighbours = null)
    {
        neighbours ??= [];
        var plan = RoutePolicy.Plan(tunnel, adapter.Luid, reported, others, toServer, neighbours);
        var leftOut = new List<string>([.. plan.LeftOut, .. alsoLeftOut]);
        var changes = new List<Change>(plan.Routes.Select(RouteChange.From));
        var summary = plan.IsFull ? "all IPv4 traffic" : $"{plan.Routes.Count(route => route.Adapter == adapter.Luid)} routes";

        string[] through = plan.IsFull ? ["0.0.0.0/0"]
            : [.. plan.Routes.Where(route => route.Adapter == adapter.Luid).Select(route => $"{route.Prefix}")];
        // Its own network comes first, if it has one.
        if (!plan.IsFull && (!tunnel.IsAlone || through.Length == 0)) through = [$"{tunnel.Network}", .. through];
        string[] excluded = reported.HasNoGateway ? [.. plan.Routes.Where(route => route.Adapter != adapter.Luid && !plan.Ways.Contains(route)).Select(route => $"{route.Prefix}")] : [];
        var info = new TunnelInfo($"{tunnel.Address}", through, [], [], excluded.Length == 0 ? null : excluded);

        var dns = readDns();
        string[] kept = [];
        // It would be asked outside the tunnel for names that only it knows. A full tunnel uses none of these, see below.
        if (!plan.IsFull && dns?.Servers.Select(server => (Server: server, Reason: RoutePolicy.WhyNotAsked(server, tunnel, adapter.Luid, plan, others, neighbours)))
            .Where(one => one.Reason != null).ToArray() is { Length: > 0 } lost)
        {
            leftOut.AddRange([.. dns.LeftOut, .. lost.Select(one => $"DNS server {one.Server} ({one.Reason})")]);
            IPAddress[] left = [.. dns.Servers.Except(lost.Select(one => one.Server))];
            dns = left.Length == 0 ? null : dns with { Servers = left };
        }
        if (!plan.IsFull && dns is { OnlyThroughTunnel: true })
        {
            var outside = dns.Servers.Where(server => !RoutePolicy.GoesThroughTunnel(server, tunnel, adapter.Luid, plan, others)).ToArray();
            leftOut.AddRange(outside.Select(server => $"DNS server {server} (not reached through the tunnel)"));
            if (outside.Length == dns.Servers.Length)
            {
                leftOut.AddRange(dns.LeftOut);
                dns = null;
            }
            else dns = dns with { Servers = [.. dns.Servers.Except(outside)] };
        }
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
            var isForAll = plan.IsFull || dns.IsForEveryName || dns.Domains.Length == 0;
            // With the dot a name stands for everything below it, without it for itself.
            static string[] Below(IEnumerable<string> domains) => [.. domains.Distinct().SelectMany(domain => new[] { domain, "." + domain })];
            // What it calls its own is the best guess at what only it knows. Beside "." it changes nothing for this connection, but a later one cannot have these names, nor all around them.
            var own = Below(dns.Domains.Concat(dns.Search).Where(domain => !IsTopLevel(domain)));
            string[] wanted = isForAll ? [".", .. own] : Below(dns.Domains);
            // Names that somebody else has a rule for stay with them. Group policy leaves none.
            var hasPolicy = resolution.HasPolicy;
            var taken = hasPolicy ? ["."] : resolution.NamesOfOthers();
            // Those of the user's other connections too, but not that one asks for all names that nobody else wants.
            string[] ofNeighbours = [.. neighbours.SelectMany(other => other.Names).Where(name => name != ".")];
            var isEveryNameTaken = neighbours.Any(other => other.Names.Contains("."));
            bool IsTaken(string name, string[] by) => by.Any(rule => NameResolution.IsCovered(name, rule));
            var reason = hasPolicy ? "group policy has rules for names" : "another program has a rule for it";
            if (plan.IsFull && IsTaken(".", taken)) throw new RefusedException("dns_conflict", hasPolicy ? reason : "another program has a rule for every name");
            const string ofNeighbour = "another VPN connection has a rule for it";
            if (isForAll && isEveryNameTaken && !IsTaken(".", taken))
            {
                leftOut.Add($"DNS for every name ({ofNeighbour})");
                wanted = own;
            }
            if (isEveryNameTaken)
            {
                foreach (var name in wanted.Where(name => !name.StartsWith('.') && IsTopLevel(name))) leftOut.Add($"DNS for {name} (more than one company's names, and another VPN connection has a rule for every name)");
                wanted = [.. wanted.Where(name => !IsTopLevel(name))];
            }
            // The other way round it is too late, but not a secret.
            else if (isForAll) leftOut.AddRange(ofNeighbours.Select(name => name.TrimStart('.')).Where(IsTopLevel).Distinct().Select(name => $"DNS for {name} ({ofNeighbour})"));
            string[] names = [.. wanted.Where(name => !IsTaken(name, taken) && !IsTaken(name, ofNeighbours))];
            // Of all names, those that another program has are not missed: it has always been so.
            var missed = wanted.Except(names).Where(name => name == "." || !wanted.Contains(".") || !IsTaken(name, taken));
            // With a full tunnel its adapter is asked for all that no rule has. So these are its own also when another connection has the rule now, and is over later.
            kept = plan.IsFull ? [".", .. own] : names;
            leftOut.AddRange(missed.Select(name => (Name: name.TrimStart('.'), Reason: IsTaken(name, taken) ? reason : ofNeighbour)).Distinct()
                .Select(left => $"DNS for {(left.Name == "" ? "every name" : left.Name)} ({left.Reason})"));
            // The filter keeps programs from the servers of the other adapters. So all names are asked at these as soon as the other connection is over.
            var isForAdapter = plan.IsFull || names.Contains(".");
            if (names.Length == 0 && !isForAdapter) summary += "; DNS as before";
            else
            {
                // The rule is first, and so goes last: names below a search domain are never asked for elsewhere because of it.
                if (names.Length > 0) changes.Add(NameResolution.NewRule(names, string.Join(';', servers.AsEnumerable())));
                if (isForAdapter) changes.Add(new AdapterDnsChange(adapter.Id, string.Join(',', servers.AsEnumerable()), string.Join(',', dns.Search)));
                // With split DNS the adapter gets nothing. Windows may ask its servers for any name, and would add its search domains to short
                // names that are not the VPN's, among them "wpad", by which it looks for a proxy.
                else leftOut.AddRange(dns.Search.Select(domain => $"search domain {domain} (only some names go to the VPN)"));
                info = info with
                {
                    DnsServers = [.. servers.Select(server => $"{server}")], DnsDomains = isForAdapter ? [] : [.. names.Select(name => name.TrimStart('.')).Distinct()]
                };
                summary += $"; DNS {string.Join(", ", info.DnsServers)} for {(isForAdapter ? "every name" : string.Join(", ", info.DnsDomains))}";
            }
        }

        // A server can send the same thing twice.
        leftOut = [.. leftOut.Distinct()];
        string[] log = [.. leftOut.Select(text => $"left out: {text}"), .. plan.NotNeeded.Distinct().Select(text => $"not needed: {text}")];
        if (log.Length > MaxLogged) log = [.. log.Take(MaxLogged), $"{log.Length - MaxLogged} more"];
        if (leftOut.Count > MaxLeftOut) leftOut = [.. leftOut.Take(MaxLeftOut), $"{leftOut.Count - MaxLeftOut} more"];
        return new TunnelSetup(
            [.. changes],
            plan.IsFull, plan.BlocksIpv6, summary, [.. leftOut], info, log, [.. plan.Ways.Select(RouteChange.From)], kept);
    }
}
