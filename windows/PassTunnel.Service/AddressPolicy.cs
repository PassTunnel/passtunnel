using System.Net;
using System.Net.Sockets;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// `PrefixLength` 32: only the address, with no network around it.
internal sealed record TunnelAddress(IPAddress Address, int PrefixLength)
{
    private uint Mask => uint.MaxValue << (32 - PrefixLength);
    public IPNetwork Network => new(Ipv4.FromBits(Ipv4.Bits(Address) & Mask), PrefixLength);

    public bool IsAlone => PrefixLength == 32;
    public bool IsHost => IsAlone || Ipv4.Bits(Address) != (Ipv4.Bits(Address) & Mask) && Ipv4.Bits(Address) != (Ipv4.Bits(Address) | ~Mask);

    /// Some other address in the tunnel's network, to ask Windows which way it would send to it. There is none if it `IsAlone`.
    public IPAddress Peer
    {
        get
        {
            var first = (Ipv4.Bits(Address) & Mask) + 1;
            return Ipv4.FromBits(first == Ipv4.Bits(Address) ? first + 1 : first);
        }
    }

    public override string ToString() => $"{Address}/{PrefixLength}";
}

/// The server chooses the tunnel's address, and the user chooses the server, so the address is hostile input:
/// with a wide or foreign network it could pull other traffic, or another VPN's, into this tunnel.
internal static class AddressPolicy
{
    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10")
    ];

    public static void Check(TunnelAddress tunnel, IEnumerable<IPNetwork> routesOfOtherAdapters, IPAddress? server)
    {
        if (tunnel.PrefixLength is not (>= 16 and <= 30 or 32) || !tunnel.IsHost
            || !PrivateNetworks.Any(network => network.Contains(tunnel.Address)))
            throw new RefusedException("address_not_allowed", tunnel.ToString());
        if (server is { AddressFamily: AddressFamily.InterNetwork } && tunnel.Network.Contains(server))
            throw new RefusedException("route_conflict", $"the VPN server {server} is in {tunnel}");
        foreach (var route in routesOfOtherAdapters)
            if (route.PrefixLength > 0
                && (route.Contains(tunnel.Network.BaseAddress) || tunnel.Network.Contains(route.BaseAddress)))
                throw new RefusedException("route_conflict", $"{tunnel} overlaps {route}");
    }

    /// The same for the user's other connections, which are not in `routesOfOtherAdapters`. A wider network of one, or all traffic, is there to
    /// be narrowed. Which of the two was first makes no difference. `routes` are all of theirs, also those past their tunnels.
    public static void CheckBeside(TunnelAddress tunnel, IReadOnlyCollection<Neighbour> neighbours, IReadOnlyCollection<Route> routes)
    {
        foreach (var other in neighbours)
            if (other.Address is { } address && (address.Network.IsInside(tunnel.Network) || tunnel.Network.IsInside(address.Network))
                || routes.Any(route => other.Has(route) && route.Prefix.IsInside(tunnel.Network))
                || other.DnsServers.Append(other.Server).Any(server => server is { AddressFamily: AddressFamily.InterNetwork } && tunnel.Network.Contains(server)))
            {
                Log.Write($"{tunnel} is in the way of another connection");
                throw new RefusedException(ConnectCodes.SameNetwork, other.ProfileId);
            }
    }

    /// What OpenVPN reports as `ifconfig_local` and `ifconfig_netmask`.
    public static TunnelAddress Parse(string? local, string? netmask)
    {
        // The older topologies give the address of the other end instead of a netmask.
        if (netmask == null) throw new RefusedException("topology_not_supported", "the server must use topology subnet");
        if (!IPAddress.TryParse(local, out var address) || !IPAddress.TryParse(netmask, out var mask)
            || address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
            throw new RefusedException("address_not_allowed", "unreadable");
        var bits = Ipv4.Bits(mask);
        var length = uint.LeadingZeroCount(~bits);
        if (length < 32 && bits << (int)length != 0) throw new RefusedException("address_not_allowed", $"mask {mask}");
        // Allowed for AnyConnect alone, whose routes need no gateway in the network.
        if (length == 32) throw new RefusedException("address_not_allowed", $"{address}/{length}");
        return new TunnelAddress(address, (int)length);
    }

    /// 576 is the least every IPv4 network carries, 1500 the most the driver does.
    public static int ParseMtu(string? value) =>
        int.TryParse(value, out var mtu) && mtu is >= 576 and <= 1500 ? mtu : throw new RefusedException("mtu_not_allowed");
}
