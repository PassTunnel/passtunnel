using System.Net;
using System.Net.Sockets;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Windows, as far as sessions share it, so that the checks can use something else.
internal interface IWindowsNetwork : INetwork
{
    /// The IPv4 routes of all adapters.
    List<Route> Routes();

    /// The route Windows would use now, or would use without the routes of some adapters. Null when there is none.
    Route? WayTo(IPAddress address, IReadOnlySet<ulong>? without = null);

    /// The default route Windows would use without the routes of some adapters. Null when there is none.
    Route? Uplink(IReadOnlySet<ulong> without);
    void SetMtu(ulong adapter, int mtu);
    IFilter OpenFilter(FilterRule[] rules);
}

/// The filters of the service. They are gone when it is disposed.
internal interface IFilter : IDisposable
{
    /// All or nothing, with no moment in between.
    void Replace(FilterRule[] rules);
    bool IsInPlace { get; }
}

/// What a session that comes up has to know of another one of the same user.
/// <param name="Way">How Windows gets to `Server` now.</param>
/// <param name="Names">As in `TunnelSetup`.</param>
/// <param name="Ways">The routes to VPN servers that it has made past its tunnel.</param>
/// <param name="PastTunnel">The other ones past it, which its server has asked for.</param>
internal sealed record Neighbour(
    string? ProfileId, ulong Adapter, TunnelAddress? Address = null, IPAddress? Server = null, Route? Way = null, bool IsFull = false,
    IPAddress[]? DnsServers = null, string[]? Names = null, Route[]? Ways = null, Route[]? PastTunnel = null)
{
    public IPAddress[] DnsServers { get; } = DnsServers ?? [];
    public string[] Names { get; } = Names ?? [];
    public Route[] Ways { get; } = Ways ?? [];
    public Route[] PastTunnel { get; } = PastTunnel ?? [];

    /// On whatever adapter.
    public bool Has(Route route) => route.Adapter == Adapter || Ways.Contains(route) || PastTunnel.Contains(route);
}

/// What the sessions do to Windows' network. They run side by side, but each step in which one looks at the network, decides and changes it is done
/// before the next one begins, and so is all of its cleanup. The end of one leaves the others what they need, also where they shared it.
internal sealed class Connections
{
    private readonly object gate = new();
    private readonly IWindowsNetwork windows;
    private readonly NameResolution names;

    /// The oldest first.
    private readonly List<Connection> all = [];
    private IFilter? filter;
    private FilterShare[] filtered = [];

    public Slot[] Slots { get; }

    /// <param name="makeSlots">Gets the network that their journals have to use.</param>
    public Connections(IWindowsNetwork windows, NameResolution names, Func<INetwork, Slot[]> makeSlots)
    {
        (this.windows, this.names) = (windows, names);
        Slots = makeSlots(new SharedRoutes(windows));
    }

    /// At the start of the service: what a crash has left, of every session.
    public void UndoAll()
    {
        lock (gate)
        {
            try { UndoRest(); }
            catch (Exception e) { Log.Write(e.Message); }
            try { names.RemoveStrays([.. Slots.SelectMany(slot => slot.Journal.NameRules())]); }
            catch (Exception e) { Log.Write(e.Message); }
        }
    }

    /// Before anything else of a session, so that nothing of an earlier one is in its way.
    /// <exception cref="RefusedException">`cleanup_failed`: it cannot be removed now either.</exception>
    public Connection Begin(Slot slot, string? profileId)
    {
        lock (gate)
        {
            UndoRest();
            var connection = new Connection(this, slot, profileId);
            all.Add(connection);
            return connection;
        }
    }

    /// Of sessions that are over.
    private void UndoRest()
    {
        RefusedException? problem = null;
        foreach (var slot in Slots.Where(slot => all.All(connection => connection.Slot != slot)))
        {
            try { slot.Journal.Undo(); }
            catch (RefusedException e) { problem ??= e; }
        }
        if (problem != null) throw problem;
    }

    /// To look at the driver and to start openvpn.exe on it. Both open the driver's name for a moment, which is the adapter that got it, and the driver lets one
    /// program at a time in there: another session's openvpn.exe that wants to open just that adapter would end.
    /// <returns>To dispose when that is over, any number of times.</returns>
    public IDisposable WaitForDriver(WaitHandle stop) => new Turn(driver, WaitHandle.WaitAny([stop, driver], TimeSpan.FromSeconds(20)) == 1);

    private readonly Semaphore driver = new(1, 1);

    /// <param name="isOurs">Not when the other one takes too long. Then it is better to try than to give up.</param>
    private sealed class Turn(Semaphore of, bool isOurs) : IDisposable
    {
        private int isOver = isOurs ? 0 : 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref isOver, 1) == 0) of.Release();
        }
    }

    /// Two sessions can need the very same route: that to a VPN server they share, past both of them. It stays until the last of them ends.
    private sealed class SharedRoutes(INetwork network) : INetwork
    {
        private readonly Dictionary<RouteChange, int> users = [];

        public bool Apply(Change change)
        {
            if (change is RouteChange route && users.TryGetValue(route, out var count))
            {
                users[route] = count + 1;
                return true;
            }
            if (!network.Apply(change)) return false;
            if (change is RouteChange added) users[added] = 1;
            return true;
        }

        public void Undo(Change change)
        {
            if (change is RouteChange route && users.TryGetValue(route, out var count) && count > 1)
            {
                users[route] = count - 1;
                return;
            }
            network.Undo(change);
            if (change is RouteChange removed) users.Remove(removed);
        }
    }

    /// For all sessions at once: a filter that blocks something for one would block it for the others too.
    private void UpdateFilter()
    {
        FilterShare[] shares = [.. all.Select(connection => connection.Share).OfType<FilterShare>()];
        var rules = TunnelFilter.Rules(shares);
        if (rules.Length == 0)
        {
            filter?.Dispose();
            (filter, filtered) = (null, []);
            return;
        }
        // Windows' filter service was restarted.
        if (filter is { IsInPlace: false })
        {
            filter.Dispose();
            filter = null;
        }
        if (filter == null) filter = windows.OpenFilter(rules);
        else if (!filtered.SequenceEqual(shares)) filter.Replace(rules);
        filtered = shares;
    }

    /// Of one session, from before it touches the network until nothing of it is left.
    internal sealed class Connection(Connections owner, Slot slot, string? profileId)
    {
        private TunnelAdapter? adapter;
        private TunnelAddress? address;
        private IPEndPoint? server;
        private TunnelSetup? setup;
        private int? udpPort;

        /// What it has set besides the address. Not the list in `setup`: a way to a server can change.
        private readonly List<Change> changes = [];

        /// Those of them that lead to a VPN server past its tunnel.
        private readonly HashSet<RouteChange> ways = [];
        private bool isOver;

        public Slot Slot => slot;

        public FilterShare? Share => adapter == null ? null : new(adapter.Luid, server, setup is { IsFull: true }, setup is { BlocksIpv6: true }, slot.Program, udpPort);

        public void Use(TunnelAdapter own)
        {
            lock (owner.gate) adapter = own;
        }

        /// As soon as it is known where the program connects to. From then on no other session gets in the way, neither with a route nor with the filter.
        public void UseServer(IPEndPoint endpoint)
        {
            lock (owner.gate)
            {
                if (isOver || address != null || endpoint.Equals(server)) return;
                SetServer(endpoint);
                // At worst this session does not come up.
                try { owner.UpdateFilter(); }
                catch (Exception e) { Log.Write($"the filter does not let {endpoint} through: {e.Message}"); }
            }
        }

        /// The others have a way past their tunnels to the one it had before. Nobody needs that any more.
        private void SetServer(IPEndPoint? now)
        {
            if (now == null) return;
            server = now;
            foreach (var other in owner.all) other.CorrectWays();
        }

        /// <exception cref="RefusedException">It is not one that this computer can have now.</exception>
        public void TakeAddress(TunnelAddress assigned, int mtu, IPEndPoint? reported)
        {
            lock (owner.gate)
            {
                SetServer(reported);
                var neighbours = Neighbours();
                var routes = owner.windows.Routes().Where(route => route.Adapter != adapter!.Luid)
                    .ToLookup(route => neighbours.Any(neighbour => neighbour.Has(route)));
                AddressPolicy.Check(assigned, routes[false].Select(route => route.Prefix), server?.Address);
                AddressPolicy.CheckBeside(assigned, neighbours, [.. routes[true]]);
                owner.windows.SetMtu(adapter!.Luid, mtu);
                slot.Journal.Make(new AddressChange(adapter.Luid, assigned.Address.ToString(), assigned.PrefixLength));
                address = assigned;
            }
        }

        /// The routes, the filter and DNS. The filter comes first, so that nothing can get around the tunnel while the rest is set.
        public TunnelSetup Apply(CheckedConfig config, ReportedRoutes reported, string[] pushed) =>
            Apply(reported, (others, toServer, neighbours) => TunnelSetup.Make(address!, adapter!, config, reported, pushed, others, toServer, owner.names, neighbours));

        /// The same for AnyConnect.
        public TunnelSetup Apply(ConnectSettings settings)
        {
            var reported = settings.RoutesFor(server!);
            udpPort = settings.UdpPort;
            return Apply(reported, (others, toServer, neighbours) => TunnelSetup.Make(
                address!, adapter!, reported with { Uplink = owner.windows.Uplink(neighbours.Select(other => other.Adapter).Append(adapter!.Luid).ToHashSet()) }, settings.ReadDns, [],
                others, toServer, owner.names, neighbours));
        }

        private TunnelSetup Apply(ReportedRoutes reported, Func<List<Route>, Route?, Neighbour[], TunnelSetup> make)
        {
            lock (owner.gate)
            {
                SetServer(reported.Server);
                var others = owner.windows.Routes().Where(route => route.Adapter != adapter!.Luid).ToList();
                setup = make(others, WayTo(reported.Server?.Address), Neighbours());
                owner.UpdateFilter();
                changes.AddRange(setup.Changes);
                ways.UnionWith(setup.Ways);
                slot.Journal.Make(setup.Changes);
                return setup;
            }
        }

        public void SetMtu(int mtu)
        {
            lock (owner.gate) owner.windows.SetMtu(adapter!.Luid, mtu);
        }

        /// What is no longer as the session has set it, or null.
        public string? Missing()
        {
            lock (owner.gate)
            {
                if (setup is { IsFull: true } or { BlocksIpv6: true } && owner.filter is not { IsInPlace: true }) return Reasons.FilterLost;
                var routes = owner.windows.Routes().ToHashSet();
                if (!changes.OfType<RouteChange>().All(change => routes.Contains(change.ToRoute()))) return Reasons.RouteLost;
                return changes.OfType<NameRuleChange>().All(owner.names.HasRule) ? null : Reasons.DnsLost;
            }
        }

        /// Everything it has set, in the reverse order. The filter after everything else: until then, nothing gets around the tunnel.
        /// <exception cref="RefusedException">`cleanup_failed`: something is left. The next session tries again.</exception>
        public void End()
        {
            lock (owner.gate)
            {
                if (isOver) return;
                isOver = true;
                try { slot.Journal.Undo(); }
                finally
                {
                    owner.all.Remove(this);
                    if (adapter != null) foreach (var other in owner.all) other.CorrectWays(adapter.Luid);
                    owner.LetGoOfFilter();
                }
            }
        }

        /// After the end of another session, or when one goes on to another server. The way to its server goes. One that led through its tunnel leads there as if that
        /// had never been. Without a way there is nothing to do: then the session of that server ends by itself.
        private void CorrectWays(ulong? gone = null)
        {
            foreach (var route in ways.ToArray())
            {
                var to = route.ToRoute().Prefix.BaseAddress;
                var isNeeded = owner.all.Any(other => to.Equals(other.server?.Address));
                if (isNeeded && route.Adapter != gone) continue;
                try
                {
                    ways.Remove(route);
                    changes.Remove(route);
                    slot.Journal.Undo(route);
                    if (!isNeeded) continue;
                    // Those that have a way to it have a network with it in it, too, and that is no way there.
                    var without = owner.all.Where(other => other.adapter != null && (other == this || other.ways.Any(way => way.Prefix == route.Prefix)))
                        .Select(other => other.adapter!.Luid).Append(route.Adapter).ToHashSet();
                    if (owner.windows.WayTo(to, without) is not { } found) continue;
                    var now = RouteChange.From(new Route(found.Adapter, new IPNetwork(to, 32), found.NextHop));
                    // Somebody else has made it.
                    if (found.Prefix.PrefixLength == 32 && !owner.all.Any(other => other.changes.Contains(now))) continue;
                    changes.Add(now);
                    ways.Add(now);
                    slot.Journal.Make(now);
                    Log.Write($"the way to {to} led through a tunnel that is gone, and now is {now}");
                }
                // `Missing` notices what is not there.
                catch (Exception e) { Log.Write($"the way to a server: {e.Message}"); }
            }
        }

        private Neighbour[] Neighbours() => [.. owner.all.Where(other => other != this && other.adapter != null).Select(other => other.AsNeighbour())];

        private Neighbour AsNeighbour() => new(
            profileId, adapter!.Luid, address, server?.Address, WayTo(server?.Address), setup is { IsFull: true },
            [.. (setup?.Tunnel.DnsServers ?? []).Select(IPAddress.Parse)], setup?.Names,
            [.. ways.Select(route => route.ToRoute())], [.. changes.OfType<RouteChange>().Where(route => route.Adapter != adapter.Luid && !ways.Contains(route)).Select(route => route.ToRoute())]);

        private Route? WayTo(IPAddress? to) => to is { AddressFamily: AddressFamily.InterNetwork } ? owner.windows.WayTo(to) : null;
    }

    /// The others keep theirs. If that cannot be changed, a new one takes its place, and without one the sessions that need it end by themselves.
    private void LetGoOfFilter()
    {
        try { UpdateFilter(); }
        catch (Exception e)
        {
            Log.Write($"the filter cannot be changed: {e.Message}");
            filter?.Dispose();
            (filter, filtered) = (null, []);
            try { UpdateFilter(); }
            catch (Exception again) { Log.Write($"nor made anew: {again.Message}"); }
        }
    }
}
