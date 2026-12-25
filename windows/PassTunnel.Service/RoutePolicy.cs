using System.Buffers.Binary;
using System.Net;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

internal static class Ipv4
{
    /// Four decimal numbers and nothing else, where .NET also reads "10" and "0x7f.1".
    public static IPAddress? Parse(string? text) =>
        IPAddress.TryParse(text, out var address) && address.ToString() == text && !text.Contains(':') ? address : null;

    public static uint Bits(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    public static IPAddress FromBits(uint bits)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, bits);
        return new IPAddress(bytes);
    }

    public static bool IsInside(this IPNetwork inner, IPNetwork outer) =>
        outer.PrefixLength <= inner.PrefixLength && outer.Contains(inner.BaseAddress);

    public static readonly IPNetwork[] Reserved =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("224.0.0.0/3")
    ];

    /// Addresses that never leave the machine or its own network.
    public static bool IsReserved(IPNetwork network) => Reserved.Any(reserved => network.IsInside(reserved));

    /// Those that mean something else in each network or nothing at all, from IANA's registry of special-purpose addresses.
    private static readonly IPNetwork[] NotPublic =
    [
        .. Reserved, IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"), IPNetwork.Parse("203.0.113.0/24")
    ];

    /// How many public addresses are in these networks, each counted once.
    public static long PublicAddresses(IEnumerable<IPNetwork> networks) => Count(networks.Concat(NotPublic)) - Count(NotPublic);

    private static long Count(IEnumerable<IPNetwork> networks)
    {
        var (count, end) = (0L, 0L);
        // Two networks have nothing in common, or one is inside the other.
        foreach (var network in networks.OrderBy(network => Bits(network.BaseAddress)).ThenBy(network => network.PrefixLength))
        {
            if (Bits(network.BaseAddress) < end) continue;
            var size = 1L << 32 - network.PrefixLength;
            (count, end) = (count + size, Bits(network.BaseAddress) + size);
        }
        return count;
    }

    public static bool Overlaps(this IPNetwork one, IPNetwork other) => one.IsInside(other) || other.IsInside(one);
}

/// A route of Windows. `NextHop` is 0.0.0.0 for a network the adapter is in itself.
internal sealed record Route(ulong Adapter, IPNetwork Prefix, IPAddress NextHop)
{
    public bool IsOnLink => NextHop.Equals(IPAddress.Any);
}

/// What OpenVPN reports about routes, from the server and the profile alike, as text.
internal sealed record ReportedRoutes(
    IPEndPoint? Server, IPAddress? VpnGateway, IPAddress? NetGateway, int RedirectIpv4, bool RedirectIpv6,
    (string? Network, string? Netmask, string? Gateway)[] Routes, string[] Ipv6Routes)
{
    /// As a gateway of `Routes` when there is no address to go by: into the tunnel, or past it.
    public const string IntoTunnel = "vpn_gateway", PastTunnel = "net_gateway";

    /// The tunnel has no gateway, so its routes have no next hop. Those of `Routes` say `IntoTunnel` or `PastTunnel`.
    public bool HasNoGateway { get; init; }

    /// Then this is the way past it: the default route that Windows would use without the user's connections.
    public Route? Uplink { get; init; }
}

/// What to add. `Ways` are those of `Routes` that lead to VPN servers past the tunnel. `IsFull`: all IPv4 traffic goes into the tunnel. `NotNeeded` are the routes that nobody misses, for the log alone.
/// `Lost` are networks that belong into the tunnel, but go past it, at least in part, because of a route of another connection.
internal sealed record RoutePlan(Route[] Routes, Route[] Ways, bool IsFull, bool BlocksIpv6, string[] LeftOut, string[] NotNeeded, IPNetwork[] Lost);

/// The rules for routes. As on the Mac, networks this computer is in stay local, and one route that cannot be used does not end
/// the session: it is left out, and the reply says so. What would leave the VPN half-way ends it: the route to the server
/// and those for all traffic.
internal static class RoutePolicy
{
    /// As many as the Mac takes from FortiGate, AnyConnect and GlobalProtect.
    public const int MaxRoutes = 1024;

    private static readonly IPNetwork[] Halves = [IPNetwork.Parse("0.0.0.0/1"), IPNetwork.Parse("128.0.0.0/1")];

    /// `others` are the routes of all other adapters, `toServer` the way Windows takes to the VPN server now, and `neighbours` the user's other connections.
    ///
    /// What a connection has, it keeps when another one comes: its networks, the way to its server and to its DNS servers. But of two networks of which one is
    /// inside the other, the narrower one is the exception to the wider one, as for Windows, whichever came first. So one that carries all traffic keeps what no
    /// other one has.
    ///
    /// A server can have routes past its tunnel too (`net_gateway`). Windows would take what they name out of every tunnel. So beside others only those are made that
    /// take nothing from them. And where one is already, nothing is made that it would take something from.
    public static RoutePlan Plan(
        TunnelAddress tunnel, ulong adapter, ReportedRoutes reported, IReadOnlyCollection<Route> others, Route? toServer, IReadOnlyCollection<Neighbour>? neighbours = null)
    {
        neighbours ??= [];
        // As a default route, the two halves of a full tunnel are there to be narrowed.
        others = [.. others.Where(route => !(route.Prefix.PrefixLength == 1 && neighbours.Any(other => other.IsFull && other.Adapter == route.Adapter)))];
        // Those of AnyConnect were counted when the program named them (`ConnectEvent`). What the service adds to them is no reason to refuse them.
        if (!reported.HasNoGateway && reported.Routes.Length > MaxRoutes) throw new RefusedException("route_not_allowed", $"more than {MaxRoutes} routes");
        if (reported.RedirectIpv4 > 1) throw new RefusedException("route_not_allowed", "block-local is not supported");

        // Also the driver's peer: anything else could not be reached through the tunnel.
        var gateway = reported.HasNoGateway ? IPAddress.Any : reported.VpnGateway is { } peer && tunnel.Network.Contains(peer) && !peer.Equals(tunnel.Address) ? peer : null;
        var networks = reported.Routes.Select(route => Network(route.Network, route.Netmask)).ToArray();
        bool GoesToGateway(string? to) => reported.HasNoGateway ? to == ReportedRoutes.IntoTunnel : gateway != null && gateway.Equals(Ipv4.Parse(to));
        IPNetwork[] into = [.. networks.Where((network, i) => network != null && GoesToGateway(reported.Routes[i].Gateway)).Select(network => network!.Value)];
        // What the server means counts here, before anything is left out: otherwise a route less would make a full tunnel a split one.
        var isFull = reported.RedirectIpv4 == 1 || Covers(
            [.. into, .. Ipv4.Reserved],
            IPNetwork.Parse("0.0.0.0/0"));
        if (isFull)
        {
            if (gateway == null) throw new RefusedException("route_not_allowed", "the server names no gateway in the tunnel's network");
            if (neighbours.FirstOrDefault(other => other.IsFull || PastTunnel(other).Any() || IsTooMuch(others.Where(route => route.Adapter == other.Adapter))) is { } full)
                throw new RefusedException(ConnectCodes.FullTunnel, full.ProfileId);
            // A network of another adapter stays there. But one that has a large part of the internet, or all in parts, is a full tunnel too.
            var ofOthers = others.Where(other => other.Prefix.PrefixLength > 0 && !Ipv4.IsReserved(other.Prefix)).ToArray();
            // How much a neighbour may have is decided above.
            foreach (var wide in ofOthers.Where(other => other.Prefix.PrefixLength < 8 && !IsNeighbours(other)))
                throw new RefusedException("route_conflict", $"another adapter has the route {wide.Prefix}");
            if (Covers([.. ofOthers.Select(other => other.Prefix), .. Ipv4.Reserved], IPNetwork.Parse("0.0.0.0/0")))
                throw new RefusedException("route_conflict", "another adapter has routes for all traffic");
        }

        bool IsNeighbours(Route route) => neighbours.Any(other => other.Adapter == route.Adapter);
        // Not one to this connection's own server: that has to be reached past the tunnel anyway, as long as there is one. The server of a third connection
        // is no excuse. The route would still be there when that one is over.
        IEnumerable<Route> PastTunnel(Neighbour other) => other.PastTunnel.Where(route =>
            !(route.Prefix.PrefixLength == 32 && route.Prefix.BaseAddress.Equals(reported.Server?.Address)));

        var routes = new List<Route>();
        var lost = new List<IPNetwork>();
        var (leftOut, notNeeded) = (new List<string>(), new List<string>());
        foreach (var (route, parsed) in reported.Routes.Zip(networks))
        {
            if (parsed is not { } network)
            {
                leftOut.Add($"route {OpenVpnControl.Clean($"{route.Network} {route.Netmask}")} (not a network)");
                continue;
            }
            var isThroughTunnel = GoesToGateway(route.Gateway);
            var isPastTunnel = !isThroughTunnel && (reported.HasNoGateway || reported.NetGateway is { } next && next.Equals(Ipv4.Parse(route.Gateway)));
            var uplink = !isPastTunnel ? null
                // The way to the server is what Windows itself has just said. It can be another one than the default route, if the server is in a network that this computer has a route to.
                : reported.HasNoGateway ? toServer is { Prefix.PrefixLength: 0 } ? toServer : reported.Uplink
                : others.FirstOrDefault(other => other.Prefix.PrefixLength == 0 && other.NextHop.Equals(reported.NetGateway));
            // Windows never gets a default route from here: a full tunnel is the two halves, added below.
            if (isFull && isThroughTunnel && network.PrefixLength <= 1) { }
            else if (isThroughTunnel && network.IsInside(tunnel.Network)) { /* Comes with the address. */ }
            // It must not go into the tunnel, and the way to it is seen to below.
            // Nor does what another adapter has, with a next hop or without: no route of the tunnel is in there. What a split tunnel does not have needs no way past it either: such a route could only
            // take the network from somebody else's VPN.
            else if (reported.HasNoGateway && isPastTunnel && (Ipv4.IsReserved(network) || !isFull && !into.Any(wider => network.IsInside(wider)) || others.Any(other => other.Prefix.PrefixLength > 0 && !IsNeighbours(other) && network.IsInside(other.Prefix))))
                notNeeded.Add($"route {network} (past the tunnel anyway)");
            else if (network.PrefixLength == 32 && network.BaseAddress.Equals(reported.Server?.Address)) notNeeded.Add($"route {network} (the VPN server itself)");
            else if (WhyNot(network) is { } reason) leftOut.Add($"route {network} ({reason})");
            else if (routes.All(added => added.Prefix != network))
                routes.Add(isThroughTunnel ? new Route(adapter, network, gateway!) : new Route(uplink!.Adapter, network, uplink.NextHop));

            string? WhyNot(IPNetwork network)
            {
                if (isPastTunnel)
                {
                    // Whatever gateway OpenVPN has found: with a full tunnel that can be the tunnel's.
                    if (neighbours.Any(other => other.IsFull)) return "past the tunnel of another VPN connection, which has all traffic";
                    if (others.FirstOrDefault(other => IsNeighbours(other) && !Ipv4.IsReserved(other.Prefix) && other.Prefix.Overlaps(network)) is { } touched)
                        return $"past the tunnel of another VPN connection, which has {touched.Prefix}";
                    if (neighbours.SelectMany(other => other.DnsServers).FirstOrDefault(network.Contains) is { } server) return $"past the tunnel of another VPN connection, which has the DNS server {server}";
                }
                else if (isThroughTunnel && neighbours.SelectMany(PastTunnel).FirstOrDefault(other => other.Prefix.Overlaps(network)) is { } past)
                {
                    lost.Add(network);
                    return $"another VPN connection has the route {past.Prefix} past its tunnel";
                }
                if (!isThroughTunnel && uplink == null) return "unknown gateway";
                if (network.PrefixLength == 0 || isFull && network.PrefixLength == 1 || Ipv4.IsReserved(network)) return "not allowed";
                // A wider route is fine: the more specific one of the other adapter wins. A default route is there to be narrowed.
                var around = others.Where(other => other.Prefix.PrefixLength > 0 && network.IsInside(other.Prefix)).ToArray();
                // Those of a neighbour with AnyConnect have no next hop either. Only the network of its address is one that this computer is in.
                if (around.Any(other => other.IsOnLink && !neighbours.Any(owner => owner.Adapter == other.Adapter && owner.Address?.Network != other.Prefix))) return "this computer is in that network";
                if (around.FirstOrDefault(other => !IsNeighbours(other) || other.Prefix == network) is { } has) return $"another {(IsNeighbours(has) ? "VPN connection" : "adapter")} has the route {has.Prefix}";
                if (network.PrefixLength == 32 && neighbours.Any(other => network.BaseAddress.Equals(other.Server))) return "the server of another VPN connection";
                // It is reached in another way now, and would be asked through this tunnel.
                return neighbours.SelectMany(other => other.DnsServers).FirstOrDefault(server => network.Contains(server) && !others.Any(other => other.Prefix.Contains(server) && other.Prefix.PrefixLength > network.PrefixLength)) is { } dns
                    ? $"the DNS server {dns} of another VPN connection is in it" : null;
            }
        }

        // What it does get counts here, as it does when the full tunnel is the second.
        if (!isFull && IsTooMuch(routes.Where(route => route.Adapter == adapter)) && neighbours.FirstOrDefault(other => other.IsFull) is { } carrier)
            throw new RefusedException(ConnectCodes.FullTunnel, carrier.ProfileId);

        // Last, so that everything else is in place when they take over.
        if (isFull) routes.AddRange(Halves.Select(half => new Route(adapter, half, gateway!)));

        var tunnelRoutes = routes.ToArray();
        var ways = new List<Route>();
        if (reported.Server?.Address is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } server && Longest(server) is >= 0 and var longest)
        {
            if (toServer == null || toServer.Adapter == adapter) throw new RefusedException("route_conflict", "there is no other way to the VPN server");
            KeepWay(server, toServer, longest);
        }
        // Without a way now, there is none to keep.
        foreach (var other in neighbours)
            if (other is { Server: { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } its, Way: { } way } && way.Adapter != adapter && Longest(its) is >= 0 and var length)
                KeepWay(its, way, length);

        int Longest(IPAddress server) => tunnelRoutes.Where(route => route.Prefix.Contains(server)).Select(route => route.Prefix.PrefixLength).DefaultIfEmpty(-1).Max();

        void KeepWay(IPAddress server, Route way, int longest)
        {
            var own = new Route(way.Adapter, new IPNetwork(server, 32), way.NextHop);
            // In this computer's own network the server is reached anyway, unless a route is narrower than that network. That of a neighbour can go at any time.
            if (!IsNeighbours(way) && way.IsOnLink && way.Prefix.PrefixLength > longest && way.Prefix.PrefixLength < 32 || routes.Contains(own)) return;
            // One that is there already is not the service's, unless another connection has made it: then it is needed until both are over.
            if (way.Prefix.PrefixLength == 32 && !neighbours.Any(other => other.Adapter == way.Adapter || other.Ways.Contains(own) || other.PastTunnel.Contains(own))) return;
            routes.Insert(0, own);
            ways.Add(own);
        }

        // IPv6 is not carried yet. Where all of it was meant to go into the tunnel, it must not go around it.
        var ipv6 = reported.Ipv6Routes.Select(OpenVpnControl.Clean).ToArray();
        leftOut.AddRange(ipv6.Select(route => $"route {route} (IPv6)"));
        return new RoutePlan([.. routes], [.. ways], isFull, isFull || reported.RedirectIpv6 || IsAllIpv6(ipv6), [.. leftOut], [.. notNeeded], [.. lost]);
    }

    /// Whether Windows will send to `address` through the tunnel: the longest prefix wins.
    public static bool GoesThroughTunnel(IPAddress address, TunnelAddress tunnel, ulong adapter, RoutePlan plan, IEnumerable<Route> others) =>
        WayTo(address, tunnel, adapter, plan, others)?.Adapter == adapter;

    /// Why the DNS server of a split tunnel would be asked where another connection wants it, or null. That one, or whoever is on the way, would see the names.
    public static string? WhyNotAsked(
        IPAddress server, TunnelAddress tunnel, ulong adapter, RoutePlan plan, IEnumerable<Route> others, IReadOnlyCollection<Neighbour> neighbours)
    {
        var way = WayTo(server, tunnel, adapter, plan, others);
        if (way?.Adapter == adapter) return null;
        if (plan.Lost.Any(network => network.Contains(server))) return "another VPN connection has a route past its tunnel for it";
        // One that has all traffic has this as anything else that no tunnel names.
        if (neighbours.Any(other => other.Adapter == way?.Adapter && !(other.IsFull && way.Prefix.PrefixLength == 1))) return "another VPN connection has a route to it";
        return neighbours.Any(other => server.Equals(other.Server)) && plan.Routes.Any(route => route.Adapter == adapter && route.Prefix.Contains(server))
            ? "it is the server of another VPN connection" : null;
    }

    private static Route? WayTo(IPAddress address, TunnelAddress tunnel, ulong adapter, RoutePlan plan, IEnumerable<Route> others) =>
        others.Concat(plan.Routes).Append(new Route(adapter, tunnel.Network, IPAddress.Any)).Where(way => way.Prefix.Contains(address)).MaxBy(way => way.Prefix.PrefixLength);

    /// More of the internet than a connection may have beside a full tunnel: as much as one /8, in however many routes.
    private static bool IsTooMuch(IEnumerable<Route> routes) => Ipv4.PublicAddresses(routes.Select(route => route.Prefix)) > 1 << 24;

    private static IPNetwork? Network(string? address, string? netmask)
    {
        if (Ipv4.Parse(address) is not { } network || Ipv4.Parse(netmask) is not { } mask) return null;
        var bits = Ipv4.Bits(mask);
        var length = (int)uint.LeadingZeroCount(~bits);
        if (length < 32 && bits << length != 0) return null;
        return new IPNetwork(Ipv4.FromBits(Ipv4.Bits(network) & bits), length);
    }

    /// Some servers push all addresses in more parts than two, or leave out those that never leave a network.
    private static bool Covers(IPNetwork[] routes, IPNetwork network)
    {
        if (routes.Any(route => network.IsInside(route))) return true;
        var inside = routes.Where(route => route.IsInside(network)).ToArray();
        if (inside.Length == 0) return false;
        var length = network.PrefixLength + 1;
        var upper = network.BaseAddress.GetAddressBytes();
        upper[network.PrefixLength / 8] |= (byte)(0x80 >> network.PrefixLength % 8);
        return Covers(inside, new IPNetwork(network.BaseAddress, length)) && Covers(inside, new IPNetwork(new IPAddress(upper), length));
    }

    /// 2000::/3 is all of the public internet.
    private static bool IsAllIpv6(string[] routes)
    {
        var networks = new List<IPNetwork>();
        foreach (var route in routes)
        {
            if (route.Split('/') is not [var text, var number] || !int.TryParse(number, out var length) || length is < 0 or > 128
                || !IPAddress.TryParse(text, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) continue;
            var bytes = address.GetAddressBytes();
            for (var bit = length; bit < 128; bit++) bytes[bit / 8] &= (byte)~(0x80 >> bit % 8);
            networks.Add(new IPNetwork(new IPAddress(bytes), length));
        }
        return Covers([.. networks], IPNetwork.Parse("2000::/3"));
    }
}
