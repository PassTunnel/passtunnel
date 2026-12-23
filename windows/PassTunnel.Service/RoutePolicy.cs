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
}

/// A route of Windows. `NextHop` is 0.0.0.0 for a network the adapter is in itself.
internal sealed record Route(ulong Adapter, IPNetwork Prefix, IPAddress NextHop)
{
    public bool IsOnLink => NextHop.Equals(IPAddress.Any);
}

/// What OpenVPN reports about routes, from the server and the profile alike, as text.
internal sealed record ReportedRoutes(
    IPEndPoint? Server, IPAddress? VpnGateway, IPAddress? NetGateway, int RedirectIpv4, bool RedirectIpv6,
    (string? Network, string? Netmask, string? Gateway)[] Routes, string[] Ipv6Routes);

/// What to add. `IsFull`: all IPv4 traffic goes into the tunnel. `NotNeeded` are the routes that nobody misses, for the log alone.
internal sealed record RoutePlan(Route[] Routes, bool IsFull, bool BlocksIpv6, string[] LeftOut, string[] NotNeeded);

/// The rules for routes. As on the Mac, networks this computer is in stay local, and one route that cannot be used does not end
/// the session: it is left out, and the reply says so. What would leave the VPN half-way ends it: the route to the server
/// and those for all traffic.
internal static class RoutePolicy
{
    /// As many as the Mac takes from FortiGate, AnyConnect and GlobalProtect.
    public const int MaxRoutes = 1024;

    private static readonly IPNetwork[] Halves = [IPNetwork.Parse("0.0.0.0/1"), IPNetwork.Parse("128.0.0.0/1")];

    /// `others` are the routes of all other adapters, `toServer` the way Windows takes to the VPN server now.
    public static RoutePlan Plan(TunnelAddress tunnel, ulong adapter, ReportedRoutes reported, IReadOnlyCollection<Route> others, Route? toServer)
    {
        if (reported.Routes.Length > MaxRoutes) throw new RefusedException("route_not_allowed", $"more than {MaxRoutes} routes");
        if (reported.RedirectIpv4 > 1) throw new RefusedException("route_not_allowed", "block-local is not supported");

        // Also the driver's peer: anything else could not be reached through the tunnel.
        var gateway = reported.VpnGateway is { } peer && tunnel.Network.Contains(peer) && !peer.Equals(tunnel.Address) ? peer : null;
        var networks = reported.Routes.Select(route => Network(route.Network, route.Netmask)).ToArray();
        bool GoesToGateway(string? to) => gateway != null && gateway.Equals(Ipv4.Parse(to));
        // What the server means counts here, before anything is left out: otherwise a route less would make a full tunnel a split one.
        var isFull = reported.RedirectIpv4 == 1 || Covers(
            [.. networks.Where((network, i) => network != null && GoesToGateway(reported.Routes[i].Gateway)).Select(network => network!.Value), .. Ipv4.Reserved],
            IPNetwork.Parse("0.0.0.0/0"));
        if (isFull)
        {
            if (gateway == null) throw new RefusedException("route_not_allowed", "the server names no gateway in the tunnel's network");
            // A network of another adapter stays there. But one that has a large part of the internet, or all in parts, is a full tunnel too.
            var ofOthers = others.Select(other => other.Prefix).Where(prefix => prefix.PrefixLength > 0 && !Ipv4.IsReserved(prefix)).ToArray();
            foreach (var wide in ofOthers.Where(prefix => prefix.PrefixLength < 8))
                throw new RefusedException("route_conflict", $"another adapter has the route {wide}");
            if (Covers([.. ofOthers, .. Ipv4.Reserved], IPNetwork.Parse("0.0.0.0/0")))
                throw new RefusedException("route_conflict", "another adapter has routes for all traffic");
        }

        var routes = new List<Route>();
        var (leftOut, notNeeded) = (new List<string>(), new List<string>());
        foreach (var (route, parsed) in reported.Routes.Zip(networks))
        {
            if (parsed is not { } network)
            {
                leftOut.Add($"route {OpenVpnControl.Clean($"{route.Network} {route.Netmask}")} (not a network)");
                continue;
            }
            var isThroughTunnel = GoesToGateway(route.Gateway);
            var uplink = isThroughTunnel || reported.NetGateway == null || !reported.NetGateway.Equals(Ipv4.Parse(route.Gateway)) ? null
                : others.FirstOrDefault(other => other.Prefix.PrefixLength == 0 && other.NextHop.Equals(reported.NetGateway));
            // Windows never gets a default route from here: a full tunnel is the two halves, added below.
            if (isFull && isThroughTunnel && network.PrefixLength <= 1) { }
            else if (isThroughTunnel && network.IsInside(tunnel.Network)) { /* Comes with the address. */ }
            // It must not go into the tunnel, and the way to it is seen to below.
            else if (network.PrefixLength == 32 && network.BaseAddress.Equals(reported.Server?.Address)) notNeeded.Add($"route {network} (the VPN server itself)");
            else if (WhyNot(network) is { } reason) leftOut.Add($"route {network} ({reason})");
            else if (routes.All(added => added.Prefix != network))
                routes.Add(isThroughTunnel ? new Route(adapter, network, gateway!) : new Route(uplink!.Adapter, network, uplink.NextHop));

            string? WhyNot(IPNetwork network)
            {
                if (!isThroughTunnel && uplink == null) return "unknown gateway";
                if (network.PrefixLength == 0 || isFull && network.PrefixLength == 1 || Ipv4.IsReserved(network)) return "not allowed";
                // A wider route is fine: the more specific one of the other adapter wins. A default route is there to be narrowed.
                var around = others.Where(other => other.Prefix.PrefixLength > 0 && network.IsInside(other.Prefix)).ToArray();
                if (around.Any(other => other.IsOnLink)) return "this computer is in that network";
                return around.Length > 0 ? $"another adapter has the route {around[0].Prefix}" : null;
            }
        }

        // Last, so that everything else is in place when they take over.
        if (isFull) routes.AddRange(Halves.Select(half => new Route(adapter, half, gateway!)));

        if (reported.Server?.Address is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork } server
            && routes.Where(route => route.Prefix.Contains(server)).Select(route => route.Prefix.PrefixLength).DefaultIfEmpty(-1).Max() is >= 0 and var longest)
        {
            if (toServer == null || toServer.Adapter == adapter) throw new RefusedException("route_conflict", "there is no other way to the VPN server");
            // In this computer's own network the server is reached anyway, unless a route is narrower than that network.
            if (!(toServer.IsOnLink && toServer.Prefix.PrefixLength > longest) && toServer.Prefix.PrefixLength < 32)
                routes.Insert(0, new Route(toServer.Adapter, new IPNetwork(server, 32), toServer.NextHop));
        }

        // IPv6 is not carried yet. Where all of it was meant to go into the tunnel, it must not go around it.
        var ipv6 = reported.Ipv6Routes.Select(OpenVpnControl.Clean).ToArray();
        leftOut.AddRange(ipv6.Select(route => $"route {route} (IPv6)"));
        return new RoutePlan([.. routes], isFull, isFull || reported.RedirectIpv6 || IsAllIpv6(ipv6), [.. leftOut], [.. notNeeded]);
    }

    /// Whether Windows will send to `address` through the tunnel: the longest prefix wins.
    public static bool GoesThroughTunnel(IPAddress address, TunnelAddress tunnel, ulong adapter, RoutePlan plan, IEnumerable<Route> others)
    {
        var ways = others.Concat(plan.Routes).Append(new Route(adapter, tunnel.Network, IPAddress.Any));
        return ways.Where(way => way.Prefix.Contains(address)).MaxBy(way => way.Prefix.PrefixLength)?.Adapter == adapter;
    }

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
