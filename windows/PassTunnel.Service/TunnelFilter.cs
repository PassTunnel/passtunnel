using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// What a condition looks at, for connections this computer makes. `OpenVpn`: whether the service's own openvpn.exe makes it.
internal enum Field { IsLoopback, Adapter, RemotePort, RemoteAddress, OpenVpn }

/// `Prefix` is for an IPv6 address: how much of it has to match.
internal sealed record Condition(Field Field, ulong Number = 0, IPAddress? Address = null, int Prefix = 128);

/// All conditions have to be met. Of the rules that match, the one with the highest weight decides.
internal sealed record FilterRule(bool IsIpv6, int Weight, bool IsPermit, params Condition[] Conditions);

/// What one session adds to the filter. `Server` is null as long as OpenVPN has not named it.
internal sealed record FilterShare(ulong Adapter, IPEndPoint? Server, bool BlocksDns, bool BlocksIpv6);

/// Keeps DNS and IPv6 from going around a tunnel that takes all traffic, in place of OpenVPN's `block-outside-dns`.
///
/// There is one for all sessions, because a rule that blocks something for one session does so for the others too.
///
/// The filters belong to a dynamic session of the Windows Filtering Platform: Windows removes them when the session is closed or its
/// process ends, however that happens, so they need no journal and cannot outlive the service. Nothing persistent is changed, neither
/// the rules of Windows Firewall nor any adapter. Adding a filter makes Windows ask the filters again about connections that exist.
internal sealed class TunnelFilter : IFilter
{
    private const string Name = "PassTunnel";
    public static readonly Guid Sublayer = new("6f1d6a5e-5d0c-4c1b-9a53-2f1c0b7f4e11");

    private IntPtr engine;
    private ulong[] filters = [];

    /// None if no session blocks anything. With one that blocks DNS, port 53 is reachable through the tunnels alone, those of the other sessions too. The
    /// VPN servers stay reachable for openvpn.exe, whatever their port and address, and so do programs on this computer. For openvpn.exe alone: a profile can name any
    /// address as its server, and port 53 too.
    ///
    /// Many programs, .NET's among them, use one socket for both kinds of addresses. Windows may ask the IPv6 filters about it even when
    /// it goes to an IPv4 address, which is ::ffff:a.b.c.d then. So these filters let IPv4 through as those for IPv4 do.
    public static FilterRule[] Rules(params IReadOnlyCollection<FilterShare> shares)
    {
        const ulong dns = 53;
        var (blocksDns, blocksIpv6) = (shares.Any(share => share.BlocksDns), shares.Any(share => share.BlocksIpv6));
        if (!blocksDns && !blocksIpv6) return [];
        var rules = new List<FilterRule>();
        foreach (var isIpv6 in new[] { false, true })
        {
            rules.Add(new(isIpv6, 5, true, new Condition(Field.IsLoopback)));
            foreach (var server in shares.Select(share => share.Server).OfType<IPEndPoint>().Distinct())
                if (isIpv6 || server.AddressFamily == AddressFamily.InterNetwork)
                    rules.Add(new(isIpv6, 4, true,
                        new Condition(Field.OpenVpn), new Condition(Field.RemoteAddress, Address: isIpv6 ? server.Address.MapToIPv6() : server.Address),
                        new Condition(Field.RemotePort, (ulong)server.Port)));
            if (!blocksDns) continue;
            foreach (var share in shares) rules.Add(new(isIpv6, 3, true, new Condition(Field.RemotePort, dns), new Condition(Field.Adapter, share.Adapter)));
            rules.Add(new(isIpv6, 2, false, new Condition(Field.RemotePort, dns)));
        }
        if (blocksIpv6)
        {
            // Without these two, Windows cannot find its neighbours, and they never leave the network this computer is in.
            rules.Add(new(true, 1, true, new Condition(Field.RemoteAddress, Address: IPAddress.Parse("fe80::"), Prefix: 10)));
            rules.Add(new(true, 1, true, new Condition(Field.RemoteAddress, Address: IPAddress.Parse("ff00::"), Prefix: 8)));
            rules.Add(new(true, 1, true, new Condition(Field.RemoteAddress, Address: IPAddress.Parse("::ffff:0:0"), Prefix: 96)));
            rules.Add(new(true, 0, false));
        }
        return [.. rules];
    }

    public TunnelFilter(FilterRule[] rules)
    {
        const uint dynamicSession = 1, windowsAuthentication = 10;
        var name = Marshal.StringToHGlobalUni(Name);
        try
        {
            var session = new Native.FilterSession { Name = name, Flags = dynamicSession, TransactionWait = 5000 };
            Win32.Check(Native.FwpmEngineOpen0(IntPtr.Zero, windowsAuthentication, IntPtr.Zero, ref session, out engine));
            Change(() =>
            {
                var sublayer = new Native.FilterSublayer { Key = Sublayer, Name = name, Weight = 0x100 };
                Win32.Check(Native.FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero));
            }, rules);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { Marshal.FreeHGlobal(name); }
    }

    public void Replace(FilterRule[] rules) => Change(() =>
    {
        foreach (var filter in filters) Win32.Check(Native.FwpmFilterDeleteById0(engine, filter));
    }, rules);

    /// All or nothing: Windows goes by the old filters until all of the new ones are there.
    private void Change(Action first, FilterRule[] rules)
    {
        var name = Marshal.StringToHGlobalUni(Name);
        var openvpn = IntPtr.Zero;
        try
        {
            if (rules.Any(rule => rule.Conditions.Any(condition => condition.Field == Field.OpenVpn))) Win32.Check(Native.FwpmGetAppIdFromFileName0(OpenVpnArguments.Program, out openvpn));
            Win32.Check(Native.FwpmTransactionBegin0(engine, 0));
            try
            {
                first();
                ulong[] added = [.. rules.Select(rule => Add(rule, name, openvpn))];
                Win32.Check(Native.FwpmTransactionCommit0(engine));
                filters = added;
            }
            catch
            {
                // Nothing to end when it was the commit that failed.
                Native.FwpmTransactionAbort0(engine);
                throw;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            if (openvpn != IntPtr.Zero) Native.FwpmFreeMemory0(ref openvpn);
        }
    }

    /// False once Windows' filter service was restarted, which takes the filters with it.
    public bool IsInPlace
    {
        get
        {
            var key = Sublayer;
            if (Native.FwpmSubLayerGetByKey0(engine, ref key, out var found) != 0) return false;
            Native.FwpmFreeMemory0(ref found);
            return true;
        }
    }

    public void Dispose()
    {
        if (engine != IntPtr.Zero) Native.FwpmEngineClose0(engine);
        engine = IntPtr.Zero;
    }

    /// <param name="openvpn">How Windows calls the program, as `FwpmGetAppIdFromFileName0` gives it.</param>
    private unsafe ulong Add(FilterRule rule, IntPtr name, IntPtr openvpn)
    {
        // FWP_DATA_TYPE, FWP_MATCH_TYPE and FWP_ACTION_TYPE
        const uint uint8 = 1, uint16 = 2, uint32 = 3, uint64 = 4, byteBlob = 12, ipv6WithPrefix = 0x101;
        const uint equal = 0, allFlagsSet = 6, block = 0x1001, permit = 0x1002, isLoopback = 1;

        var conditions = stackalloc Native.FilterCondition[rule.Conditions.Length];
        // What a condition points to: a number, or an IPv6 address with its prefix length.
        var values = stackalloc byte[24 * rule.Conditions.Length];
        for (var i = 0; i < rule.Conditions.Length; i++)
        {
            var condition = rule.Conditions[i];
            var value = values + 24 * i;
            conditions[i] = condition switch
            {
                { Field: Field.IsLoopback } => new() { Field = FlagsField, Match = allFlagsSet, Value = new() { Type = uint32, Value = isLoopback } },
                { Field: Field.RemotePort } => new() { Field = RemotePortField, Match = equal, Value = new() { Type = uint16, Value = condition.Number } },
                { Field: Field.OpenVpn } => new() { Field = ProgramField, Match = equal, Value = new() { Type = byteBlob, Pointer = openvpn } },
                { Field: Field.Adapter } => new() { Field = AdapterField, Match = equal, Value = new() { Type = uint64, Pointer = (IntPtr)value } },
                { Address: { AddressFamily: AddressFamily.InterNetwork } address } =>
                    new() { Field = RemoteAddressField, Match = equal, Value = new() { Type = uint32, Value = Ipv4.Bits(address) } },
                _ => new() { Field = RemoteAddressField, Match = equal, Value = new() { Type = ipv6WithPrefix, Pointer = (IntPtr)value } }
            };
            if (condition.Field == Field.Adapter) *(ulong*)value = condition.Number;
            else if (condition.Address is { AddressFamily: AddressFamily.InterNetworkV6 } ipv6)
            {
                ipv6.TryWriteBytes(new Span<byte>(value, 16), out _);
                value[16] = (byte)condition.Prefix;
            }
        }
        var filter = new Native.Filter
        {
            Name = name, Layer = rule.IsIpv6 ? ConnectIpv6Layer : ConnectIpv4Layer, Sublayer = Sublayer,
            Weight = new() { Type = uint8, Value = (ulong)rule.Weight },
            ConditionCount = rule.Conditions.Length, Conditions = rule.Conditions.Length == 0 ? IntPtr.Zero : (IntPtr)conditions,
            Action = rule.IsPermit ? permit : block
        };
        Win32.Check(Native.FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out var id));
        return id;
    }

    // fwpmu.h
    private static readonly Guid
        ConnectIpv4Layer = new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        ConnectIpv6Layer = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        RemotePortField = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"),
        ProgramField = new("d78e1e87-8644-4ea5-9437-d809ecefc971"),
        AdapterField = new("4cd62a49-59c3-4969-b7f3-bda5d32890a4"),
        FlagsField = new("632ce23b-5167-435c-86d7-e903684aa80c"),
        RemoteAddressField = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
}
