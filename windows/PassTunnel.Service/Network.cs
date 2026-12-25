using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.Service;

/// One of the adapters the installer creates for this service alone. OpenVPN is told to use exactly this one.
internal sealed record TunnelAdapter(ulong Luid, Guid Id)
{
    /// With fewer adapters, fewer connections fit.
    public static int Most => AdapterDevice.Names.Count;
    private const string Driver = "OpenVPN Data Channel Offload";
    private static readonly IPNetwork LinkLocal = IPNetwork.Parse("169.254.0.0/16");

    public static string NameOf(int number) => AdapterDevice.Names[number - 1];

    /// Its name alone says nothing: whoever may rename an adapter could put another one in its place.
    internal static bool IsOurs(string id, string description, Func<string, object?> record) =>
        description.StartsWith(Driver) && Guid.TryParse(id, out var adapter) && AdapterDevice.Recorded(record).Contains(adapter);

    internal static object? Recorded(string name)
    {
        using var record = Registry.LocalMachine.OpenSubKey(InstalledVersion.Key);
        return record?.GetValue(name);
    }

    /// The numbers of those that are there. First the ones nobody uses, also no other OpenVPN.
    public static int[] There() => There(NetworkInterface.GetAllNetworkInterfaces, Recorded);

    internal static int[] There(Func<NetworkInterface[]> all, Func<string, object?> record)
    {
        var adapters = all().Where(adapter => IsOurs(adapter.Id, adapter.Description, record)).ToArray();
        return [.. Enumerable.Range(1, Most).Select(number => (Number: number, Adapter: adapters.FirstOrDefault(adapter => adapter.Name == NameOf(number))))
            .Where(one => one.Adapter != null).OrderBy(one => IsIdle(one.Adapter!) ? 0 : 1).Select(one => one.Number)];
    }

    /// Another OpenVPN looks for any free adapter and may have taken this one: then it is left alone. Our own
    /// last session may have ended a moment ago, so there is some patience.
    public static TunnelAdapter FindIdle(string name) => FindIdle(name, NetworkInterface.GetAllNetworkInterfaces, Recorded);

    internal static TunnelAdapter FindIdle(string name, Func<NetworkInterface[]> all, Func<string, object?> record)
    {
        for (var attempt = 0; ; attempt++)
        {
            var adapter = all().FirstOrDefault(a => a.Name == name)
                ?? throw new RefusedException("adapter_missing", name);
            if (!IsOurs(adapter.Id, adapter.Description, record)) throw new RefusedException("adapter_missing", $"{name} is not the installer's");
            if (IsIdle(adapter))
            {
                var guid = Guid.Parse(adapter.Id);
                Win32.Check(Native.ConvertInterfaceGuidToLuid(ref guid, out var luid));
                return new TunnelAdapter(luid, guid);
            }
            if (attempt == 20) throw new RefusedException("adapter_in_use", name);
            Thread.Sleep(250);
        }
    }

    /// Windows itself gives an adapter without a connection a 169.254 address.
    internal static bool IsIdle(NetworkInterface adapter) =>
        adapter.OperationalStatus != OperationalStatus.Up
        && !adapter.GetIPProperties().UnicastAddresses.Any(a =>
            a.Address.AddressFamily == AddressFamily.InterNetwork && !LinkLocal.Contains(a.Address));
}

internal static class IpHelper
{
    private const ushort Ipv4 = 2;
    private const int Preferred = 4, ProtocolNetManagement = 3;
    private const uint ErrorFileNotFound = 2, ErrorNotFound = 1168, ErrorObjectAlreadyExists = 5010;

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
        Win32.Check(Native.CreateUnicastIpAddressEntry(ref row));
    }

    /// OpenVPN sets it too, but goes on if Windows does not let it. Not undone: the adapter is the service's own, and every session sets it.
    public static void SetMtu(ulong luid, int mtu)
    {
        var row = new Native.InterfaceRow { Family = Ipv4, InterfaceLuid = luid };
        Win32.Check(Native.GetIpInterfaceEntry(ref row));
        row.SitePrefixLength = 0; // Windows wants this for IPv4.
        row.Mtu = (uint)mtu;
        Win32.Check(Native.SetIpInterfaceEntry(ref row));
    }

    /// The process at the other end of a connection to `localPort` of 127.0.0.1, or null.
    public static int? ProcessConnectedTo(int localPort, IPEndPoint peer)
    {
        const int connectionsWithProcess = 4;
        const uint insufficientBuffer = 122;
        var size = 0;
        var error = Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, Ipv4, connectionsWithProcess, 0);
        while (error == insufficientBuffer)
        {
            size += 4096; // Room for connections made meanwhile.
            var table = Marshal.AllocHGlobal(size);
            try
            {
                error = Native.GetExtendedTcpTable(table, ref size, false, Ipv4, connectionsWithProcess, 0);
                if (error != 0) continue;
                var count = Marshal.ReadInt32(table);
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<Native.TcpRow>(table + 4 + i * Marshal.SizeOf<Native.TcpRow>());
                    // The peer's own row: its local end is our remote one.
                    if (Port(row.LocalPort) == peer.Port && Port(row.RemotePort) == localPort
                        && new IPAddress(row.LocalAddress).Equals(peer.Address) && IPAddress.IsLoopback(new IPAddress(row.RemoteAddress)))
                        return row.ProcessId;
                }
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(table);
            }
        }
        Win32.Check(error);
        return null;

        static int Port(uint value) => (int)((value & 0xFF) << 8 | value >> 8 & 0xFF);
    }

    /// For a setting that was taken away: with its adapter it is gone too, whatever error Windows has for that.
    internal static void CheckUndone(uint error, Func<bool> doesAdapterExist)
    {
        if (error is not (0 or ErrorNotFound or ErrorFileNotFound) && doesAdapterExist()) Win32.Check(error);
    }

    internal static bool Exists(Guid adapter) => Native.ConvertInterfaceGuidToLuid(ref adapter, out _) == 0;
    private static bool Exists(ulong luid) => Native.ConvertInterfaceLuidToGuid(ref luid, out _) == 0;

    /// Takes the address's routes with it. An address or adapter that is gone already is fine.
    public static void RemoveAddress(ulong luid, IPAddress address)
    {
        var row = new Native.UnicastAddressRow { Address = ToSockAddr(address), InterfaceLuid = luid };
        var error = Native.DeleteUnicastIpAddressEntry(ref row);
        CheckUndone(error, () => Exists(luid));
    }

    /// Whether the address can be used now, and Windows would send to the tunnel's network through it.
    public static bool IsUsable(ulong luid, TunnelAddress tunnel)
    {
        var row = new Native.UnicastAddressRow { Address = ToSockAddr(tunnel.Address), InterfaceLuid = luid };
        if (Native.GetUnicastIpAddressEntry(ref row) != 0 || row.DadState != Preferred) return false;
        // Its routes come later, and are looked at as those of any tunnel.
        if (tunnel.IsAlone) return true;
        var peer = ToSockAddr(tunnel.Peer);
        return Native.GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref peer, 0, out var route, out var source) == 0
            && route.InterfaceLuid == luid && source.Address == row.Address.Address;
    }

    /// The IPv4 routes of all adapters.
    public static List<Route> Routes() => [.. Rows().Select(ToRoute)];

    private static List<Native.ForwardRow> Rows()
    {
        Win32.Check(Native.GetIpForwardTable2(Ipv4, out var table));
        try
        {
            var rows = new List<Native.ForwardRow>();
            var count = Marshal.ReadInt32(table);
            for (var i = 0; i < count; i++)
                rows.Add(Marshal.PtrToStructure<Native.ForwardRow>(table + 8 + i * Marshal.SizeOf<Native.ForwardRow>()));
            return rows;
        }
        finally
        {
            Native.FreeMibTable(table);
        }
    }

    /// The route Windows would use for `address` now, or null.
    public static Route? BestRoute(IPAddress address)
    {
        var destination = ToSockAddr(address);
        return Native.GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref destination, 0, out var route, out _) == 0 ? ToRoute(route) : null;
    }

    /// The same for all of a network, without the routes of these adapters, for the moment in which one of them goes: the longest prefix wins, then the lowest metric.
    public static Route? BestRoute(IPNetwork network, IReadOnlySet<ulong> without)
    {
        var ways = new List<(Route Route, uint Metric)>();
        foreach (var row in Rows())
        {
            var route = ToRoute(row);
            if (without.Contains(route.Adapter) || !network.IsInside(route.Prefix)) continue;
            var adapter = new Native.InterfaceRow { Family = Ipv4, InterfaceLuid = route.Adapter };
            if (Native.GetIpInterfaceEntry(ref adapter) == 0 && adapter.Connected != 0) ways.Add((route, row.Metric + adapter.Metric));
        }
        return ways.OrderByDescending(way => way.Route.Prefix.PrefixLength).ThenBy(way => way.Metric).FirstOrDefault().Route;
    }

    /// Not persistent: this function's routes are gone after a restart of Windows. False when the route exists.
    public static bool AddRoute(Route route)
    {
        Native.InitializeIpForwardEntry(out var row);
        row.InterfaceLuid = route.Adapter;
        row.Prefix = ToSockAddr(route.Prefix.BaseAddress);
        row.PrefixLength = (byte)route.Prefix.PrefixLength;
        row.NextHop = ToSockAddr(route.NextHop);
        row.Metric = 0; // Added to the adapter's own.
        row.Protocol = ProtocolNetManagement;
        var error = Native.CreateIpForwardEntry2(ref row);
        if (error == ErrorObjectAlreadyExists) return false;
        Win32.Check(error);
        return true;
    }

    /// Windows finds the route by its adapter, prefix and next hop, so no other is removed.
    public static void RemoveRoute(Route route)
    {
        var row = new Native.ForwardRow
        {
            InterfaceLuid = route.Adapter, Prefix = ToSockAddr(route.Prefix.BaseAddress), PrefixLength = (byte)route.Prefix.PrefixLength,
            NextHop = ToSockAddr(route.NextHop)
        };
        var error = Native.DeleteIpForwardEntry2(ref row);
        CheckUndone(error, () => Exists(route.Adapter));
    }

    private static Route ToRoute(Native.ForwardRow row) => new(
        row.InterfaceLuid, new IPNetwork(new IPAddress(row.Prefix.Address), row.PrefixLength), new IPAddress(row.NextHop.Address));

    private static Native.SockAddrInet ToSockAddr(IPAddress address) =>
        new() { Family = Ipv4, Address = BitConverter.ToUInt32(address.GetAddressBytes()) };
}
