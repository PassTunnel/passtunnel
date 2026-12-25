using System.Net;
using System.Net.NetworkInformation;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using static PassTunnel.Service.Tests.PolicyChecks;

namespace PassTunnel.Service.Tests;

/// Several sessions at once, on a computer that is made up: it has a table of routes, name rules and a filter, and does with them what Windows does.
internal static class SeveralChecks
{
    internal const ulong Lan = 1;

    internal sealed class Computer : IWindowsNetwork, INameRules
    {
        public List<Route> Table { get; } = [NetworkChecks.Way(Lan, "0.0.0.0/0", "192.168.1.1"), NetworkChecks.Way(Lan, "192.168.1.0/24"), NetworkChecks.Way(Lan, "192.168.1.5/32")];
        public Dictionary<string, NameRuleChange> Rules { get; } = [];
        public Dictionary<Guid, string> AdapterDns { get; } = [];
        public Filter? Current { get; private set; }
        public bool RefusesFilter { get; set; }
        public string? CannotUndo { get; set; }

        /// Called each time somebody looks at the routes or changes something.
        public Action? Seen { get; set; }

        public sealed class Filter(Computer computer, FilterRule[] rules) : IFilter
        {
            public FilterRule[] Rules { get; private set; } = rules;
            public bool IsInPlace { get; set; } = true;
            public bool RefusesChange { get; set; }
            public void Replace(FilterRule[] rules) => Rules = RefusesChange ? throw new System.ComponentModel.Win32Exception(5) : rules;
            public void Dispose() => computer.Current = null;
        }

        public string Everything => string.Join('\n', [.. Table.Select(route => $"{route}").Order(), .. Rules.Keys.Order(), .. AdapterDns.Keys.Select(adapter => $"{adapter}"), $"{Current != null}"]);
        List<Route> IWindowsNetwork.Routes()
        {
            Seen?.Invoke();
            return [.. Table];
        }

        public Route? WayTo(IPAddress address, IReadOnlySet<ulong>? without = null) =>
            Table.Where(route => route.Prefix.Contains(address) && without?.Contains(route.Adapter) != true).OrderByDescending(route => route.Prefix.PrefixLength).ThenBy(route => route.Adapter).FirstOrDefault();

        /// The adapter with the lowest number is the one with the lowest metric, wherever its routes are in the table.
        public Route? Uplink(IReadOnlySet<ulong> without) =>
            Table.Where(route => route.Prefix.PrefixLength == 0 && !without.Contains(route.Adapter)).OrderBy(route => route.Adapter).FirstOrDefault();
        public Dictionary<ulong, int> Mtus { get; } = [];
        public void SetMtu(ulong adapter, int mtu) => Mtus[adapter] = mtu;

        public IFilter OpenFilter(FilterRule[] rules)
        {
            if (RefusesFilter) throw new System.ComponentModel.Win32Exception(5);
            // The sublayer has a fixed name.
            if (Current != null) throw new InvalidOperationException("a second filter");
            return Current = new Filter(this, rules);
        }

        public bool Apply(Change change)
        {
            Seen?.Invoke();
            switch (change)
            {
                case AddressChange address:
                    var own = new TunnelAddress(IPAddress.Parse(address.Address), address.PrefixLength);
                    Table.AddRange([new(address.Adapter, own.Network, IPAddress.Any), new(address.Adapter, new IPNetwork(own.Address, 32), IPAddress.Any)]);
                    return true;
                case RouteChange route:
                    if (Table.Contains(route.ToRoute())) return false;
                    Table.Add(route.ToRoute());
                    return true;
                case AdapterDnsChange dns:
                    AdapterDns[dns.Adapter] = dns.Servers;
                    return true;
                case NameRuleChange rule:
                    Rules[rule.Key] = rule;
                    return true;
                default: throw new InvalidOperationException();
            }
        }

        public void Undo(Change change)
        {
            Seen?.Invoke();
            if (CannotUndo is { } word && change.ToString().Contains(word)) throw new System.ComponentModel.Win32Exception(5);
            switch (change)
            {
                case AddressChange address: Table.RemoveAll(route => route.Adapter == address.Adapter && route.IsOnLink); break;
                case RouteChange route: Table.Remove(route.ToRoute()); break;
                case AdapterDnsChange dns: AdapterDns.Remove(dns.Adapter); break;
                case NameRuleChange rule: Rules.Remove(rule.Key); break;
            }
        }

        public bool HasPolicy => false;
        Dictionary<string, string[]> INameRules.Read() => Rules.ToDictionary(rule => rule.Key, rule => rule.Value.Names);
        public string? ServersOf(string key) => Rules.GetValueOrDefault(key)?.Servers;
        public void Write(NameRuleChange rule) => Rules[rule.Key] = rule;
        public void Delete(string key) => Rules.Remove(key);
        public void Flush() { }
        public void Announce() { }

        /// The servers Windows asks for a name: the rule that fits best decides.
        public string AsksAt(string name) =>
            Rules.Values.SelectMany(rule => rule.Names.Where(other => NameResolution.IsCovered(name, other) && (other.StartsWith('.') || other == name)).Select(other => (other.Length, rule.Servers)))
                .OrderByDescending(found => found.Length).FirstOrDefault().Servers ?? "";

        public bool Passes(string address, int port, bool isOpenVpn = false, string? program = null) =>
            WayTo(IPAddress.Parse(address)) is { } way && (Current == null || NetworkChecks.Passes(Current.Rules, address, port, way.Adapter, isOpenVpn, program));

        /// Who carries what goes to this address.
        public ulong To(string address) => WayTo(IPAddress.Parse(address))?.Adapter ?? 0;
    }

    /// A VPN as its server sends it. Its adapter's number is its slot's and ten, and its gateway the first address of its network.
    /// <param name="Past">Routes past the tunnel, to the gateway `NetGateway`.</param>
    /// <param name="IsConnect">Of AnyConnect: on the fifth slot, with an address and no network of its own.</param>
    internal sealed record Vpn(
        string Name, int Slot, string Address, string Server, string[] Routes, string? Dns = null, string[]? Domains = null, bool IsFull = false, int Prefix = 24, string[]? Past = null,
        string NetGateway = "192.168.1.1", int Port = 1194, string[]? Search = null, bool IsConnect = false)
    {
        public ulong Adapter => (ulong)Slot + 10;
        public string Program => IsConnect ? ConnectProgram.Path : OpenVpnArguments.Program;
        public ConnectSettings Settings => new(
            IPAddress.Parse(Address), Prefix, 1400, IsFull, [.. Routes.Select(IPNetwork.Parse)], [.. (Past ?? []).Select(IPNetwork.Parse)], Dns == null ? [] : [Dns], Search ?? [], Domains ?? [], false, null, null);
        public string Gateway => IsConnect ? Address : $"{new TunnelAddress(IPAddress.Parse(Address), Prefix).Peer}";
        public ReportedRoutes Reported => new(
            new(IPAddress.Parse(Server), Port), IPAddress.Parse(Gateway), IPAddress.Parse(NetGateway), IsFull ? 1 : 0, false,
            [.. Routes.Select(route => ToGateway(route, Gateway)), .. (Past ?? []).Select(route => ToGateway(route, NetGateway))], []);
        public string[] Pushed => Dns == null ? []
            : [$"dns server 1 address {Dns}", .. (Domains ?? []).Select(domain => $"dns server 1 resolve-domains {domain}"), .. (Search ?? []).Select(domain => $"dns search-domains {domain}")];

        private static (string?, string?, string?) ToGateway(string network, string gateway)
        {
            var route = IPNetwork.Parse(network);
            return ($"{route.BaseAddress}", $"{Ipv4.FromBits((uint)(uint.MaxValue * (1UL << 32 - route.PrefixLength)))}", gateway);
        }
    }

    internal sealed class World : IDisposable
    {
        private readonly string folder = Directory.CreateTempSubdirectory("passtunnel-several").FullName;
        public Computer Computer { get; } = new();
        public Connections Connections { get; private set; }
        public Dictionary<string, (Connections.Connection Connection, Vpn Vpn)> Up { get; } = [];

        /// The one that each uses now, also while it still connects.
        private readonly Dictionary<Connections.Connection, string> servers = [];

        /// The one that came up last is the last.
        private readonly List<string> order = [];

        /// Before anything was connected.
        public string Before { get; }

        public World()
        {
            Connections = Service();
            Before = Computer.Everything;
        }

        private Connections Service() => new(Computer, new NameResolution(Computer), network => Slot.All(folder, network));

        /// The service was killed and started again. The filter goes with its process.
        public void Restart()
        {
            Computer.Current?.Dispose();
            Up.Clear();
            servers.Clear();
            order.Clear();
            Connections = Service();
            Connections.UndoAll();
        }

        public Connections.Connection Begin(Vpn vpn)
        {
            var connection = Connections.Begin(Connections.Slots[vpn.Slot - 1], vpn.Name);
            connection.Use(new TunnelAdapter(vpn.Adapter, new Guid(vpn.Slot, 0, 0, new byte[8])));
            UseServer(connection, vpn);
            return connection;
        }

        public void UseServer(Connections.Connection connection, Vpn vpn)
        {
            connection.UseServer(vpn.Reported.Server!);
            servers[connection] = vpn.Server;
        }

        public void End(Connections.Connection connection)
        {
            servers.Remove(connection);
            connection.End();
        }

        public TunnelSetup Finish(Connections.Connection connection, Vpn vpn)
        {
            servers[connection] = vpn.Server;
            connection.TakeAddress(vpn.IsConnect ? vpn.Settings.Assigned : new(IPAddress.Parse(vpn.Address), vpn.Prefix), 1400, vpn.Reported.Server);
            var setup = vpn.IsConnect ? connection.Apply(vpn.Settings) : connection.Apply(new CheckedConfig([], ["1.2"]), vpn.Reported, vpn.Pushed);
            order.Add(vpn.Name);
            // Without its server it has no names.
            Up[vpn.Name] = (connection, setup.LeftOut.Any(text => text.StartsWith("DNS server")) ? vpn with { Dns = null, Domains = null } : vpn);
            return setup;
        }

        /// Null when it was refused. Then nothing of it is left, as in a session.
        public TunnelSetup? Connect(Vpn vpn, out Reply? refusal)
        {
            refusal = null;
            Connections.Connection? connection = null;
            try { return Finish(connection = Begin(vpn), vpn); }
            catch (RefusedException e)
            {
                refusal = e.Reply;
                if (connection != null) End(connection);
                return null;
            }
        }

        public TunnelSetup Connect(Vpn vpn) => Connect(vpn, out var refusal) ?? throw new InvalidOperationException($"{vpn.Name}: {refusal}");
        public string Try(Vpn vpn) => Connect(vpn, out var refusal) == null ? $"{refusal!.Code} {refusal.Detail}" : "ok";

        public void End(string name)
        {
            Up.Remove(name, out var ending);
            order.Remove(name);
            End(ending.Connection);
        }

        /// What is wrong with one of them, or null.
        public string? Problem()
        {
            foreach (var (name, (connection, vpn)) in Up)
            {
                if (connection.Missing() is { } missing) return $"{name}: {missing}";
                if (Computer.To(vpn.Gateway) != vpn.Adapter) return $"{name}: its own network goes elsewhere";
                if (Computer.To(vpn.Server) == vpn.Adapter) return $"{name}: its server is asked through itself";
                if (Computer.To(vpn.Server) is not Lan and var through && Up.Values.All(other => other.Vpn.Adapter != through)) return $"{name}: its server is behind a tunnel that is gone";
                if (!Computer.Passes(vpn.Server, vpn.Port, program: vpn.Program)) return $"{name}: the filter does not let it reach its server";
                if (vpn.Dns != null && DnsProblem(vpn, IPAddress.Parse(vpn.Dns)) is { } dns) return $"{name}: its DNS server {dns}";
                // Those that came before it had their names already.
                if (vpn is { IsFull: true, Dns: not null })
                    foreach (var asked in new[] { "www.example" }.Concat((vpn.Domains ?? []).Select(domain => $"files.{domain}")).Select(Computer.AsksAt))
                        if (asked != vpn.Dns && order.Skip(order.IndexOf(name) + 1).Any(later => Up[later].Vpn.Dns == asked)) return $"{name}: a later one is asked for its names, at {asked}";
                foreach (var domain in vpn.Domains ?? [])
                    if (!vpn.IsFull && Computer.AsksAt($"files.{domain}") != vpn.Dns) return $"{name}: {domain} is asked at \"{Computer.AsksAt($"files.{domain}")}\"";
            }
            // Whatever a tunnel has goes into one, but for the servers in use and what its own server wants past it.
            foreach (var past in Computer.Table.Where(route => route is { Adapter: Lan, IsOnLink: false, Prefix.PrefixLength: > 0 } && !(route.Prefix.PrefixLength == 32 && servers.ContainsValue($"{route.Prefix.BaseAddress}"))))
                if (Computer.Table.FirstOrDefault(route => route.Adapter > Lan && past.Prefix.IsInside(route.Prefix)
                    && !Up.Values.Any(up => up.Vpn.Adapter == route.Adapter && up.Vpn.Past?.Contains($"{past.Prefix}") == true)) is { } around) return $"{past.Prefix} goes around the tunnel that has {around.Prefix}";
            var isFull = Up.Values.Any(up => up.Vpn.IsFull);
            if (isFull != (Computer.Current != null)) return "the filter";
            if (isFull && (Computer.To("198.51.100.7") == Lan || Computer.Passes("192.168.1.1", 53) || NetworkChecks.Passes(Computer.Current!.Rules, "2001:db8::1", 443, Lan))) return "something goes around the full tunnel";
            return null;
        }

        /// It is asked in its own tunnel, or where it would be without any other one: outside, or with all else in a full tunnel.
        private string? DnsProblem(Vpn vpn, IPAddress server)
        {
            var way = Computer.WayTo(server)!;
            // Its VPN server is reached past its tunnel, also when it is alone.
            if (vpn.Server == vpn.Dns) return null;
            if (way.Adapter == vpn.Adapter) return Computer.Passes($"{server}", 53) ? null : "is blocked";
            if (vpn.Routes.Append(vpn.Address + "/32").Any(route => IPNetwork.Parse(route).Contains(server))) return "is not asked in its tunnel";
            return way.Adapter == Lan || way.Prefix.PrefixLength == 1 ? null : "is asked in the tunnel of another one";
        }

        public void Dispose() => Directory.Delete(folder, recursive: true);
    }

    private static readonly Vpn
        Work = new("work", 1, "10.81.0.2", "192.0.2.10", ["10.99.0.0/24"], "10.81.0.1", ["corp.example"]),
        Home = new("home", 2, "10.82.0.2", "192.0.2.20", ["10.98.0.0/16"], "10.98.0.53", ["home.example"]),
        Full = new("full", 3, "10.83.0.2", "192.0.2.30", [], "10.83.0.1", ["all.example"], IsFull: true);

    public static void Run()
    {
        Together();
        Servers();
        Conflicts();
        PastTheTunnel();
        DnsServers();
        OtherServer();
        MuchBesideAll();
        Names();
        Ports();
        Crashes();
        OneAtATime();
        Adapters();
        Sizes();
        AnyOrder();
        Lines();
    }

    private static void Together()
    {
        foreach (var order in new[] { new[] { Work, Home, Full }, [Full, Work, Home], [Work, Full, Home] })
            foreach (var first in order)
            {
                using var world = new World();
                foreach (var vpn in order) world.Connect(vpn);
                var words = $"{string.Join(", ", order.Select(vpn => vpn.Name))}, and {first.Name} ends first";
                var together = world.Problem();
                Check($"three at once: {words}: {together}", together == null);
                foreach (var vpn in order.Where(vpn => vpn != first).Prepend(first))
                {
                    world.End(vpn.Name);
                    var left = world.Problem();
                    Check($"the others go on after {vpn.Name}: {words}: {left}", left == null);
                }
                Check($"nothing is left: {words}", world.Computer.Everything == world.Before);
            }
        using var busy = new World();
        busy.Connect(Full);
        var connection = busy.Begin(Work);
        Check("one that still connects reaches its server on any port past the filter", NetworkChecks.Passes(busy.Computer.Current!.Rules, Work.Server, 1194, Lan, isOpenVpn: true));
        connection.End();
        Check("and its end leaves the filter to the other", busy.Problem() == null);
    }

    private static void Servers()
    {
        using var world = new World();
        // The server of one is in a network of the other.
        var inside = Home with { Server = "10.99.0.7" };
        world.Connect(Work);
        world.Connect(inside);
        Check("a server behind another tunnel is reached through that one", world.Computer.To(inside.Server) == Work.Adapter && world.Problem() == null);
        world.End("work");
        Check("and in another way once that one is over", world.Computer.To(inside.Server) == Lan && world.Problem() == null);
        world.Connect(Work);
        Check("a tunnel that comes later leaves the way to it as it is", world.Computer.To(inside.Server) == Lan && world.Problem() == null);
        world.End("home");
        Check("until it is over", world.Computer.To(inside.Server) == Work.Adapter && world.Problem() == null);
        world.End("work");

        // Its own routes have its server in them, so it needs a route to it, and that leads through the other.
        var captures = Home with { Server = "10.99.0.7", Routes = ["10.98.0.0/15"] };
        world.Connect(Work with { Routes = ["10.99.0.0/16"] });
        var setup = world.Connect(captures with { Routes = ["10.98.0.0/16", "10.99.0.0/16"] });
        Check($"the network it shares stays with the first: {string.Join(" | ", setup.LeftOut)}", setup.LeftOut is ["route 10.99.0.0/16 (another VPN connection has the route 10.99.0.0/16)"] && world.Problem() == null);
        world.End("home");
        world.End("work");
        world.Connect(Work with { Routes = ["10.99.0.0/16"] });
        world.Connect(captures);
        Check("a wider network than the first one's is allowed beside it", world.Computer.To("10.98.1.1") == Home.Adapter && world.Computer.To("10.99.1.1") == Work.Adapter && world.Problem() == null);
        world.End("work");
        Check($"the way to the server is found anew when the tunnel it led through ends: {world.Problem()}", world.Computer.To(captures.Server) == Lan && world.Computer.To("10.99.1.1") == Home.Adapter && world.Problem() == null);
        world.End("home");
        Check("nothing of that is left", world.Computer.Everything == world.Before);

        // In the network of the other one, which goes with it.
        world.Connect(Work);
        world.Connect(Home with { Server = "10.81.0.77", Routes = ["10.0.0.0/8"] });
        Check("a server in the network of another one is reached there", world.Computer.To("10.81.0.77") == Work.Adapter && world.Problem() == null);
        world.End("work");
        Check($"and not in its own tunnel after that: {world.Problem()}", world.Computer.To("10.81.0.77") == Lan && world.Problem() == null);
        world.End("home");

        // Both with a full tunnel's need for a route to the same server.
        foreach (var isFullFirst in new[] { true, false })
        {
            var (one, other) = (Full with { Server = "10.98.0.9" }, Home with { Server = "10.98.0.9", Dns = "10.82.0.1" });
            world.Connect(isFullFirst ? one : other);
            world.Connect(isFullFirst ? other : one);
            Check($"two that need the same route: {world.Problem()}", world.Problem() == null && world.Computer.To(one.Server) == Lan);
            world.End(isFullFirst ? "full" : "home");
            Check($"it stays for the one that is left: {world.Problem()}", world.Problem() == null && world.Computer.To(one.Server) == Lan);
            world.End(isFullFirst ? "home" : "full");
            Check("and goes with the last", world.Computer.Everything == world.Before);
        }

        world.Connect(Work);
        var pending = world.Begin(Home);
        world.Connect(Full);
        Check("one that still connects keeps the way to its server when a full tunnel comes up", world.Computer.To(Home.Server) == Lan);
        world.Finish(pending, Home);
        Check("and comes up beside it", world.Problem() == null);
    }

    private static void Conflicts()
    {
        using var world = new World();
        void Is(string what, Vpn there, Vpn next, string expected)
        {
            world.Connect(there);
            var said = world.Try(next);
            var problem = world.Problem();
            Check($"{what}: {said}; {problem}", said == expected && (expected == "ok" || world.Up.Count == 1) && problem == null);
            foreach (var name in world.Up.Keys.ToArray()) world.End(name);
            Check($"nothing is left after {what}", world.Computer.Everything == world.Before);
        }
        Is("two full tunnels", Full, Home with { IsFull = true }, "full_tunnel_conflict full");
        Is("a full tunnel and one with half of the internet", Full, Home with { Routes = ["128.0.0.0/2"], Dns = null }, "full_tunnel_conflict full");
        Is("the other way round", Home with { Routes = ["128.0.0.0/2"], Dns = null, Domains = null }, Full, "full_tunnel_conflict home");
        Is("a full tunnel in small parts", Full, Home with { Routes = [.. Enumerable.Range(0, 224).Select(i => $"{i}.0.0.0/8")], Dns = null }, "full_tunnel_conflict full");
        Is("the same network", Work, Home with { Address = "10.81.0.9", Dns = null }, "address_conflict work");
        Is("a part of it", Work, Home with { Address = "10.81.0.130", Prefix = 25, Dns = null }, "address_conflict work");
        Is("all of it", Work, Home with { Address = "10.81.3.4", Prefix = 16, Dns = null }, "address_conflict work");
        Is("a network the other one has a route for", Work, Home with { Address = "10.99.0.2", Dns = null }, "address_conflict work");
        Is("one with the other one's server in it", Work with { Server = "10.82.0.77" }, Home, "address_conflict work");
        Is("one with the other one's DNS server in it", Work with { Routes = ["10.0.0.0/8"], Dns = "10.82.0.53" }, Home, "address_conflict work");
        Is("one inside a wide route of the other", Work with { Routes = ["10.0.0.0/8"] }, Home, "ok");
        Is("a wide route around the other", Home, Work with { Routes = ["10.0.0.0/8"] }, "ok");
        world.Connect(Work);
        var reply = world.Try(Home with { Server = Work.Server });
        Check($"the same server is no conflict: {reply}", reply == "ok" && world.Problem() == null);
        world.End("home");
        var setup = world.Connect(Home with { Routes = ["10.98.0.0/16", "10.81.0.0/25", "10.99.0.0/24", "192.0.2.10/32"] });
        Check($"what the first one has it keeps: {string.Join(" | ", setup.LeftOut)}", setup.LeftOut.Length == 3 && setup.LeftOut.All(text => text.StartsWith("route ")) && world.Problem() == null);
        world.End("home");
        world.Connect(Home with { Routes = ["10.98.0.0/16", "10.99.0.0/25"] });
        Check("but a narrower network is an exception to its wider one", world.Problem() == null && world.Computer.To("10.99.0.5") == Home.Adapter && world.Computer.To("10.99.0.200") == Work.Adapter);
        world.End("home");
        Check("until it is over", world.Computer.To("10.99.0.5") == Work.Adapter);
        world.End("work");
        world.Connect(Work with { Routes = ["10.0.0.0/8"] });
        setup = world.Connect(Home with { Routes = ["10.0.0.0/9"], Dns = "10.82.0.1" });
        Check($"not one with the DNS server of the wider one in it: {string.Join(" | ", setup.LeftOut)}", world.Problem() == null);
        world.End("home");
        world.End("work");

        // It has no route for its own DNS server, and asks it where Windows finds it.
        world.Connect(Work with { Dns = "192.0.2.53", Domains = null });
        setup = world.Connect(Home with { Routes = ["10.98.0.0/16", "192.0.2.32/27"] });
        Check($"nor one that takes a DNS server outside its tunnel from the first: {string.Join(" | ", setup.LeftOut)}", setup.LeftOut is ["route 192.0.2.32/27 (the DNS server 192.0.2.53 of another VPN connection is in it)"] && world.Computer.To("192.0.2.53") == Lan);
        world.End("home");
        world.End("work");

        // As of another program: with that one the user has nothing to choose from.
        world.Computer.Table.Add(NetworkChecks.Way(2, "10.82.0.0/16", "10.200.0.1"));
        world.Connect(Work);
        Check("another program's network is another matter", world.Try(Home) == "route_conflict 10.82.0.2/24 overlaps 10.82.0.0/16" && world.Problem() == null);
    }

    /// Routes to `net_gateway`, which lie on the adapter of the network this computer is in.
    private static void PastTheTunnel()
    {
        using var world = new World();
        void Clear()
        {
            foreach (var name in world.Up.Keys.ToArray()) world.End(name);
            Check("nothing is left of it", world.Computer.Everything == world.Before);
        }
        // Whatever OpenVPN has found as the gateway: the network's, or the full tunnel's.
        foreach (var gateway in new[] { "192.168.1.1", Full.Gateway })
        {
            world.Connect(Full);
            var beside = world.Connect(Home with { Past = ["203.0.113.0/24", "0.0.0.0/2"], NetGateway = gateway });
            Check($"beside a full tunnel nothing goes past it: {string.Join(" | ", beside.LeftOut)}", world.Computer.To("203.0.113.5") == Full.Adapter && world.Computer.To("8.8.8.8") == Full.Adapter && world.Problem() == null
                && beside.LeftOut is ["route 203.0.113.0/24 (past the tunnel of another VPN connection, which has all traffic)", "route 0.0.0.0/2 (past the tunnel of another VPN connection, which has all traffic)"]);
            Clear();
        }
        foreach (var past in new string[][] { ["203.0.113.0/24"], [.. Enumerable.Range(1, 223).Where(i => i != 127).Select(i => $"{i}.0.0.0/8")], ["198.51.100.7/32"] })
        {
            world.Connect(Home with { Past = past, Address = "10.82.0.2" });
            Check($"nor does a full tunnel come up beside {past.Length} such routes", world.Try(Full) == "full_tunnel_conflict home" && world.Problem() == null);
            Clear();
        }
        world.Connect(Home with { Past = [$"{Full.Server}/32"] });
        Check("one to its server is a way to a server", world.Try(Full) == "ok" && world.Problem() == null);
        world.End("home");
        Check("which it keeps", world.Problem() == null && world.Computer.To(Full.Server) == Lan);
        Clear();

        // The server of a third one.
        world.Connect(Home with { Past = ["10.99.0.7/32"] });
        world.Connect(Work with { Server = "10.99.0.7", Routes = [] });
        Check("one to the server of a third one is none for this one", world.Try(Full) == "full_tunnel_conflict home" && world.Problem() == null);
        var kept = world.Connect(Full with { IsFull = false, Routes = ["10.99.0.0/24"] });
        world.End("work");
        Check($"nor is it still there when that one is over: {string.Join(" | ", kept.LeftOut)}", world.Problem() == null && kept.LeftOut.Contains("route 10.99.0.0/24 (another VPN connection has the route 10.99.0.7/32 past its tunnel)"));
        Clear();

        foreach (var (what, past) in new[] { ("a part of its route", "10.99.0.0/25"), ("its route", "10.99.0.0/24"), ("more than its route", "10.99.0.0/16"), ("its network", "10.81.0.0/24"), ("its gateway", "10.81.0.1/32"), ("its DNS server", "192.0.2.53/32") })
        {
            var there = Work with { Dns = "192.0.2.53", Routes = ["10.99.0.0/24"], Domains = null };
            world.Connect(there);
            var beside = world.Connect(Home with { Past = [past, "203.0.113.0/24"], Domains = ["home.example"] });
            Check($"nothing past it takes {what}: {string.Join(" | ", beside.LeftOut)}", beside.LeftOut.Length == 1 && beside.LeftOut[0].StartsWith($"route {past} (past the tunnel of another VPN connection, which has ")
                && world.Computer.Table.All(route => $"{route.Prefix}" != past || route.Adapter == there.Adapter) && world.Computer.To("203.0.113.5") == Lan);
            Clear();
        }
        // The other way round the route is there already.
        foreach (var past in new[] { "10.99.0.0/25", "10.99.0.0/24", "10.99.0.0/16" })
        {
            world.Connect(Home with { Past = [past] });
            var beside = world.Connect(Work with { Routes = ["10.99.0.0/24", "10.97.0.0/24"] });
            Check($"a network that partly goes past another tunnel is left out and named: {string.Join(" | ", beside.LeftOut)}", beside.LeftOut is [var left] && left == $"route 10.99.0.0/24 (another VPN connection has the route {past} past its tunnel)"
                && world.Problem() == null && !beside.Tunnel.Routes.Contains("10.99.0.0/24"));
            Clear();
        }
        world.Connect(Work with { Past = ["10.98.0.0/24"] });
        var unnamed = world.Connect(Home);
        Check($"nor is its DNS server asked outside of it: {string.Join(" | ", unnamed.LeftOut)}", world.Computer.AsksAt("files.home.example") == "" && unnamed.Tunnel.DnsServers is []
            && unnamed.LeftOut.Contains("DNS server 10.98.0.53 (another VPN connection has a route past its tunnel for it)") && world.Problem() == null);
        Clear();
        foreach (var past in new[] { "10.81.0.0/25", "10.81.0.0/24", "10.81.0.1/32" })
        {
            world.Connect(Home with { Past = [past] });
            Check($"its own network cannot be such a one: {past}", world.Try(Work) == "address_conflict home" && world.Problem() == null);
            Clear();
        }
        world.Connect(Home with { Past = ["10.81.0.0/16"] });
        Check("but one inside it is the narrower one", world.Try(Work) == "ok" && world.Computer.To(Work.Gateway) == Work.Adapter);
        Clear();
        var alone = world.Connect(Full with { Past = ["203.0.113.0/24"] });
        Check("alone a server decides itself what goes past its tunnel", alone.LeftOut is [] && world.Computer.To("203.0.113.5") == Lan);
        var narrow = world.Connect(Home with { Routes = ["203.0.0.0/16"] });
        Check($"and nobody else says that it has it: {string.Join(" | ", narrow.LeftOut)}", narrow.LeftOut is ["route 203.0.0.0/16 (another VPN connection has the route 203.0.113.0/24 past its tunnel)"]);
        Clear();
    }

    /// Names are asked in the tunnel of the VPN they belong to, or not at all.
    private static void DnsServers()
    {
        const string has = "another VPN connection has a route to it";
        foreach (var (what, there, server, why) in new[]
        {
            ("a narrower route", Work with { Routes = ["10.98.0.0/24"] }, "10.98.0.53", has), ("a route for it alone", Work with { Routes = ["10.98.0.53/32"] }, "10.98.0.53", has),
            ("the same route", Work with { Routes = ["10.98.0.0/16"] }, "10.98.0.53", has), ("its network", Work, "10.81.0.77", has), ("a route to one that is in no tunnel", Work with { Routes = ["192.0.2.32/27"] }, "192.0.2.53", has),
            ("the address as its server's", Work with { Server = "10.98.0.53" }, "10.98.0.53", "it is the server of another VPN connection")
        })
        {
            using var world = new World();
            world.Connect(there);
            var next = Home with { Dns = server };
            var setup = world.Connect(next);
            Check($"a DNS server is not asked when another connection has {what}: {string.Join(" | ", setup.LeftOut)}", world.Computer.AsksAt("files.home.example") == "" && setup.LeftOut.Contains($"DNS server {server} ({why})")
                && setup.Tunnel is { DnsServers: [], DnsDomains: [] } && world.Problem() == null);
            Check($"and with all traffic there is no connection without one: {what}", world.Try(Full with { Dns = server }) == "dns_not_reachable no DNS server is reached through the tunnel" && world.Problem() == null);
        }
        using var beside = new World();
        beside.Connect(Full);
        var outside = beside.Connect(Home with { Dns = "192.0.2.53" });
        Check($"a full tunnel has it with all the rest: {string.Join(" | ", outside.LeftOut)}", outside.LeftOut is [] && outside.Tunnel.DnsServers is ["192.0.2.53"] && beside.Computer.AsksAt("files.home.example") == "192.0.2.53" && beside.Problem() == null);
        beside.End("home");
        beside.Connect(Work with { Routes = ["10.98.0.0/24"] });
        Check("but not what another one has beside it", beside.Connect(Home).LeftOut.Contains($"DNS server 10.98.0.53 ({has})") && beside.Problem() == null);
        using var two = new World();
        two.Connect(Work with { Routes = ["10.98.0.0/24"] });
        var some = two.Connections.Begin(two.Connections.Slots[1], "home");
        some.Use(new TunnelAdapter(Home.Adapter, Guid.NewGuid()));
        some.TakeAddress(new(IPAddress.Parse(Home.Address), 24), 1400, Home.Reported.Server);
        var rest = some.Apply(new CheckedConfig([], ["1.2"]), Home.Reported, ["dns server 1 address 10.98.0.53 10.98.7.53", "dns server 1 resolve-domains home.example"]);
        Check($"of two the other one is asked: {string.Join(" | ", rest.LeftOut)}", rest.Tunnel.DnsServers is ["10.98.7.53"] && two.Computer.AsksAt("files.home.example") == "10.98.7.53" && rest.LeftOut is [$"DNS server 10.98.0.53 ({has})"]);
    }

    /// As when the first server of a profile does not answer.
    private static void OtherServer()
    {
        const string next = "192.0.2.99";
        foreach (var isSaidLate in new[] { false, true })
        {
            using var world = new World();
            var connecting = world.Begin(Home);
            world.Connect(Full);
            Check("the way to a server that is tried", world.Computer.To(Home.Server) == Lan);
            if (!isSaidLate) world.UseServer(connecting, Home with { Server = next });
            else connecting.TakeAddress(new(IPAddress.Parse(Home.Address), 24), 1400, new(IPAddress.Parse(next), 1194));
            Check("goes when another one is", world.Computer.To(Home.Server) == Full.Adapter && (isSaidLate || world.Problem() == null) && world.Up["full"].Connection.Missing() == null);
            world.End(connecting);
            Check("and stays away", world.Problem() == null);
            world.End("full");
            Check("nothing is left of that", world.Computer.Everything == world.Before);
        }
        using var shared = new World();
        var (one, two) = (shared.Begin(Home), shared.Begin(Work with { Server = Home.Server }));
        shared.Connect(Full);
        shared.UseServer(one, Home with { Server = next });
        Check("not when a third one uses it", shared.Computer.To(Home.Server) == Lan);
        shared.UseServer(two, Work with { Server = next });
        Check("until that one goes on, too", shared.Computer.To(Home.Server) == Full.Adapter && shared.Problem() == null);
    }

    private static void MuchBesideAll()
    {
        string[] Parts(int first, int count) => [.. Enumerable.Range(first, count).Select(i => $"{i}.0.0.0/8")];
        Check("public addresses are counted once, and others not at all", Ipv4.PublicAddresses(new[] { "8.0.0.0/8", "8.8.0.0/16", "8.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "172.16.0.0/12", "192.168.0.0/16" }.Select(IPNetwork.Parse)) == 1 << 24
            && Ipv4.PublicAddresses([IPNetwork.Parse("0.0.0.0/0")]) == (1L << 32) - (3L << 24) - (1L << 29) - (1 << 22) - (1 << 20) - (2 << 16) - (1 << 17) - 4 * 256 && Ipv4.PublicAddresses([]) == 0);
        foreach (var (what, routes, isAllowed) in new (string, string[], bool)[]
        {
            ("one /8", Parts(8, 1), true), ("one in halves and once more", ["8.0.0.0/9", "8.128.0.0/9", "8.8.8.0/24"], true), ("a little more", ["8.0.0.0/8", "9.0.0.0/30"], false), ("two", Parts(8, 2), false),
            ("nearly all", [.. Parts(1, 223).Where(part => part is not ("127.0.0.0/8" or "11.0.0.0/8"))], false), ("all that is not public", ["10.0.0.0/8", "100.64.0.0/10", "172.16.0.0/12", "192.168.0.0/17", "8.0.0.0/8"], true),
            ("/7 with a private half", ["10.0.0.0/7"], true), ("/7 without", ["8.0.0.0/7"], false)
        })
        {
            var (some, all) = (Home with { Routes = routes, Dns = null, Domains = null }, Full with { Address = "172.31.0.2", Dns = null, Domains = null });
            foreach (var isFullFirst in new[] { true, false })
            {
                using var world = new World();
                world.Connect(isFullFirst ? all : some);
                var said = world.Try(isFullFirst ? some : all);
                Check($"{what} beside a full tunnel, {(isFullFirst ? "after" : "before")} it: {said}; {world.Problem()}", said == (isAllowed ? "ok" : $"full_tunnel_conflict {(isFullFirst ? "full" : "home")}") && world.Problem() == null);
            }
        }
        using var split = new World();
        split.Connect(Work);
        Check("beside a split one it may have more", split.Try(Home with { Routes = Parts(20, 40), Dns = null, Domains = null }) == "ok");
    }

    /// A server on the port of DNS, as a profile can name any. And one with an IPv6 address.
    private static void Ports()
    {
        using var world = new World();
        world.Connect(Full);
        var trap = Home with { Server = "192.168.1.1", Port = 53 };
        var connecting = world.Begin(trap);
        Check("a server on the port of DNS is reached by openvpn.exe as soon as it is known", world.Computer.Passes("192.168.1.1", 53, isOpenVpn: true));
        Check("and by nobody else", !world.Computer.Passes("192.168.1.1", 53) && world.Problem() == null);
        world.Finish(connecting, trap);
        Check("also when it is connected", !world.Computer.Passes("192.168.1.1", 53) && world.Problem() == null);
        world.End("home");
        Check("and then nobody does", !world.Computer.Passes("192.168.1.1", 53, isOpenVpn: true) && world.Problem() == null);
        connecting = world.Connections.Begin(world.Connections.Slots[1], "home");
        connecting.Use(new TunnelAdapter(12, Guid.NewGuid()));
        connecting.UseServer(new(IPAddress.Parse("2001:db8::9"), 1194));
        Check("one with an IPv6 address, too", NetworkChecks.Passes(world.Computer.Current!.Rules, "2001:db8::9", 1194, Lan, isOpenVpn: true) && !NetworkChecks.Passes(world.Computer.Current!.Rules, "2001:db8::9", 1194, Lan));
        connecting.End();
    }

    /// While one session looks at the network or changes it, no other one does.
    private static void OneAtATime()
    {
        void Step(Connections.Connection connection, Vpn vpn, string step)
        {
            if (step == "address") connection.TakeAddress(new(IPAddress.Parse(vpn.Address), vpn.Prefix), 1400, vpn.Reported.Server);
            else if (step == "routes") connection.Apply(new CheckedConfig([], ["1.2"]), vpn.Reported, vpn.Pushed);
            else if (step == "look") connection.Missing();
            else connection.End();
        }
        string[] steps = ["address", "routes", "look", "end"];
        foreach (var step in steps)
            foreach (var other in steps)
            {
                using var world = new World();
                var (one, two) = (world.Begin(Work), world.Begin(Home));
                foreach (var before in steps.TakeWhile(before => before != step)) Step(one, Work, before);
                foreach (var before in steps.TakeWhile(before => before != other)) Step(two, Home, before);
                using var isIn = new ManualResetEventSlim();
                using var goOn = new ManualResetEventSlim();
                var seen = 0;
                world.Computer.Seen = () =>
                {
                    if (Interlocked.Increment(ref seen) > 1) return;
                    isIn.Set();
                    goOn.Wait(5000);
                };
                var first = Task.Run(() => Step(one, Work, step));
                isIn.Wait(5000);
                var second = Task.Run(() => Step(two, Home, other));
                var isAlone = !second.Wait(30) && seen == 1;
                goOn.Set();
                Check($"\"{other}\" waits for the \"{step}\" of another session", isAlone && Task.WaitAll([first, second], 5000));
                world.Computer.Seen = null;
            }
    }

    /// Only what is in the installer's record, whatever it is called.
    private static void Adapters()
    {
        var (first, more, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string driver = "OpenVPN Data Channel Offload";
        object? Record(string name) => name switch { "Adapter" => $"{first:B}", "MoreAdapters" => new[] { "nothing", $"{more:B}" }, _ => null };
        bool IsOurs(Guid id, string description = driver) => TunnelAdapter.IsOurs($"{id:B}".ToUpperInvariant(), description, Record);
        Check("the installer's adapters are the service's", IsOurs(first) && IsOurs(more, driver + " #2"));
        Check("no others with their names, nor others of the record", !IsOurs(other) && !IsOurs(first, "Wintun Userspace Tunnel") && !IsOurs(Guid.Empty) && !TunnelAdapter.IsOurs("PassTunnel", driver, Record));
        NetworkInterface[] there = [new FakeAdapter("PassTunnel", first), new FakeAdapter("PassTunnel 2", other), new FakeAdapter("PassTunnel 3", more), new FakeAdapter("PassTunnel 4", more, "Wintun Userspace Tunnel")];
        Check("the service counts no others", TunnelAdapter.There(() => there, Record).SequenceEqual([1, 3]));
        foreach (var name in new[] { "PassTunnel 2", "PassTunnel 4", "PassTunnel 5" })
        {
            var refusal = "";
            try { TunnelAdapter.FindIdle(name, () => there, Record); }
            catch (RefusedException e) { refusal = $"{e.Reply.Code} {e.Reply.Detail}"; }
            // Without Windows, one that is taken ends in another way.
            catch (Exception e) { refusal = e.GetType().Name; }
            Check($"nor does it use them: {refusal}", refusal == $"adapter_missing {name}{(name == "PassTunnel 5" ? "" : " is not the installer's")}");
        }
        Check("without a record there are none", !TunnelAdapter.IsOurs($"{first:B}", driver, _ => null) && TunnelAdapter.IsOurs($"{first:B}", driver, name => name == "Adapter" ? $"{first:B}" : null));
    }

    private sealed class FakeAdapter(string name, Guid id, string description = "OpenVPN Data Channel Offload") : NetworkInterface
    {
        public override string Name => name;
        public override string Id => $"{id:B}";
        public override string Description => description;
        // Nobody uses it.
        public override OperationalStatus OperationalStatus => OperationalStatus.Down;
        public override IPInterfaceProperties GetIPProperties() => Loopback.GetIPProperties();
        private static readonly NetworkInterface Loopback = GetAllNetworkInterfaces().First(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback);
    }

    private static void Names()
    {
        NamesBesideAll();
        using var world = new World();
        var every = Work with { Domains = null };
        world.Connect(every);
        world.Connect(Home);
        Check("a domain of its own beside one that is asked for every name", world.Problem() == null && world.Computer.AsksAt("www.example") == every.Dns);
        world.End("home");
        var setup = world.Connect(Home with { Domains = null });
        Check($"only one is asked for every name: {string.Join(" | ", setup.LeftOut)}", world.Computer.AsksAt("www.example") == every.Dns && setup.LeftOut is ["DNS for every name (another VPN connection has a rule for it)"]
            && setup.Tunnel is { DnsServers: [], DnsDomains: [] } && world.Computer.Rules.Count == 1);
        world.End("home");
        setup = world.Connect(Full);
        Check("beside it a full tunnel has its own domains", world.Computer.AsksAt("files.all.example") == Full.Dns && world.Computer.AsksAt("www.example") == every.Dns && world.Problem() == null
            && setup.LeftOut.Contains("DNS for every name (another VPN connection has a rule for it)"));
        world.End("work");
        Check("and is asked for every name when it is alone, by its adapter's servers", world.Computer.AsksAt("www.example") == "" && world.Computer.AdapterDns.Values.Single() == Full.Dns && world.Problem() == null);
        setup = world.Connect(Home with { Domains = null, Search = ["all.example", "com", "home.example"] });
        Check($"nor does a later one get them then: {string.Join(" | ", setup.LeftOut)}", world.Computer.AsksAt("www.example") == "" && world.Computer.AsksAt("www.shop.com") == "" && world.Computer.AsksAt("files.home.example") == Home.Dns
            && setup.LeftOut.Contains("DNS for every name (another VPN connection has a rule for it)") && world.Problem() == null);
        world.End("home");
        world.End("full");
        world.Connect(every with { Search = ["all.example"] });
        world.Connect(Full);
        world.End("work");
        setup = world.Connect(Home with { Domains = ["all.example", "home.example"] });
        Check($"nor those that it names itself: {string.Join(" | ", setup.LeftOut)}", world.Computer.AsksAt("files.all.example") == "" && setup.LeftOut is ["DNS for all.example (another VPN connection has a rule for it)"]);
        world.End("home");
        world.End("full");

        world.Connect(Work);
        setup = world.Connect(Home with { Domains = ["corp.example", "sub.corp.example", "home.example"] });
        Check($"a name that the first one has stays there: {string.Join(" | ", setup.LeftOut)}", world.Problem() == "home: corp.example is asked at \"10.81.0.1\""
            && setup.LeftOut is ["DNS for corp.example (another VPN connection has a rule for it)", "DNS for sub.corp.example (another VPN connection has a rule for it)"]);
    }

    private static void Crashes()
    {
        using var world = new World();
        foreach (var vpn in new[] { Work, Full, Home }) world.Connect(vpn);
        // Of the service, but in no journal. And another program's.
        var (stray, foreign) = (NameResolution.NewRule([".stray.example"], "10.81.0.1"), new NameRuleChange("{other}", [".other.example"], "10.200.0.1"));
        foreach (var rule in new[] { stray, foreign }) world.Computer.Rules[rule.Key] = rule;
        world.Restart();
        Check("at its start the service removes its name rules that no journal has, and no others", world.Computer.Rules.Keys.SequenceEqual([foreign.Key]));
        world.Computer.Rules.Clear();
        Check("after a crash everything of all sessions is undone", world.Computer.Everything == world.Before);

        world.Connect(Work);
        world.Computer.CannotUndo = "10.99.0.0/24";
        try { world.End("work"); }
        catch (RefusedException) { }
        Check("while something is left, nobody connects, on no adapter", world.Try(Home) == "cleanup_failed error 5");
        world.Computer.CannotUndo = null;
        Check("then it goes on", world.Try(Home) == "ok" && world.Problem() == null);
        world.End("home");
        Check("and nothing is left", world.Computer.Everything == world.Before);

        world.Connect(Full);
        world.Connect(Work);
        world.Computer.Current!.RefusesChange = true;
        world.End("work");
        Check("a filter that cannot be changed is made anew", world.Computer.Current is { RefusesChange: false } && world.Problem() == null);
        world.Connect(Work);
        world.Computer.Current!.IsInPlace = false;
        Check("without the filter only the full tunnel ends", world.Up["full"].Connection.Missing() == Reasons.FilterLost && world.Up["work"].Connection.Missing() == null);
        world.End("full");
        Check("and the other goes on", world.Problem() == null);
        world.Computer.RefusesFilter = true;
        Check("without a filter there is no full tunnel", Throws<System.ComponentModel.Win32Exception>(() => world.Finish(world.Begin(Full), Full)) && world.Up.Count == 1);
    }

    /// Every step of up to four sessions in any order, among them such that share a server, have one behind another, have each other's networks, DNS servers and
    /// names, and go on to another server.
    private static void AnyOrder()
    {
        Vpn[] all =
        [
            Work with { Slot = 0 }, Home with { Slot = 0 }, Full with { Slot = 0 },
            new("nested", 0, "10.84.0.2", "10.99.0.7", ["10.97.0.0/16"], "10.84.0.1", ["nested.example"]),
            new("wide", 0, "10.85.0.2", "10.98.3.3", ["10.0.0.0/8"], "10.85.0.1", ["wide.example"]),
            new("same", 0, "10.86.0.2", "192.0.2.10", ["192.0.2.0/24"], "10.86.0.1", ["same.example"]),
            new("host", 0, "10.88.0.2", "192.0.2.40", ["10.97.4.4/32", "10.99.0.7/32"]),
            new("deep", 0, "10.87.0.2", "10.97.4.4", ["10.96.0.0/15"], "10.87.0.1", ["deep.example"]),
            new("past", 0, "10.89.0.2", "192.0.2.50", ["10.95.0.0/16"], "10.89.0.1", ["past.example"], Past: ["203.0.113.0/24", "10.97.0.0/17", "10.81.0.0/25", "192.0.2.30/32", "10.99.0.7/32"]),
            new("around", 0, "10.90.0.2", "192.0.2.60", ["10.94.0.0/16"], "10.90.0.1", ["around.example"], Past: ["10.98.0.0/15", "10.94.7.0/24", "192.0.2.0/24"]),
            new("byway", 0, "10.76.0.2", "192.0.2.75", [], Past: ["10.99.0.7/32"]),
            new("lure", 0, "10.91.0.2", "192.0.2.70", ["10.98.0.0/24"]),
            new("leans", 0, "10.92.0.2", "192.0.2.71", ["10.84.0.0/16"], "10.84.0.53", ["leans.example"]),
            new("outside", 0, "10.77.0.2", "192.0.2.72", [], "192.0.2.53", ["outside.example"]),
            new("every", 0, "10.93.0.2", "192.0.2.73", [], "10.93.0.1", Search: ["all.example"]),
            new("each", 0, "10.79.0.2", "192.0.2.74", [], "10.79.0.1", Search: ["all.example", "each.example"]),
            new("target", 0, "10.78.0.2", "10.98.0.53", []),
            new("connect", 5, "10.74.0.2", "192.0.2.90", ["10.73.0.0/16"], "10.73.0.53", ["connect.example"], Past: ["10.73.9.0/24", "203.0.113.0/24"], IsConnect: true),
            new("connect-all", 5, "10.72.0.2", "192.0.2.91", [], "10.72.0.1", ["all.example", "connect.example"], IsFull: true, IsConnect: true),
            new("connect-in", 5, "10.71.0.2", "10.99.0.7", ["10.98.0.0/15", "10.71.0.0/16"], "10.98.0.53", ["home.example"], IsConnect: true)
        ];
        // Of nobody, behind a tunnel, or another one's.
        string[] servers = ["192.0.2.80", "10.99.0.8", "10.98.3.4", "192.0.2.20", "10.84.0.53"];
        string[][] together = [["home", "lure", "full"], ["every", "each", "full"], ["home", "target", "full"], ["byway", "nested", "work"], ["nested", "leans", "wide"], ["connect", "past", "full"], ["connect-all", "nested", "work"], ["connect-in", "work", "home"]];
        var random = new Random(455);
        var (problems, steps, most) = (new List<string>(), 0, 0);
        for (var round = 0; round < 1500 && problems.Count == 0; round++)
        {
            using var world = new World();
            var story = new List<string>();
            // Few of them, so that the same ones meet again: any, or such as get in each other's way, and one more.
            var some = round % 2 == 0 ? random.GetItems(all, 6)
                : [.. all.Where(vpn => together[round / 2 % together.Length].Contains(vpn.Name)), all[random.Next(all.Length)]];
            var pending = new Dictionary<string, (Connections.Connection Connection, Vpn Vpn)>();
            for (var step = 0; step < 24; step++, steps++)
            {
                var vpn = some[random.Next(some.Length)];
                if (world.Up.ContainsKey(vpn.Name))
                {
                    story.Add($"-{vpn.Name}");
                    world.End(vpn.Name);
                }
                else if (pending.TryGetValue(vpn.Name, out var trying) && random.Next(3) == 0)
                {
                    // Known at once, or only when it is connected.
                    var (now, isLate) = (trying.Vpn with { Server = servers[random.Next(servers.Length)] }, random.Next(3) == 0);
                    story.Add($"{(isLate ? "~" : ">")}{vpn.Name}:{now.Server}");
                    pending[vpn.Name] = (trying.Connection, now);
                    if (!isLate) world.UseServer(trying.Connection, now);
                }
                else if (pending.Remove(vpn.Name, out var begun))
                {
                    var isStopped = random.Next(4) == 0;
                    story.Add($"{(isStopped ? "x" : "+")}{vpn.Name}");
                    try
                    {
                        if (isStopped) world.End(begun.Connection);
                        else world.Finish(begun.Connection, begun.Vpn);
                    }
                    catch (RefusedException e)
                    {
                        story.Add($"({e.Reply.Code} {e.Reply.Detail})");
                        world.End(begun.Connection);
                    }
                }
                else if (world.Up.Count + pending.Count < 4
                    && (vpn.IsConnect ? [5] : Enumerable.Range(1, 4)).FirstOrDefault(slot => world.Up.Values.Concat(pending.Values).All(other => other.Vpn.Slot != slot)) is > 0 and var free)
                {
                    story.Add($"?{vpn.Name}");
                    pending[vpn.Name] = (world.Begin(vpn with { Slot = free }), vpn with { Slot = free });
                }
                most = Math.Max(most, world.Up.Count);
                if (world.Problem() is { } problem)
                {
                    problems.Add($"{string.Join(' ', story)}: {problem}");
                    break;
                }
            }
            if (random.Next(2) == 0) world.Restart();
            else
            {
                foreach (var (connection, _) in pending.Values) world.End(connection);
                foreach (var name in world.Up.Keys.ToArray()) world.End(name);
            }
            if (world.Computer.Everything != world.Before) problems.Add($"{string.Join(' ', story)}: something is left:\n{world.Computer.Everything}");
        }
        Check($"in any order each has what it needs, and nothing is left: {steps} steps, up to {most} at once{string.Concat(problems.Select(problem => $"\n    {problem}"))}", problems.Count == 0 && most == 4);
    }

    private static void Lines()
    {
        const string time = "2026-12-24 21:33:43 ";
        static string Server(string line) => $"{OpenVpnLines.ServerIn(line)}";
        Check("the server is known before it answers", Server(time + "TCP/UDP: Preserving recently used remote address: [AF_INET]192.0.2.10:1194") == "192.0.2.10:1194"
            && Server(time + "Attempting to establish TCP connection with [AF_INET]192.0.2.10:443") == "192.0.2.10:443"
            && Server(time + "TCPv4_CLIENT link remote: [AF_INET]192.0.2.10:443") == "192.0.2.10:443" && Server(time + "UDPv6 link remote: [AF_INET6]2001:db8::9:1194") == "[2001:db8::9]:1194");
        Check("not from other words", new[]
        {
            "UDPv4 link remote: [AF_INET]192.0.2.10:1194", time + "UDPv4 link local: (not bound)", time + "UDPv4 link remote: [AF_INET]192.0.2.10:1194 and more", time + "UDPv4 link remote: [AF_INET]192.0.2.10:0",
            time + "UDPv4 link remote: [AF_INET]192.0.2.10:99999", time + "UDPv4 link remote: [AF_INET]10:1194", time + "PUSH: Received control message: 'x " + time + "UDPv4 link remote: [AF_INET]192.0.2.10:1194",
            time + "UDPv4 link remote: [undef]"
        }.All(line => Server(line) == ""));
        Check("when the adapter is taken", OpenVpnLines.HasOpened(time + "ovpn-dco device [PassTunnel 2] opened") && !OpenVpnLines.HasOpened(time + "'ovpn-dco device [PassTunnel 2] opened"));

        using var world = new World();
        using var never = new ManualResetEvent(false);
        using var stop = new ManualResetEvent(true);
        var first = world.Connections.WaitForDriver(never);
        world.Connections.WaitForDriver(stop).Dispose();
        var second = Task.Run(() => world.Connections.WaitForDriver(never));
        Check("only one at a time tries the driver, and one that was stopped lets nobody else in", !second.Wait(200));
        first.Dispose();
        first.Dispose();
        Check("then the next, once", second.Wait(5000) && !Task.Run(() => world.Connections.WaitForDriver(never)).Wait(200));
    }

    /// Whatever the servers say, `status` is answered.
    private static void Sizes()
    {
        var routes = Enumerable.Repeat("255.255.255.255/32", RoutePolicy.MaxRoutes + 1).ToArray();
        // The first is six bytes long in JSON.
        foreach (var letter in new[] { '<', 'x' })
        {
            var words = Enumerable.Repeat($"route {new string(letter, 200)} (another VPN connection has a rule for it)", 21).ToArray();
            var domains = Enumerable.Repeat(new string('d', 253), 32).ToArray();
            var one = new Reply("connected", new string(letter, 8192), true, words, new("255.255.255.255", routes, Enumerable.Repeat("255.255.255.255", 8).ToArray(), domains), Reasons.OpenVpnNotStarted,
                ProfileId: new string('a', 64), Since: DateTimeOffset.UtcNow, ConnectMilliseconds: long.MaxValue, SessionId: new string('a', 32));
            var ends = Enumerable.Range(0, SessionManager.MaxEnds).Select(i => new SessionEnd($"{i}".PadLeft(64, 'a'), DateTimeOffset.UtcNow, "sign_in_unavailable", Reasons.OpenVpnNotStarted, long.MaxValue, true, new string(letter, 8192), new string('a', 32))).ToArray();
            var full = one with { LastEnd = ends[0] with { Detail = null }, Sessions = [one, one, one, one], Ends = ends };
            var cut = SessionManager.Fit(full);
            var size = Frame.ToJson(cut).Length;
            Check($"the longest status fits into a message: {Frame.ToJson(full).Length} become {size}", size <= Frame.MaxBytes && cut.Sessions!.Length == 4 && cut.Sessions.All(session => session.Tunnel!.Routes.Length == routes.Length)
                && cut.Ends!.Length == ends.Length && cut.LastEnd != null);
            var ended = SessionManager.Fit(new Reply("disconnected", Sessions: [], Ends: ends));
            Check($"also without a session: {Frame.ToJson(ended).Length}", Frame.Fits(ended) && ended.Ends!.Length == ends.Length);
        }
        var small = new Reply("connected", "x", LeftOut: ["a", "b"], Sessions: [new("connected", "x", LeftOut: ["a", "b"])], Ends: [new("a", default, "disconnected", Detail: "why")]);
        Check("and one that is not too long stays as it is", ReferenceEquals(SessionManager.Fit(small), small));
    }

    private static void NamesBesideAll()
    {
        // It is asked for every name, and names some itself.
        foreach (var all in new[] { Full with { Domains = ["corp.example", "corp"] }, Full with { Domains = ["corp.example", "corp"], IsFull = false, Search = [] }, Full with { Domains = null, Search = ["corp.example", "corp", "org"] } })
        {
            using var world = new World();
            var isSplit = !all.IsFull;
            world.Connect(isSplit ? all with { Domains = null, Search = ["corp.example", "corp"] } : all);
            var setup = world.Connect(Home with { Domains = ["corp.example", "sub.corp.example", "example", "com", "org", "lan", "corp", "home.example"] });
            Check($"beside one that has every name, its own stay with it and a part of the internet is nobody's: {string.Join(" | ", setup.LeftOut)}",
                new[] { "files.corp.example", "corp.example", "a.sub.corp.example", "printer.corp", "www.shop.com", "www.shop.org", "www.example" }.All(name => world.Computer.AsksAt(name) == all.Dns)
                && new[] { "files.home.example", "printer.lan" }.All(name => world.Computer.AsksAt(name) == Home.Dns) && setup.Tunnel.DnsDomains.Order().SequenceEqual(["home.example", "lan"]) && setup.LeftOut.Length == 6);
        }
        using var around = new World();
        around.Connect(Full with { Domains = ["corp.acme.example"] });
        around.Connect(Home with { Domains = ["acme.example"] });
        Check("a wider name leaves out what is its own", around.Computer.AsksAt("files.corp.acme.example") == Full.Dns && around.Computer.AsksAt("www.acme.example") == Home.Dns);
        using var late = new World();
        late.Connect(Home with { Domains = ["com", "home.example", "lan"] });
        var second = late.Connect(Full);
        Check($"one that has every name says which part of the internet it does not get: {string.Join(" | ", second.LeftOut)}", second.LeftOut is ["DNS for com (another VPN connection has a rule for it)"]);
        using var split = new World();
        split.Connect(Work);
        Check("beside one with only its own names a part of the internet is allowed", split.Connect(Home with { Domains = ["com"] }).LeftOut is [] && split.Computer.AsksAt("www.shop.com") == Home.Dns);
    }
}
