using System.ComponentModel;
using System.Net;
using Microsoft.Win32;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Makes and undoes the changes of a `Journal`, with Windows' own functions only.
internal sealed class WindowsNetwork : IWindowsNetwork
{
    public List<Route> Routes() => IpHelper.Routes();
    public Route? WayTo(IPAddress address, IReadOnlySet<ulong>? without = null) => without == null ? IpHelper.BestRoute(address) : IpHelper.BestRoute(new IPNetwork(address, 32), without);
    public Route? Uplink(IReadOnlySet<ulong> without) => IpHelper.BestRoute(IPNetwork.Parse("0.0.0.0/0"), without);
    public void SetMtu(ulong adapter, int mtu) => IpHelper.SetMtu(adapter, mtu);
    public IFilter OpenFilter(FilterRule[] rules) => new TunnelFilter(rules);

    public bool Apply(Change change)
    {
        switch (change)
        {
            case AddressChange address:
                IpHelper.AddAddress(address.Adapter, new TunnelAddress(IPAddress.Parse(address.Address), address.PrefixLength));
                return true;
            case RouteChange route:
                return IpHelper.AddRoute(route.ToRoute());
            case AdapterDnsChange dns:
                NameResolution.SetAdapter(dns.Adapter, dns.Servers, dns.Search);
                return true;
            case NameRuleChange rule:
                NameResolution.Windows.AddRule(rule);
                return true;
            default:
                throw new InvalidOperationException();
        }
    }

    public void Undo(Change change)
    {
        switch (change)
        {
            // Takes the address's own routes with it.
            case AddressChange address: IpHelper.RemoveAddress(address.Adapter, IPAddress.Parse(address.Address)); break;
            case RouteChange route: IpHelper.RemoveRoute(route.ToRoute()); break;
            // The adapter is the service's own, so it had none before.
            case AdapterDnsChange dns: NameResolution.ClearAdapter(dns.Adapter); break;
            case NameRuleChange rule: NameResolution.Windows.RemoveRule(rule.Key); break;
            default: throw new InvalidOperationException();
        }
    }
}

/// The rules of the Name Resolution Policy Table (NRPT), so that the checks can use something else.
internal interface INameRules
{
    /// Whether group policy has a table. Then Windows reads only that one.
    bool HasPolicy { get; }

    /// The names of each rule in the table that programs can add to, by the rule's key.
    Dictionary<string, string[]> Read();

    string? ServersOf(string key);
    void Write(NameRuleChange rule);

    /// A rule that is gone already is fine.
    void Delete(string key);

    /// Puts it on disk.
    void Flush();

    /// Tells the DNS client to read the rules again.
    void Announce();
}

/// Who Windows asks for which name. A rule of the NRPT sends names to the VPN's servers and to no others, whatever servers the adapters
/// have; the servers of an adapter alone would only be asked next to the others.
///
/// The rules are values in the registry ([MS-GPNRPT] 2.2.2) and survive a restart of Windows, so the journal has them. OpenVPN's own
/// service for Windows sets them in the same way (interactive.c, `SetNrptRule`). Unlike it, this one never writes to the table of group
/// policy: that belongs to the administrator, and Windows did not use a rule that was added there.
internal sealed class NameResolution(INameRules rules)
{
    /// Tells the service's rules from those of others.
    public const string KeyPrefix = "PassTunnel-";

    public static readonly NameResolution Windows = new(new RegistryNameRules());

    public bool HasPolicy => rules.HasPolicy;

    /// Its own key, so that no rule of somebody else is ever replaced.
    public static NameRuleChange NewRule(string[] names, string servers) => new($"{KeyPrefix}{Guid.NewGuid()}", names, servers);

    /// The names other programs have rules for.
    public string[] NamesOfOthers() => [.. rules.Read().Where(rule => !IsOwn(rule.Key)).SelectMany(rule => rule.Value)];

    /// Whether `rule`, a name of somebody else's rule, decides about `name` too. "." stands for every name, a dot in front for everything
    /// below. It counts for the name itself as well: who has all of a domain does not expect to share it.
    public static bool IsCovered(string name, string rule)
    {
        if (rule == ".") return true;
        if (!rule.StartsWith('.')) return name.Equals(rule, StringComparison.OrdinalIgnoreCase);
        return ("." + name.TrimStart('.')).EndsWith(rule, StringComparison.OrdinalIgnoreCase);
    }

    public void AddRule(NameRuleChange rule)
    {
        rules.Write(rule);
        rules.Announce();
    }

    public bool HasRule(NameRuleChange rule) =>
        // Rules that came with group policy meanwhile put ours out of use.
        !rules.HasPolicy && rules.ServersOf(rule.Key) == rule.Servers
        && rules.Read().TryGetValue(rule.Key, out var names) && names.SequenceEqual(rule.Names);

    /// Without its key the rule is gone, whether or not the DNS client can be told now: it reads the rules when it starts, too.
    public void RemoveRule(string key)
    {
        rules.Delete(key);
        try
        {
            // Before the journal forgets it: after a power failure the rule could be back otherwise.
            rules.Flush();
            // Also when the rule was gone: the last try may have ended in between.
            rules.Announce();
        }
        catch (Win32Exception e) { Log.Write($"name rule {key} is deleted, but error {e.NativeErrorCode} came after that"); }
    }

    /// Removes the service's rules that no journal knows. There should be none.
    public void RemoveStrays(IReadOnlyCollection<string> known)
    {
        foreach (var key in rules.Read().Keys.Where(key => IsOwn(key) && !known.Contains(key)))
        {
            Log.Write($"name rule {key} is not in the journal");
            RemoveRule(key);
        }
    }

    private static bool IsOwn(string key) => key.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase);

    /// Lists with commas; an empty one takes the setting away.
    public static void SetAdapter(Guid adapter, string servers, string search) => Win32.Check(TrySetAdapter(adapter, servers, search));

    public static void ClearAdapter(Guid adapter) => IpHelper.CheckUndone(TrySetAdapter(adapter, "", ""), () => IpHelper.Exists(adapter));

    private static uint TrySetAdapter(Guid adapter, string servers, string search)
    {
        const uint nameServer = 0x2, searchList = 0x4;
        var settings = new Native.DnsInterfaceSettings { Version = 1, Flags = nameServer | searchList, NameServer = servers, SearchList = search };
        return Native.SetInterfaceDnsSettings(adapter, ref settings);
    }
}

internal sealed class RegistryNameRules : INameRules
{
    private const string Rules = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
    private const string PolicyRules = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

    public bool HasPolicy
    {
        get
        {
            using var policy = Registry.LocalMachine.OpenSubKey(PolicyRules);
            return policy != null;
        }
    }

    public Dictionary<string, string[]> Read()
    {
        var found = new Dictionary<string, string[]>();
        using var rules = Registry.LocalMachine.OpenSubKey(Rules);
        foreach (var name in rules?.GetSubKeyNames() ?? [])
        {
            using var key = rules!.OpenSubKey(name);
            found[name] = key?.GetValue("Name") switch { string[] names => names, string single => [single], _ => [] };
        }
        return found;
    }

    public string? ServersOf(string key)
    {
        using var rule = Registry.LocalMachine.OpenSubKey($@"{Rules}\{key}");
        return rule?.GetValue("GenericDNSServers") as string;
    }

    public void Write(NameRuleChange rule)
    {
        const int version = 2, genericServers = 8;
        using var rules = Registry.LocalMachine.CreateSubKey(Rules);
        using var key = rules.CreateSubKey(rule.Key);
        key.SetValue("Version", version, RegistryValueKind.DWord);
        key.SetValue("ConfigOptions", genericServers, RegistryValueKind.DWord);
        key.SetValue("GenericDNSServers", rule.Servers, RegistryValueKind.String);
        key.SetValue("Name", rule.Names, RegistryValueKind.MultiString);
    }

    public void Delete(string key)
    {
        using var rules = Registry.LocalMachine.OpenSubKey(Rules, writable: true);
        rules?.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
    }

    /// `RegistryKey.Flush` would hide an error.
    public void Flush()
    {
        using var system = Registry.LocalMachine.OpenSubKey("SYSTEM");
        Win32.Check((uint)Native.RegFlushKey(system!.Handle));
    }

    public void Announce()
    {
        const uint connect = 1, pauseContinue = 0x40, paramChange = 6;
        var manager = Native.OpenSCManagerW(null, null, connect);
        Win32.Check(manager != IntPtr.Zero);
        try
        {
            var client = Native.OpenServiceW(manager, "Dnscache", pauseContinue);
            Win32.Check(client != IntPtr.Zero);
            try { Win32.Check(Native.ControlService(client, paramChange, out _)); }
            finally { Native.CloseServiceHandle(client); }
        }
        finally { Native.CloseServiceHandle(manager); }
    }
}
