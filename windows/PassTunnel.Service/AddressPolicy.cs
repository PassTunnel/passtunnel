using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

internal sealed record TunnelAddress(IPAddress Address, int PrefixLength)
{
    private uint Mask => uint.MaxValue << (32 - PrefixLength);
    public IPNetwork Network => new(FromBits(Bits(Address) & Mask), PrefixLength);

    public bool IsHost => Bits(Address) != (Bits(Address) & Mask) && Bits(Address) != (Bits(Address) | ~Mask);

    /// Some other address in the tunnel's network, to ask Windows which way it would send to it.
    public IPAddress Peer
    {
        get
        {
            var first = (Bits(Address) & Mask) + 1;
            return FromBits(first == Bits(Address) ? first + 1 : first);
        }
    }

    public override string ToString() => $"{Address}/{PrefixLength}";

    private static uint Bits(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());

    private static IPAddress FromBits(uint bits)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, bits);
        return new IPAddress(bytes);
    }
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

    public static void Check(TunnelAddress tunnel, IEnumerable<IPNetwork> routesOfOtherAdapters)
    {
        if (tunnel.PrefixLength is < 16 or > 30 || !tunnel.IsHost
            || !PrivateNetworks.Any(network => network.Contains(tunnel.Address)))
            throw new RefusedException("address_not_allowed", tunnel.ToString());
        foreach (var route in routesOfOtherAdapters)
            if (route.PrefixLength > 0
                && (route.Contains(tunnel.Network.BaseAddress) || tunnel.Network.Contains(route.BaseAddress)))
                throw new RefusedException("route_conflict", $"{tunnel} overlaps {route}");
    }

    /// What OpenVPN reports as `ifconfig_local` and `ifconfig_netmask`.
    public static TunnelAddress Parse(string? local, string? netmask)
    {
        // The older topologies give the address of the other end instead of a netmask.
        if (netmask == null) throw new RefusedException("topology_not_supported", "the server must use topology subnet");
        if (!IPAddress.TryParse(local, out var address) || !IPAddress.TryParse(netmask, out var mask)
            || address.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork)
            throw new RefusedException("address_not_allowed", "unreadable");
        var bits = BinaryPrimitives.ReadUInt32BigEndian(mask.GetAddressBytes());
        var length = uint.LeadingZeroCount(~bits);
        if (length < 32 && bits << (int)length != 0) throw new RefusedException("address_not_allowed", $"mask {mask}");
        return new TunnelAddress(address, (int)length);
    }

    /// 576 is the least every IPv4 network carries, 1500 the most the driver does.
    public static int ParseMtu(string? value) =>
        int.TryParse(value, out var mtu) && mtu is >= 576 and <= 1500 ? mtu : throw new RefusedException("mtu_not_allowed");
}
