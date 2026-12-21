using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PassTunnel.WindowsPrototype;

/// The adapter the installer creates for this service alone. OpenVPN is told to use exactly this one.
internal sealed record TunnelAdapter(ulong Luid)
{
    public const string Name = "PassTunnel Prototype";
    private const string Driver = "OpenVPN Data Channel Offload";
    private static readonly IPNetwork LinkLocal = IPNetwork.Parse("169.254.0.0/16");

    /// Another OpenVPN looks for any free adapter and may have taken this one: then it is left alone. Our own
    /// last session may have ended a moment ago, so there is some patience.
    public static TunnelAdapter FindIdle()
    {
        for (var attempt = 0; ; attempt++)
        {
            var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(a => a.Name == Name)
                ?? throw new RefusedException("adapter_missing", Name);
            if (!adapter.Description.StartsWith(Driver)) throw new RefusedException("adapter_missing", adapter.Description);
            if (IsIdle(adapter))
            {
                var guid = Guid.Parse(adapter.Id);
                Native.Check(Native.ConvertInterfaceGuidToLuid(ref guid, out var luid));
                return new TunnelAdapter(luid);
            }
            if (attempt == 20) throw new RefusedException("adapter_in_use", Name);
            Thread.Sleep(250);
        }
    }

    /// Windows itself gives an adapter without a connection a 169.254 address.
    private static bool IsIdle(NetworkInterface adapter) =>
        adapter.OperationalStatus != OperationalStatus.Up
        && !adapter.GetIPProperties().UnicastAddresses.Any(a =>
            a.Address.AddressFamily == AddressFamily.InterNetwork && !LinkLocal.Contains(a.Address));
}

internal static class IpHelper
{
    private const ushort Ipv4 = 2;
    private const int Preferred = 4;
    private const uint ErrorFileNotFound = 2, ErrorNotFound = 1168;

    /// "Preferred" from the start: Windows (10 and later) then does duplicate address detection without taking
    /// the address out of use meanwhile. Otherwise traffic for the tunnel leaves through another adapter for
    /// seconds. The address is not persistent, so a restart of Windows removes it.
    public static void AddAddress(ulong luid, TunnelAddress address)
    {
        Native.InitializeUnicastIpAddressEntry(out var row);
        row.Address = ToSockAddr(address.Address);
        row.InterfaceLuid = luid;
        row.OnLinkPrefixLength = (byte)address.PrefixLength;
        row.DadState = Preferred;
        Native.Check(Native.CreateUnicastIpAddressEntry(ref row));
    }

    /// Takes the address's routes with it. An address or adapter that is gone already is fine.
    public static void RemoveAddress(ulong luid, IPAddress address)
    {
        var row = new Native.UnicastAddressRow { Address = ToSockAddr(address), InterfaceLuid = luid };
        var error = Native.DeleteUnicastIpAddressEntry(ref row);
        if (error is not (ErrorNotFound or ErrorFileNotFound)) Native.Check(error);
    }

    /// Whether the address can be used now, and Windows would send to the tunnel's network through it.
    public static bool IsUsable(ulong luid, TunnelAddress tunnel)
    {
        var row = new Native.UnicastAddressRow { Address = ToSockAddr(tunnel.Address), InterfaceLuid = luid };
        if (Native.GetUnicastIpAddressEntry(ref row) != 0 || row.DadState != Preferred) return false;
        var peer = ToSockAddr(tunnel.Peer);
        return Native.GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref peer, 0, out var route, out var source) == 0
            && route.InterfaceLuid == luid && source.Address == row.Address.Address;
    }

    public static List<IPNetwork> RoutesOfOtherAdapters(ulong luid)
    {
        Native.Check(Native.GetIpForwardTable2(Ipv4, out var table));
        try
        {
            var routes = new List<IPNetwork>();
            var count = Marshal.ReadInt32(table);
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<Native.ForwardRow>(table + 8 + i * Marshal.SizeOf<Native.ForwardRow>());
                if (row.InterfaceLuid != luid)
                    routes.Add(new IPNetwork(new IPAddress(row.Prefix.Address), row.PrefixLength));
            }
            return routes;
        }
        finally
        {
            Native.FreeMibTable(table);
        }
    }

    private static Native.SockAddrInet ToSockAddr(IPAddress address) =>
        new() { Family = Ipv4, Address = BitConverter.ToUInt32(address.GetAddressBytes()) };
}
