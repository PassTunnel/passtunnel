using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using static PassTunnel.Service.Tests.PolicyChecks;

namespace PassTunnel.Service.Tests;

/// The rules for routes, DNS, the filter and the journal. Nothing here changes a setting of the computer: the journal gets a network that only
/// remembers.
internal static class NetworkChecks
{
    private const ulong Tunnel = 77, Lan = 1, Other = 2;
    private static readonly TunnelAdapter Adapter = new(Tunnel, Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private static readonly TunnelAddress Address = new(IPAddress.Parse("10.77.0.2"), 24);
    private static readonly IPEndPoint Server = new(IPAddress.Parse("192.0.2.10"), 1194);
    private static readonly Route Default = Way(Lan, "0.0.0.0/0", "192.168.1.1");

    /// A computer at home, as Windows lists its routes.
    private static readonly Route[] Home =
    [
        Default, Way(Lan, "192.168.1.0/24"), Way(Lan, "192.168.1.5/32"), Way(Lan, "224.0.0.0/4"), Way(Lan, "255.255.255.255/32"),
        Way(9, "127.0.0.0/8"), Way(Other, "10.200.0.0/16", "10.200.0.1")
    ];

    public static void Run()
    {
        Routes();
        FullTunnel();
        WayToTheServer();
        Dns();
        Setup();
        Filters();
        NameRules();
        PushedLines();
        PullFilterRules();
        Environment();
        JournalFile();
        Check("native layouts for routes, DNS and filters",
            Marshal.OffsetOf<Native.ForwardRow>(nameof(Native.ForwardRow.NextHop)) == 44 && Marshal.OffsetOf<Native.ForwardRow>(nameof(Native.ForwardRow.Metric)) == 84
            && Marshal.SizeOf<Native.DnsInterfaceSettings>() == 64 && Marshal.OffsetOf<Native.DnsInterfaceSettings>(nameof(Native.DnsInterfaceSettings.SearchList)) == 32
            && Marshal.SizeOf<Native.FilterSession>() == 72 && Marshal.SizeOf<Native.FilterSublayer>() == 72 && Marshal.SizeOf<Native.FilterValue>() == 16
            && Marshal.SizeOf<Native.FilterCondition>() == 40 && Marshal.SizeOf<Native.Filter>() == 200);
    }

    internal static Route Way(ulong adapter, string prefix, string nextHop = "0.0.0.0") => new(adapter, IPNetwork.Parse(prefix), IPAddress.Parse(nextHop));

    private static ReportedRoutes Reported(params string[] routes) => new(
        Server, IPAddress.Parse("10.77.0.1"), IPAddress.Parse("192.168.1.1"), 0, false,
        [.. routes.Select(route => route.Split(' ')).Select(words => ((string?)words[0], (string?)words[1], (string?)(words.ElementAtOrDefault(2) ?? "10.77.0.1")))], []);

    private static RoutePlan Plan(ReportedRoutes reported, Route[]? others = null, Route? toServer = null) =>
        RoutePolicy.Plan(Address, Tunnel, reported, others ?? Home, toServer ?? Default);

    private static string Shown(RoutePlan plan) =>
        string.Join(", ", plan.Routes.Select(route => $"{(route.Adapter == Tunnel ? "" : $"[{route.Adapter}] ")}{route.Prefix}{(route.Adapter == Tunnel ? "" : $" {route.NextHop}")}"));

    private static void Routes()
    {
        var plan = Plan(Reported("10.99.0.0 255.255.0.0", "172.16.5.4 255.255.255.255"));
        Check("ordinary routes go into the tunnel", Shown(plan) == "10.99.0.0/16, 172.16.5.4/32" && plan.LeftOut.Length == 0 && !plan.IsFull && !plan.BlocksIpv6
            && plan.Routes.All(route => route.NextHop.ToString() == "10.77.0.1"));
        Check("bits behind the netmask are ignored", Shown(Plan(Reported("10.99.1.2 255.255.0.0"))) == "10.99.0.0/16");
        Check("a route twice counts once", Shown(Plan(Reported("10.99.0.0 255.255.0.0", "10.99.0.0 255.255.0.0"))) == "10.99.0.0/16");
        Check("the tunnel's own network needs no route", Plan(Reported("10.77.0.0 255.255.255.0")) is { Routes: [], LeftOut: [] });

        void LeftOut(string name, string route, string reason, Route[]? others = null)
        {
            var plan = Plan(Reported(route, "10.99.0.0 255.255.0.0"), others);
            Check($"{name}: {string.Join(", ", plan.LeftOut)}", Shown(plan) == "10.99.0.0/16" && plan.LeftOut is [var said] && said.Contains(reason));
        }
        LeftOut("this computer's network", "192.168.1.0 255.255.255.0", "192.168.1.0/24 (this computer is in that network)");
        LeftOut("a part of it", "192.168.1.128 255.255.255.128", "this computer is in that network");
        LeftOut("one address in it", "192.168.1.1 255.255.255.255", "this computer is in that network");
        LeftOut("the same route as another adapter's", "10.200.0.0 255.255.0.0", "another adapter has the route 10.200.0.0/16");
        LeftOut("a part of another VPN's network", "10.200.5.0 255.255.255.0", "another adapter has the route 10.200.0.0/16");
        LeftOut("the same past the VPN", "10.200.5.0 255.255.255.0 192.168.1.1", "another adapter has the route 10.200.0.0/16");
        LeftOut("another VPN's networks, which Windows lists without a next hop", "10.50.1.0 255.255.255.0", "this computer is in that network",
            [.. Home, Way(Other, "10.50.0.0/16")]);
        LeftOut("loopback", "127.0.0.0 255.0.0.0", "not allowed");
        LeftOut("a loopback address", "127.0.0.1 255.255.255.255", "not allowed");
        LeftOut("multicast", "239.0.0.0 255.0.0.0", "not allowed");
        LeftOut("link-local", "169.254.169.254 255.255.255.255", "not allowed");
        LeftOut("a netmask with holes", "10.98.0.0 255.0.255.0", "not a network");
        LeftOut("a name", "intranet 255.255.255.0", "not a network");
        LeftOut("a number that .NET takes for an address", "10 255.255.255.255", "not a network");
        LeftOut("control characters", "10.98.0.0\u001B[2J 255.255.255.0", "10.98.0.0?[2J");
        LeftOut("a gateway elsewhere", "10.98.0.0 255.255.0.0 192.168.1.77", "unknown gateway");
        LeftOut("everything past the VPN", "0.0.0.0 0.0.0.0 192.168.1.1", "not allowed");
        foreach (var gateway in new[] { "10.77.0.1", "192.168.1.1" })
            Check($"nobody misses the VPN server's own route to {gateway}", Plan(Reported($"192.0.2.10 255.255.255.255 {gateway}", "10.99.0.0 255.255.0.0")) is
                { LeftOut: [], NotNeeded: ["route 192.0.2.10/32 (the VPN server itself)"] } own && Shown(own) == "10.99.0.0/16");
        Check("two halves of another VPN's network do not get through either",
            Plan(Reported("172.16.0.0 255.248.0.0", "172.24.0.0 255.248.0.0"), [.. Home, Way(Other, "172.16.0.0/12", "10.200.0.1")]) is { Routes: [], LeftOut.Length: 2 });
        Check("a wider route is fine, the narrower one of the other adapter wins", Shown(Plan(Reported("192.168.0.0 255.255.0.0"))) == "192.168.0.0/16");
        Check("a route past the VPN", Shown(Plan(Reported("10.98.0.0 255.255.0.0 192.168.1.1"))) == "[1] 10.98.0.0/16 192.168.1.1");
        Check("a gateway outside the tunnel's network carries nothing",
            Plan(Reported("10.98.0.0 255.255.0.0 10.66.0.1") with { VpnGateway = IPAddress.Parse("10.66.0.1") }) is { Routes: [], LeftOut.Length: 1 });
        Check("nor does this end of the tunnel",
            Plan(Reported("10.98.0.0 255.255.0.0 10.77.0.2") with { VpnGateway = Address.Address }) is { Routes: [], LeftOut.Length: 1 });

        var many = Enumerable.Range(0, RoutePolicy.MaxRoutes + 1).Select(i => $"10.{i / 256}.{i % 256}.0 255.255.255.0").ToArray();
        Check("the most routes", Plan(Reported(many[1..])).Routes.Length == RoutePolicy.MaxRoutes);
        Check("one more", Code(() => Plan(Reported(many))) == "route_not_allowed");
    }

    private static void FullTunnel()
    {
        const string full = "[1] 192.0.2.10/32 192.168.1.1, 0.0.0.0/1, 128.0.0.0/1";
        var redirect = Reported() with { RedirectIpv4 = 1 };
        var plan = Plan(redirect);
        Check("redirect-gateway is two halves and the way to the server", Shown(plan) == full && plan is { IsFull: true, BlocksIpv6: true });
        Check("a default route is never added", Shown(Plan(Reported("0.0.0.0 0.0.0.0"))) == full && Plan(Reported("0.0.0.0 0.0.0.0")).IsFull);
        Check("two halves are a full tunnel, however they come",
            Plan(Reported("0.0.0.0 128.0.0.0", "128.0.0.0 128.0.0.0")) is { IsFull: true, BlocksIpv6: true, Routes.Length: 3 });
        Check("four quarters, too", Plan(Reported("0.0.0.0 192.0.0.0", "64.0.0.0 192.0.0.0", "128.0.0.0 192.0.0.0", "192.0.0.0 192.0.0.0")).IsFull);
        Check("all but multicast, too", Plan(Reported("0.0.0.0 128.0.0.0", "128.0.0.0 192.0.0.0", "192.0.0.0 224.0.0.0")).IsFull);
        Check("three are not", !Plan(Reported("0.0.0.0 192.0.0.0", "64.0.0.0 192.0.0.0", "128.0.0.0 192.0.0.0")).IsFull);
        Check("a half twice is added once", Shown(Plan(Reported("0.0.0.0 128.0.0.0") with { RedirectIpv4 = 1 })) == full);
        Check("block-local is refused", Code(() => Plan(Reported() with { RedirectIpv4 = 2 })) == "route_not_allowed");
        Check("another VPN has the halves", Code(() => Plan(redirect, [.. Home, Way(Other, "128.0.0.0/1", "10.200.0.1")])) == "route_conflict");
        Check("or a quarter", Code(() => Plan(redirect, [.. Home, Way(Other, "64.0.0.0/2", "10.200.0.1")])) == "route_conflict");
        Check("or everything in parts", Code(() => Plan(redirect, [.. Home, .. Enumerable.Range(1, 223).Select(i => Way(Other, $"{i}.0.0.0/8", "10.200.0.1"))])) == "route_conflict"
            && Plan(redirect, [.. Home, Way(Other, "10.0.0.0/8", "10.200.0.1")]).IsFull);
        Check("pushed halves and quarters do not become half a tunnel", new[] { "128.0.0.0/1", "192.0.0.0/2" }.All(prefix =>
            Code(() => Plan(Reported("0.0.0.0 128.0.0.0", "128.0.0.0 128.0.0.0"), [.. Home, Way(Other, prefix, "10.200.0.1")])) == "route_conflict"
            && Code(() => Plan(Reported("0.0.0.0 192.0.0.0", "64.0.0.0 192.0.0.0", "128.0.0.0 192.0.0.0", "192.0.0.0 192.0.0.0"), [.. Home, Way(Other, prefix, "10.200.0.1")])) == "route_conflict"));
        Check("a part that is left out does not make a split tunnel of it",
            Plan(Reported("0.0.0.0 128.0.0.0", "128.0.0.0 192.0.0.0", "192.0.0.0 255.0.0.0", "193.0.0.0 255.0.0.0", "194.0.0.0 254.0.0.0", "196.0.0.0 252.0.0.0", "200.0.0.0 248.0.0.0",
                "208.0.0.0 240.0.0.0"), [.. Home, Way(Other, "193.0.0.0/8", "10.200.0.1")]) is { IsFull: true, BlocksIpv6: true, LeftOut.Length: 1 });
        Check("half of it past the VPN is not", Plan(Reported("0.0.0.0 128.0.0.0 192.168.1.1") with { RedirectIpv4 = 1 }) is { LeftOut: ["route 0.0.0.0/1 (not allowed)"] } half
            && Shown(half) == full);
        Check("a full tunnel without a gateway", Code(() => Plan(redirect with { VpnGateway = null })) == "route_not_allowed");
        Check("a route past a full tunnel stays",
            Shown(Plan(Reported("10.98.0.0 255.255.0.0 192.168.1.1") with { RedirectIpv4 = 1 })).Contains("[1] 10.98.0.0/16 192.168.1.1"));
        Check("all IPv6 that cannot be carried is blocked", Plan(Reported() with { RedirectIpv6 = true }) is { IsFull: false, BlocksIpv6: true }
            && Plan(Reported() with { Ipv6Routes = ["2000::/3"] }).BlocksIpv6 && Plan(Reported() with { Ipv6Routes = ["::/0"] }).BlocksIpv6);
        Check("also in parts", Plan(Reported() with { Ipv6Routes = ["2000::/4", "3000::/4"] }).BlocksIpv6 && Plan(Reported() with { Ipv6Routes = ["2000::1/4", "3000::/5", "3800::/5"] }).BlocksIpv6
            && !Plan(Reported() with { Ipv6Routes = ["2000::/4", "fc00::/7"] }).BlocksIpv6 && !Plan(Reported() with { Ipv6Routes = ["x/3", "::/200", "10.0.0.0/3"] }).BlocksIpv6);
        Check("one IPv6 network is only left out", Plan(Reported() with { Ipv6Routes = ["2001:db8::/32"] }) is { BlocksIpv6: false, LeftOut: ["route 2001:db8::/32 (IPv6)"] });
    }

    private static void WayToTheServer()
    {
        var narrow = Reported("192.0.2.0 255.255.255.128");
        Check("a route around the server gets a way to it", Shown(Plan(narrow)) == "[1] 192.0.2.10/32 192.168.1.1, 192.0.2.0/25");
        Check("without a way there is no session", Code(() => RoutePolicy.Plan(Address, Tunnel, narrow, Home, null)) == "route_conflict");
        Check("nor when the way is the tunnel", Code(() => Plan(narrow, toServer: Way(Tunnel, "192.0.2.0/24", "10.77.0.1"))) == "route_conflict");
        Check("but other routes do not need one", RoutePolicy.Plan(Address, Tunnel, Reported("10.99.0.0 255.255.0.0"), Home, null).Routes.Length == 1);
        var near = Way(Lan, "192.0.2.0/24");
        Check("a server in this computer's network is reached anyway", Shown(Plan(Reported() with { RedirectIpv4 = 1 }, [.. Home, near], near)) == "0.0.0.0/1, 128.0.0.0/1");
        Check("a wider network does not protect it", Shown(Plan(narrow, [Default], near)) == "[1] 192.0.2.10/32 0.0.0.0, 192.0.2.0/25");
        var own = Way(Lan, "192.0.2.10/32", "192.168.1.1");
        Check("a way that is there already is not the service's", Shown(Plan(narrow, [.. Home, own], own)) == "192.0.2.0/25");
        Check("the server must not be in the tunnel's network",
            Code(() => AddressPolicy.Check(Address, [], IPAddress.Parse("10.77.0.9"))) == "route_conflict" && Code(() => AddressPolicy.Check(Address, [], Server.Address)) == "ok");
    }

    private static void Dns()
    {
        static string Read(string[] pushed, params string[] profile)
        {
            try
            {
                var dns = DnsPolicy.Read([.. profile.Select(option => option.Split(' '))], pushed);
                return dns == null ? "none" : $"{string.Join(",", dns.Servers.AsEnumerable())} search {string.Join(",", dns.Search)} for {string.Join(",", dns.Domains)} without {dns.LeftOut.Length}";
            }
            catch (RefusedException e) { return e.Reply.Code; }
        }

        Check("nobody names a server", Read([]) == "none" && Read(["dhcp-option DOMAIN corp.example"]) == "none" && Read(["dns search-domains corp.example"]) == "none");
        Check("dhcp-option", Read(["dhcp-option DNS 10.77.0.1", "dhcp-option DNS 10.77.0.3", "dhcp-option WINS 10.77.0.9"]) == "10.77.0.1,10.77.0.3 search  for  without 0");
        Check("its domains are searched and are not the only ones",
            Read(["dhcp-option DOMAIN-SEARCH b.example", "dhcp-option DNS 10.77.0.1", "dhcp-option DOMAIN Corp.Example."]) == "10.77.0.1 search corp.example,b.example for  without 0");
        Check("dns", Read(["dns server 0 address 10.77.0.1 10.77.0.3", "dns server 0 resolve-domains corp.example a.example", "dns search-domains corp.example"])
            == "10.77.0.1,10.77.0.3 search corp.example for corp.example,a.example without 0");
        Check("dns comes before dhcp-option", Read(["dhcp-option DNS 10.77.0.9", "dhcp-option DOMAIN x.example", "dns server 1 address 10.77.0.1"]) == "10.77.0.1 search  for  without 0");
        Check("the lowest number that plain DNS reaches",
            Read(["dns server 3 address 10.77.0.3", "dns server 1 address 10.77.0.1", "dns server 1 transport DoT", "dns server 2 address 10.77.0.2:5353"]).StartsWith("10.77.0.3 "));
        Check("none that plain DNS reaches", Read(["dns server 1 address 10.77.0.1", "dns server 1 transport DoH"]) == "dns_not_supported");
        Check("the server's setting replaces the profile's",
            Read(["dns server 1 address 10.77.0.1"], "dns server 1 address 10.77.0.9", "dns server 1 resolve-domains x.example", "dns server 2 address 10.77.0.8") == "10.77.0.1 search  for  without 0");
        Check("the profile alone", Read([], "dhcp-option DNS 10.77.0.9").StartsWith("10.77.0.9 ") && Read(["dns server 5 address 10.77.0.1"], "dns server -5 address 10.77.0.9").StartsWith("10.77.0.9 "));
        Check("IPv6 servers are left out", Read(["dhcp-option DNS 10.77.0.1", "dhcp-option DNS6 fd00::1"]) == "10.77.0.1 search  for  without 1"
            && Read(["dns server 1 address [fd00::1]:53 10.77.0.1"]) == "10.77.0.1 search  for  without 1");
        Check("only IPv6 servers", Read(["dhcp-option DNS6 fd00::1"]) == "dns_not_supported");

        foreach (var bad in new[]
        {
            "0.0.0.0", "127.0.0.1", "224.0.0.251", "255.255.255.255", "169.254.1.1", "10", "0x0a4d0001", "10.77.0.1;8.8.8.8", "10.77.0.1,8.8.8.8", "intranet",
            "10.77.0.1 extra", "\"10.77.0.1\"", "10.77.0.1\\", "10.77.0.1\u0000", "10.77.0.1\t"
        })
            Check($"DNS server {OpenVpnControl.Clean(bad)}", Read([$"dhcp-option DNS {bad}"]) == "dns_not_allowed");
        foreach (var bad in new[] { ".", "..", "a..b", "-a.example", "a-.example", "a;b", "*.example", "ex\u00E4mple", new string('a', 64), string.Join('.', Enumerable.Repeat("abcdefg", 32)) })
            Check($"domain {bad}", Read([$"dns server 1 address 10.77.0.1", $"dns server 1 resolve-domains {bad}"]) == "dns_not_allowed");
        // Read as plain words, this would be an option that is not DNS, and the server would be missing without a word.
        Check("quotes and tabs in the wrong place", Read(["dhcp-option \"DNS\" 10.77.0.1"]) == "dns_not_allowed" && Read(["dhcp-option DNS\t 10.77.0.1"]) == "dns_not_allowed");
        Check("two domains in one option", Read(["dns server 1 address 10.77.0.1", "dns server 1 resolve-domains a b"]) == "10.77.0.1 search  for a,b without 0");
        foreach (var bad in new[]
        {
            "dns server 1 resolve-domains ", "dns server -1 address 10.77.0.1", "dns server 128 address 10.77.0.1", "dns server x address 10.77.0.1",
            "dns server 1 resolve-domains a.example", "dns something else", "dhcp-option DNS"
        })
            Check(bad, Read([bad]) == "dns_not_allowed");
        static string[] Many(int count, Func<int, string> option) => [.. Enumerable.Range(1, count).Select(option)];
        Check("the most servers", Read(Many(8, i => $"dhcp-option DNS 10.77.0.{i}")).StartsWith("10.77.0.1,"));
        Check("one more", Read(Many(9, i => $"dhcp-option DNS 10.77.0.{i}")) == "dns_not_allowed");
        Check("the most domains", Read([.. Many(16, i => $"dns server 1 resolve-domains d{i}"), "dns server 1 address 10.77.0.1"]).Contains("d16"));
        Check("one domain more", Read([.. Many(17, i => $"dns server 1 resolve-domains d{i}"), "dns server 1 address 10.77.0.1"]) == "dns_not_allowed");
        Check("one search domain more", Read([.. Many(17, i => $"dns search-domains d{i}"), "dns server 1 address 10.77.0.1"]) == "dns_not_allowed");
    }

    private static TunnelSetup SetUp(ReportedRoutes reported, string[] pushed, CheckedConfig? config = null, Route[]? others = null, FakeRules? rules = null) => TunnelSetup.Make(
        Address, Adapter, config ?? new CheckedConfig([], ["1.2"]), reported, pushed, others ?? Home, Default, new NameResolution(rules ?? new FakeRules()));

    private static FilterRule[] Filter(TunnelSetup setup) => TunnelFilter.Rules(new FilterShare(Tunnel, Server, setup.IsFull, setup.BlocksIpv6, OpenVpnArguments.Program));

    private static void Setup()
    {
        static string Names(TunnelSetup setup) => setup.Changes.OfType<NameRuleChange>().SingleOrDefault() is { } rule ? $"{string.Join(" ", rule.Names)} at {rule.Servers}" : "none";
        static string OnAdapter(TunnelSetup setup) => setup.Changes.OfType<AdapterDnsChange>().SingleOrDefault() is { } dns ? $"{dns.Servers} {dns.Search}" : "none";

        const string server = "dhcp-option DNS 10.77.0.1";
        var full = Reported() with { RedirectIpv4 = 1 };
        var split = SetUp(Reported("10.99.0.0 255.255.0.0"), [server]);
        Check("a server without domains gets every name, also in a split tunnel", Names(split) == ". at 10.77.0.1" && OnAdapter(split) == "10.77.0.1 ");
        Check("a split tunnel has no filter", Filter(split).Length == 0);
        static string Told(TunnelSetup setup) => $"{setup.Tunnel.Address}; {string.Join(" ", setup.Tunnel.Routes)}; {string.Join(" ", setup.Tunnel.DnsServers)}; {string.Join(" ", setup.Tunnel.DnsDomains)}";
        Check($"the reply has the address, the routes and the servers: {Told(split)}", Told(split) == "10.77.0.2; 10.77.0.0/24 10.99.0.0/16; 10.77.0.1; ");
        Check($"a full tunnel is one route, not its two halves: {Told(SetUp(full, [server]))}", Told(SetUp(full, [server])) == "10.77.0.2; 0.0.0.0/0; 10.77.0.1; ");
        Check("DNS comes after the routes, and the rule for names is there as long as the adapter's settings", split.Changes is [RouteChange, NameRuleChange, AdapterDnsChange]);
        string[] domains = ["dns server 1 address 10.77.0.1", "dns server 1 resolve-domains corp.example"];
        var some = SetUp(Reported(), domains);
        Check("split DNS sends only its domains, and the adapter's servers get no others", Names(some) == "corp.example .corp.example at 10.77.0.1" && OnAdapter(some) == "none");
        var search = SetUp(Reported(), [.. domains, "dns search-domains corp.example b.example"]);
        Check($"nor do short names go there, and the reply says so: {string.Join(" | ", search.LeftOut)}", OnAdapter(search) == "none" && Names(search) == Names(some)
            && search.LeftOut is ["search domain corp.example (only some names go to the VPN)", "search domain b.example (only some names go to the VPN)"]);
        Check("without split DNS it gets both", OnAdapter(SetUp(Reported(), [server, "dhcp-option DOMAIN corp.example"])) == "10.77.0.1 corp.example");
        Check("in a full tunnel every name goes to it", Names(SetUp(full, domains)) == ". corp.example .corp.example at 10.77.0.1");
        Check("with its search domains", SetUp(full, [.. domains, "dns search-domains corp.example"]) is { LeftOut: [] } every && OnAdapter(every) == "10.77.0.1 corp.example");
        Check("no server, no change", SetUp(Reported("10.99.0.0 255.255.0.0"), []).Changes is [RouteChange]);
        Check("a full tunnel without a server is filtered all the same", SetUp(full, []) is { IsFull: true, BlocksIpv6: true } alone && alone.Summary.Contains("no DNS server"));
        Check("a server in the own network is not reached through a full tunnel", Code(() => SetUp(full, ["dhcp-option DNS 192.168.1.1"])) == "dns_not_reachable");
        var two = SetUp(full, ["dhcp-option DNS 192.168.1.1", server]);
        Check("another one is used", Names(two) == ". at 10.77.0.1" && two.LeftOut.Any(text => text.Contains("192.168.1.1")));
        Check("a public one is reached through the tunnel", Names(SetUp(full, ["dhcp-option DNS 198.51.100.7"])) == ". at 198.51.100.7");
        Check("in a split tunnel it is not, and the reply says so", SetUp(Reported(), ["dhcp-option DNS 198.51.100.7"]).Summary.Contains("outside the tunnel: 198.51.100.7"));
        Check("a server behind a pushed route is", !SetUp(Reported("10.99.0.0 255.255.0.0"), ["dhcp-option DNS 10.99.0.53"]).Summary.Contains("outside"));
        Check("the VPN server's own address is not reached through the tunnel", Code(() => SetUp(full, ["dhcp-option DNS 192.0.2.10"])) == "dns_not_reachable");

        static FakeRules Other(params string[] names) => new() { Rules = { ["{0d0f2c5e}"] = names } };
        static string Said(TunnelSetup setup) => string.Join(" | ", setup.LeftOut);
        var shared = SetUp(Reported(), [.. domains, "dns server 1 resolve-domains b.example"], rules: Other(".Corp.example"));
        Check($"a name with somebody else's rule stays there: {Said(shared)}", Names(shared) == "b.example .b.example at 10.77.0.1" && shared.Summary.Contains("for b.example")
            && Said(shared) == "DNS for corp.example (another program has a rule for it)");
        Check($"the reply has only names that go to the VPN, each once: {Told(shared)}", Told(shared) == "10.77.0.2; 10.77.0.0/24; 10.77.0.1; b.example");
        Check("and no server if none was set", Told(SetUp(Reported(), domains, rules: Other(".example"))) == "10.77.0.2; 10.77.0.0/24; ; ");
        Check("a rule above it counts, too", SetUp(Reported(), domains, rules: Other(".example")) is { Changes: [], LeftOut.Length: 1 } above && above.Summary.EndsWith("DNS as before"));
        Check("a rule below it does not", Names(SetUp(Reported(), domains, rules: Other(".a.corp.example"))) == "corp.example .corp.example at 10.77.0.1");
        Check("one for the name alone leaves what is below", Names(SetUp(Reported(), domains, rules: Other("corp.example"))) == ".corp.example at 10.77.0.1");
        Check("a rule for every name leaves none", SetUp(Reported(), [server, "dhcp-option DOMAIN corp.example"], rules: Other(".")) is { Changes: [], LeftOut: ["DNS for every name (another program has a rule for it)"] });
        Check("and a full tunnel is not possible", Code(() => SetUp(full, [server], rules: Other("."))) == "dns_conflict" && Names(SetUp(full, [server], rules: Other(".b.example"))) == ". at 10.77.0.1");
        var policy = new FakeRules { HasPolicy = true };
        Check("beside group policy no names go to the VPN, and the reply says so",
            SetUp(Reported("10.99.0.0 255.255.0.0"), domains, rules: policy) is { Changes: [RouteChange], LeftOut: ["DNS for corp.example (group policy has rules for names)"] });
        Check("nor is there a full tunnel", Code(() => SetUp(full, [server], rules: policy)) == "dns_conflict");
        Check("without a server group policy does not matter", SetUp(full, [], rules: policy).Changes.Length == 3);

        var nothing = new CheckedConfig([], ["1.2"]) { IgnoresPushedRoutes = true, DnsOptions = [["dhcp-option", "DNS", "10.77.0.9"]] };
        Check("route-nopull drops the server's DNS and keeps the profile's", Names(SetUp(Reported(), [server], nothing)) == ". at 10.77.0.9");
        var filtered = new CheckedConfig([], ["1.2"]) { PullFilters = [new("ignore", "dhcp-option DNS 10.77.0.1"), new("ignore", "route-ipv6")] };
        var rest = SetUp(Reported(), [server, "dhcp-option DNS 10.77.0.3", "route-ipv6 ::/0"], filtered);
        Check("the profile's pull filters count for DNS and IPv6", Names(rest) == ". at 10.77.0.3" && rest is { IsFull: false, BlocksIpv6: false, LeftOut: [] });
        var ipv6 = SetUp(Reported(), ["route-ipv6 2000::/3 fd00::1", "ifconfig-ipv6 fd00::2/64 fd00::1"]);
        Check("pushed IPv6 is left out, said and blocked", ipv6.LeftOut.Length == 2 && Filter(ipv6).Any(rule => rule.IsIpv6 && !rule.IsPermit) && Filter(ipv6).All(rule => rule.IsPermit || rule.IsIpv6));
        var much = SetUp(Reported([.. Enumerable.Range(0, 200).Select(i => $"192.168.1.{i} 255.255.255.255")]), []);
        var twice = SetUp(Reported("192.0.2.10 255.255.255.255", "192.168.1.0 255.255.255.0", "192.0.2.10 255.255.255.255", "192.168.1.0 255.255.255.0"), []);
        Check("the same is said once, and what nobody misses only in the log", twice.LeftOut is ["route 192.168.1.0/24 (this computer is in that network)"]
            && twice.Log is ["left out: route 192.168.1.0/24 (this computer is in that network)", "not needed: route 192.0.2.10/32 (the VPN server itself)"]);
        Check("the list of what was left out is short", much.LeftOut.Length == 21 && much.LeftOut[^1] == "180 more");
    }

    /// What Windows does with the rules: of those that match, the highest weight decides, and without one the connection is allowed.
    internal static bool Passes(FilterRule[] rules, string address, int port, ulong adapter, bool isOpenVpn = false, string? program = null, bool isUdp = false)
    {
        var remote = IPAddress.Parse(address);
        bool Matches(Condition condition) => condition.Field switch
        {
            Field.Program => condition.Program == (isOpenVpn ? OpenVpnArguments.Program : program),
            Field.Protocol => condition.Number == (isUdp ? 17ul : 6),
            Field.IsLoopback => IPAddress.IsLoopback(remote),
            Field.Adapter => condition.Number == adapter,
            Field.RemotePort => condition.Number == (ulong)port,
            _ => condition.Address!.AddressFamily == remote.AddressFamily
                && (remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? remote.Equals(condition.Address) : StartsAlike(remote, condition.Address, condition.Prefix))
        };
        // `IPNetwork` takes ::ffff:a.b.c.d for an IPv4 address.
        static bool StartsAlike(IPAddress one, IPAddress other, int bits)
        {
            var (a, b) = (one.GetAddressBytes(), other.GetAddressBytes());
            return Enumerable.Range(0, bits).All(bit => ((a[bit / 8] ^ b[bit / 8]) & 0x80 >> bit % 8) == 0);
        }
        return rules.Where(rule => rule.IsIpv6 == (remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) && rule.Conditions.All(Matches))
            .MaxBy(rule => rule.Weight)?.IsPermit ?? true;
    }

    private static void Filters()
    {
        var full = TunnelFilter.Rules(new FilterShare(Tunnel, Server, BlocksDns: true, BlocksIpv6: true, OpenVpnArguments.Program));
        Check("DNS goes through the tunnel", Passes(full, "10.77.0.1", 53, Tunnel) && Passes(full, "198.51.100.7", 53, Tunnel));
        Check("and nowhere else", !Passes(full, "192.168.1.1", 53, Lan) && !Passes(full, "198.51.100.7", 53, Lan) && !Passes(full, "fe80::1", 53, Lan) && !Passes(full, "2001:db8::1", 53, Lan));
        Check("a resolver on this computer can be asked", Passes(full, "127.0.0.1", 53, 9) && Passes(full, "::1", 53, 9));
        Check("IPv6 does not go around the tunnel", !Passes(full, "2001:db8::1", 443, Lan) && !Passes(full, "fd00::1", 443, Lan));
        Check("except to find neighbours", Passes(full, "fe80::1", 0, Lan) && Passes(full, "ff02::1", 0, Lan) && Passes(full, "::1", 443, 9));
        Check("other IPv4 is left to the routes", Passes(full, "192.168.1.20", 445, Lan) && Passes(full, "198.51.100.7", 443, Tunnel));
        Check("a VPN server on port 53 stays reachable, and only there",
            Passes(TunnelFilter.Rules(new FilterShare(Tunnel, new(Server.Address, 53), true, true, OpenVpnArguments.Program)), "192.0.2.10", 53, Lan, isOpenVpn: true)
            && !Passes(TunnelFilter.Rules(new FilterShare(Tunnel, new(Server.Address, 53), true, true, OpenVpnArguments.Program)), "192.0.2.11", 53, Lan, isOpenVpn: true) && !Passes(full, "192.0.2.10", 53, Lan, isOpenVpn: true));
        Check("for openvpn.exe alone", !Passes(TunnelFilter.Rules(new FilterShare(Tunnel, new(Server.Address, 53), true, true, OpenVpnArguments.Program)), "192.0.2.10", 53, Lan));
        var ipv6Server = TunnelFilter.Rules(new FilterShare(Tunnel, new(IPAddress.Parse("2001:db8::9"), 1194), true, true, OpenVpnArguments.Program));
        Check("a VPN server with an IPv6 address, too", Passes(ipv6Server, "2001:db8::9", 1194, Lan, true) && !Passes(ipv6Server, "2001:db8::9", 1194, Lan) && !Passes(ipv6Server, "2001:db8::9", 443, Lan, true)
            && !Passes(ipv6Server, "2001:db8::a", 1194, Lan, true));
        Check("IPv4 from a socket for both kinds passes as other IPv4 does", Passes(full, "::ffff:198.51.100.7", 443, Tunnel) && Passes(full, "::ffff:192.168.1.20", 445, Lan)
            && Passes(TunnelFilter.Rules(new FilterShare(Tunnel, Server, false, true, OpenVpnArguments.Program)), "::ffff:198.51.100.7", 443, Lan));
        Check("and so does its DNS", !Passes(full, "::ffff:192.168.1.1", 53, Lan) && Passes(full, "::ffff:10.77.0.1", 53, Tunnel));
        Check("also to a VPN server on port 53", Passes(TunnelFilter.Rules(new FilterShare(Tunnel, new(Server.Address, 53), true, true, OpenVpnArguments.Program)), "::ffff:192.0.2.10", 53, Lan, isOpenVpn: true));
        Check("IPv6 alone leaves DNS as it is", Passes(TunnelFilter.Rules(new FilterShare(Tunnel, Server, false, true, OpenVpnArguments.Program)), "192.168.1.1", 53, Lan) && !Passes(TunnelFilter.Rules(new FilterShare(Tunnel, Server, false, true, OpenVpnArguments.Program)), "2001:db8::1", 443, Lan));
    }

    /// The rules in memory. What was done is in `Done`, in order.
    internal sealed class FakeRules : INameRules
    {
        public Dictionary<string, string[]> Rules { get; } = [];
        public List<string> Done { get; } = [];
        public bool HasPolicy { get; init; }
        public string? Fails { get; set; }

        public Dictionary<string, string[]> Read() => new(Rules);
        public string? ServersOf(string key) => Rules.ContainsKey(key) ? "10.77.0.1" : null;
        public void Write(NameRuleChange rule) => Do("write", () => Rules[rule.Key] = rule.Names);
        public void Delete(string key) => Do("delete", () => Rules.Remove(key));
        public void Flush() => Do("flush", () => { });
        public void Announce() => Do("announce", () => { });

        private void Do(string what, Action action)
        {
            Done.Add(what);
            if (Fails == what) throw new System.ComponentModel.Win32Exception(1062);
            action();
        }
    }

    private static void NameRules()
    {
        var rule = NameResolution.NewRule([".corp.example"], "10.77.0.1");
        var rules = new FakeRules();
        var names = new NameResolution(rules);
        names.AddRule(rule);
        Check("a rule is written and announced", rules.Done.SequenceEqual(["write", "announce"]) && names.HasRule(rule));
        Check("it is not somebody else's", names.NamesOfOthers().Length == 0);
        Check("group policy that comes later puts it out of use", !new NameResolution(new FakeRules { HasPolicy = true, Rules = { [rule.Key] = rule.Names } }).HasRule(rule));
        rules.Done.Clear();
        names.RemoveRule(rule.Key);
        Check("removed, it is on disk before the DNS client hears of it", rules.Done.SequenceEqual(["delete", "flush", "announce"]) && !names.HasRule(rule));

        rules = new FakeRules { Fails = "announce" };
        names = new NameResolution(rules);
        Check("a DNS client that does not listen ends a connect", Throws<System.ComponentModel.Win32Exception>(() => names.AddRule(rule)));
        Check("but not the cleanup", Code(() => names.RemoveRule(rule.Key)) == "ok" && rules.Rules.Count == 0);
        rules.Fails = "delete";
        Check("a rule that stays does", Throws<System.ComponentModel.Win32Exception>(() => names.RemoveRule(rule.Key)));

        rules = new FakeRules { Rules = { ["PassTunnel-1"] = ["."], ["passtunnel-2"] = ["."], ["{0d0f2c5e}"] = ["."] } };
        new NameResolution(rules).RemoveStrays(["PassTunnel-1"]);
        Check("at the start, own rules that the journal does not know go, and no others", rules.Rules.Keys.Order(StringComparer.Ordinal).SequenceEqual(["PassTunnel-1", "{0d0f2c5e}"]));

        var asked = 0;
        bool Gone() { asked++; return false; }
        Check("with the adapter its settings are gone, whatever the error", Code(() => IpHelper.CheckUndone(87, Gone)) == "ok" && asked == 1
            && Throws<System.ComponentModel.Win32Exception>(() => IpHelper.CheckUndone(87, () => true)) && Code(() => IpHelper.CheckUndone(1168, () => true)) == "ok");
    }

    private static void PushedLines()
    {
        const string time = "2026-01-01 10:00:00 ", removed = "Pushed option removed by filter: ";
        static PushedOptions After(params string[] lines)
        {
            var options = new PushedOptions();
            foreach (var line in lines) options.Observe(line);
            return options;
        }
        Check("DNS is read from the log", After(time + removed + "'dhcp-option DNS 10.77.0.1'", time + removed + "'dns server 1 address 10.77.0.1'", time + removed + "'echo x'")
            .Take(false).SequenceEqual(["dhcp-option DNS 10.77.0.1", "dns server 1 address 10.77.0.1"]));
        Check("a server cannot fake a line", After(
            $"{time}AUTH: Received control message: x {time}{removed}'dhcp-option DNS 10.77.0.1'", $"{removed}'dhcp-option DNS 10.77.0.1'",
            $"{time}PUSH: Received control message: '{time}Initialization Sequence Completed").Take(false).Length == 0
            && !After($"{time}PUSH: x {time}Initialization Sequence Completed", $"{time}Initialization Sequence Completed With Errors").IsCompleted);
        Check("an apostrophe does not end an option early", After(time + removed + "'dhcp-option DNS 10.77.0.1' x'").Take(false) is ["dhcp-option DNS 10.77.0.1' x"]);
        var completed = After(time + "Initialization Sequence Completed", time + removed + "'dhcp-option DNS 10.77.0.1'");
        Check("the end is seen, and nothing counts after it", completed.IsCompleted && completed.Take(false).Length == 0);
        Check("routes OpenVPN cannot read", After(time + "OpenVPN ROUTE: failed to parse/resolve route for host/network: x").HaveRoutesFailed && !After(time + "x").HaveRoutesFailed);
        var next = After(time + removed + "'dhcp-option DNS 10.77.0.1'", time + "OpenVPN ROUTE: failed to parse/resolve route for host/network: x",
            time + "[vpn.example.com] Peer Connection Initiated with [AF_INET]192.0.2.10:1194");
        Check("the next server starts anew", next.Take(false).Length == 0 && !next.HaveRoutesFailed);
        static string From(bool doesPull, params string[] lines) => Code(() => After(lines).Take(doesPull));
        var reply = $"{time}PUSH: Received control message: 'PUSH_REPLY,route-gateway 10.77.0.1, dhcp-option DNS 10.77.0.1,ping 5'";
        Check("what the server sent has to be in the lines that are read", From(true, reply, time + removed + "'dhcp-option DNS 10.77.0.1'") == "ok"
            && From(true, reply) == "openvpn_not_supported" && From(true, reply, time + "Option dropped: 'dhcp-option DNS 10.77.0.1'") == "openvpn_not_supported");
        Check("so has the server's message, if there must be one", From(true, time + "Got PUSH_REPLY") == "openvpn_not_supported" && From(false) == "ok");
        Check("a server without DNS has none", From(true, $"{time}PUSH: Received control message: 'PUSH_REPLY,ping 5'") == "ok");
        Check("only the last server's message counts", From(true, reply, time + "[b] Peer Connection Initiated with x") == "openvpn_not_supported"
            && From(true, reply, time + "[b] Peer Connection Initiated with x", $"{time}PUSH: Received control message: 'PUSH_REPLY,ping 5'") == "ok");
        var flood = Enumerable.Range(0, PushedOptions.MaxOptions + 1).Select(i => $"{time}{removed}'dhcp-option DNS 10.77.0.{i}'").ToArray();
        Check("a flood of options", After(flood[1..]).Take(false).Length == PushedOptions.MaxOptions && Code(() => After(flood).Take(false)) == "dns_not_allowed");
    }

    private static void PullFilterRules()
    {
        static string Merged(params string[] profile) => string.Join("|", PullFilters.Merge(Read(profile), ["route ", "route-gateway ", "ping "]).Select(filter => $"{filter.Action} {filter.Text}"));
        static PullFilter[] Read(string[] filters) => [.. filters.Select(filter => new PullFilter(filter.Split(' ', 2)[0], filter.Split(' ', 2)[1]))];
        const string own = "accept route |accept route-gateway |accept ping |ignore ";
        Check("the service's filters", Merged() == own);
        Check("the profile's come first", Merged("ignore route ", "reject ping 9") == $"ignore route |reject ping 9|{own}");
        Check("the profile cannot accept more than the service", Merged("accept setenv ") == $"ignore setenv |{own}");
        Check("a narrower accept stays", Merged("accept route 10.") == $"accept route 10.|ignore route 10.|{own}");
        Check("a wider one becomes the service's", Merged("accept route", "ignore ping") == $"accept route |accept route-gateway |ignore route|ignore ping|{own}");
        Check("nothing comes after a filter for everything", Merged("accept ", "reject x") == own && Merged("ignore ") == "ignore " && Merged("accept ping ", "reject ") == "accept ping |ignore ping |reject ");
        var profile = Read(["accept dhcp-option DNS 10.", "ignore dhcp-option", "reject dns "]);
        Check("the first filter decides", PullFilters.LetThrough(profile, "dhcp-option DNS 10.0.0.1") && !PullFilters.LetThrough(profile, "dhcp-option DNS 192.0.2.1")
            && !PullFilters.LetThrough(profile, "dns server") && PullFilters.LetThrough(profile, "route x"));
    }

    private static void Environment()
    {
        static ReportedRoutes? Routes(params string[] variables)
        {
            var control = new OpenVpnControl(new MemoryStream(), null);
            control.Handle(">INFO:OpenVPN Management Interface Version 6 -- type 'help' for more info");
            control.Handle(">UPDOWN:UP");
            foreach (var variable in variables.Concat(["ifconfig_local=10.77.0.2", "ifconfig_netmask=255.255.255.0", "tun_mtu=1500"])) control.Handle($">UPDOWN:ENV,{variable}");
            control.Handle(">UPDOWN:ENV,END");
            return control.Routes;
        }
        var routes = Routes("trusted_ip=192.0.2.10", "trusted_port=1194", "route_net_gateway=192.168.1.1", "route_vpn_gateway=10.77.0.1", "route_redirect_gateway_ipv4=1",
            "route_network_1=10.99.0.0", "route_netmask_1=255.255.0.0", "route_gateway_1=10.77.0.1", "route_network_3=10.98.0.0", "route_metric_1=5",
            "route_ipv6_network_1=2001:db8::/32")!;
        Check("what OpenVPN reports about routes", routes.Server!.Equals(Server) && routes.VpnGateway!.ToString() == "10.77.0.1" && routes.NetGateway!.ToString() == "192.168.1.1"
            && routes is { RedirectIpv4: 1, RedirectIpv6: false } && routes.Routes.SequenceEqual([("10.99.0.0", "255.255.0.0", "10.77.0.1"), ("10.98.0.0", null, null)])
            && routes.Ipv6Routes is ["2001:db8::/32"]);
        Check("a server with an IPv6 address", Routes("trusted_ip6=2001:db8::9", "trusted_port=1194")!.Server!.ToString() == "[2001:db8::9]:1194");
        Check("nothing reported", Routes() is { Server: null, VpnGateway: null, Routes: [], RedirectIpv4: 0 });
        Check("too many routes", Code(() => Routes($"route_network_{RoutePolicy.MaxRoutes + 1}=10.0.0.0")) == "route_not_allowed" && Code(() => Routes("route_network_9999999=10.0.0.0")) == "route_not_allowed");
        Check("a long value is not kept", Routes($"route_network_1={new string('1', 65)}")!.Routes.Length == 0);
    }

    /// Remembers the changes, and what the journal had on disk at that moment.
    private sealed class FakeNetwork(string journal) : INetwork
    {
        public List<string> Done { get; } = [];
        public List<string> OnDisk { get; } = [];
        public HashSet<string> There { get; } = [];
        public HashSet<string> Foreign { get; } = [];
        public string? Fails { get; set; }

        /// Whether the journal cannot be written from the first conflict on, as on a full disk: `Lock` holds it open.
        public bool IsDiskFull { get; init; }
        public FileStream? Lock { get; private set; }

        public static string Name(Change change) => change switch
        {
            RouteChange route => route.Prefix, AddressChange address => address.Address, NameRuleChange rule => rule.Key, _ => "dns"
        };

        public bool Apply(Change change)
        {
            OnDisk.Add(File.ReadAllText(journal));
            var name = Name(change);
            if (Fails == name) throw new System.ComponentModel.Win32Exception(5);
            if (Foreign.Contains(name))
            {
                if (IsDiskFull) Lock = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            Done.Add($"+{name}");
            There.Add(name);
            return true;
        }

        public void Undo(Change change)
        {
            var name = Name(change);
            if (Fails == name) throw new System.ComponentModel.Win32Exception(5);
            Done.Add($"-{name}");
            There.Remove(name);
            Foreign.Remove(name);
        }
    }

    private static void JournalFile()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-journal").FullName;
        var path = Path.Combine(folder, "journal.json");
        Change address = new AddressChange(Tunnel, "10.77.0.2", 24), dns = new AdapterDnsChange(Adapter.Id, "10.77.0.1", "corp.example"),
            rule = new NameRuleChange("rule", ["corp.example", ".corp.example"], "10.77.0.1");
        static Change To(string prefix) => RouteChange.From(Way(Tunnel, prefix, "10.77.0.1"));
        try
        {
            var network = new FakeNetwork(path);
            var journal = new Journal(path, network);
            journal.Make(address);
            journal.Make(To("10.1.0.0/16"), To("10.2.0.0/16"), dns, rule);
            Check("everything is on disk before it is done", network.OnDisk[0].Contains("10.77.0.2") && network.OnDisk[1].Contains("10.1.0.0/16") && network.OnDisk[4].Contains("rule"));
            Check("the rules it has", journal.NameRules() is ["rule"] && new Journal(path, network).NameRules() is ["rule"]);
            // As after a crash or a restart: another object, and only the file.
            var after = new FakeNetwork(path);
            var read = new List<Change>();
            new Journal(path, new Recorder(read)).Undo();
            Check("the journal gives back what was written, the last first", read.Count == 5 && read[0] is NameRuleChange { Names: ["corp.example", ".corp.example"], Servers: "10.77.0.1" }
                && read[1] == dns && read[2] == To("10.2.0.0/16") && read[4] == address);
            Check("then it is gone", !File.Exists(path) && new Journal(path, network).NameRules().Length == 0);
            new Journal(path, after).Undo();
            Check("without one there is nothing to undo", after.Done.Count == 0);

            network = new FakeNetwork(path) { Fails = "10.2.0.0/16" };
            journal = new Journal(path, network);
            Check("a change that fails ends the session", Throws<System.ComponentModel.Win32Exception>(() => journal.Make(To("10.1.0.0/16"), To("10.2.0.0/16"), To("10.3.0.0/16"))));
            Check("what cannot be undone keeps the journal, and the rest is undone", Code(journal.Undo) == "cleanup_failed" && File.Exists(path) && network.There.Count == 0);
            network.Fails = null;
            var before = network.Done.Count;
            Check("the next try finishes it, and undoes nothing a second time", Code(new Journal(path, network).Undo) == "ok" && !File.Exists(path) && !network.Done.Skip(before).Contains("-10.1.0.0/16"));

            network = new FakeNetwork(path);
            journal = new Journal(path, network);
            journal.Make(address, To("10.1.0.0/16"), To("10.2.0.0/16"));
            journal.Undo(To("10.1.0.0/16"));
            journal.Make(To("10.3.0.0/16"));
            Check("one alone can be undone, and is not undone again", network.There.Count == 3 && network.Done.Count(done => done == "-10.1.0.0/16") == 1);
            new Journal(path, network).Undo();
            Check("nor after a crash", network.There.Count == 0 && network.Done.Count(done => done == "-10.1.0.0/16") == 1);

            network = new FakeNetwork(path) { Foreign = { "10.2.0.0/16" } };
            journal = new Journal(path, network);
            Check("somebody else's setting is a conflict", Code(() => journal.Make(To("10.1.0.0/16"), To("10.2.0.0/16"), To("10.3.0.0/16"))) == "route_conflict");
            journal.Undo();
            Check("and is not undone", network.Foreign.Count == 1 && network.Done.SequenceEqual(["+10.1.0.0/16", "-10.1.0.0/16"]));

            network = new FakeNetwork(path) { Foreign = { "10.2.0.0/16" }, IsDiskFull = true };
            journal = new Journal(path, network);
            var conflict = Code(() => journal.Make(To("10.1.0.0/16"), To("10.2.0.0/16"), To("10.3.0.0/16")));
            network.Lock!.Dispose();
            Check("also when the journal cannot be written any more", conflict == "route_conflict" && File.ReadAllText(path).Contains("10.3.0.0/16"));
            journal.Undo();
            Check("it is not undone then either", network.Foreign.Count == 1 && network.Done.SequenceEqual(["+10.1.0.0/16", "-10.1.0.0/16"]));

            // Cut off at every byte, as when the power fails during the second write.
            network = new FakeNetwork(path);
            journal = new Journal(path, network);
            journal.Make(address);
            var first = new FileInfo(path).Length;
            journal.Make(To("10.1.0.0/16"));
            var whole = File.ReadAllBytes(path);
            var (survives, continues) = (true, true);
            for (var length = first; length <= whole.Length; length++)
            {
                File.WriteAllBytes(path, whole[..(int)length]);
                read = [];
                new Journal(path, new Recorder(read)).Undo();
                survives &= read.Count > 0 && read[^1] == address && (read.Count == 2) == (length >= whole.Length - 1);
                // The rest of a block that was never written can be zeros.
                File.WriteAllBytes(path, [.. whole[..(int)length], 0, 0, 0]);
                journal = new Journal(path, new Recorder(read = []));
                journal.Make(To("10.3.0.0/16"));
                journal.Undo();
                continues &= read.Contains(To("10.3.0.0/16"));
            }
            Check("a line that was cut off does not hide the others", survives);
            Check("nor spoil the next", continues);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class Recorder(List<Change> undone) : INetwork
    {
        public bool Apply(Change change) => true;
        public void Undo(Change change) => undone.Add(change);
    }

    /// What the Swift library finds in a profile for the service.
    public static void Profile(PassTunnelCore core)
    {
        CheckedConfig Checked(string lines) => ConfigPolicy.Check(core, Encoding.UTF8.GetBytes($"client\nremote vpn.example.com 1194\n{lines}\ndev tun\n"));
        static string[] Active(CheckedConfig config) => [.. Encoding.UTF8.GetString(config.Text).Split('\n').Where(line => line != "" && !line.StartsWith('#'))];

        var config = Checked("pull-filter ignore \"route \"\nsetenv opt pull-filter accept dhcp-option\nroute-nopull\ndhcp-option DNS 10.77.0.1\n\"dns\" server 1 address '10.77.0.1' # comment");
        Check("the service takes over DNS and the pull filters", Active(config).SequenceEqual(["client", "remote vpn.example.com 1194", "route-nopull", "dev tun"]));
        Check("the filters in their order", config.PullFilters.SequenceEqual([new PullFilter("ignore", "route "), new PullFilter("accept", "dhcp-option")]));
        Check("the DNS options as OpenVPN splits them", config.IgnoresPushedRoutes && config.DnsOptions.Length == 2
            && config.DnsOptions[0].SequenceEqual(["dhcp-option", "DNS", "10.77.0.1"]) && config.DnsOptions[1].SequenceEqual(["dns", "server", "1", "address", "10.77.0.1"]));
        Check("whether the server sends options", config.PullsOptions && ConfigPolicy.Check(core, "pull\nremote vpn.example.com 1194\ndev tun\n"u8.ToArray()).PullsOptions
            && !ConfigPolicy.Check(core, "tls-client\n# pull\nremote vpn.example.com 1194\ndev tun\n"u8.ToArray()).PullsOptions);
        var plain = Checked("route 10.99.0.0 255.255.0.0\nredirect-gateway def1");
        Check("routes stay with OpenVPN", Active(plain).Length == 5 && plain is { PullFilters: [], DnsOptions: [], IgnoresPushedRoutes: false });
        foreach (var line in new[] { "suppress-timestamps", "machine-readable-output", "errors-to-stderr" })
            Check($"{line} has no effect", Active(Checked(line)).Length == 3);
        foreach (var line in new[]
        {
            "pull-filter ignore", "pull-filter drop x", "pull-filter ignore 'a\"b'", "pull-filter ignore 'a\\b'", $"pull-filter ignore {new string('x', PullFilters.MaxLength + 1)}",
            string.Join('\n', Enumerable.Range(0, PullFilters.MaxFilters + 1).Select(i => $"pull-filter ignore x{i}")),
            "<dhcp-option>\nDNS 10.77.0.1\n</dhcp-option>", "<pull-filter>\nx\n</pull-filter>"
        })
            Check($"{line.Split('\n')[0]} is refused", Code(() => Checked(line)) == "config_not_allowed");

        // CreateProcess takes 32,767 characters; every argument also needs two quotes and a space.
        var most = Checked(string.Join('\n', Enumerable.Range(0, PullFilters.MaxFilters).Select(i => $"pull-filter accept \"route {i} {new string('x', 90)}\"")));
        var length = OpenVpnArguments.For(most, "PassTunnel", 65535, signsIn: true).Sum(argument => argument.Length + 3);
        var letters = Checked(string.Join('\n', "abcdefghijklmnopqrstuvwxyz".Select(letter => $"pull-filter accept {letter}")));
        length = Math.Max(length, OpenVpnArguments.For(letters, "PassTunnel", 65535, signsIn: true).Sum(argument => argument.Length + 3));
        Check($"the longest command line has {length} characters", length < 32_000);
    }
}
