using System.Net;
using Microsoft.Win32;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Makes and undoes the changes of a `Journal`, with Windows' own functions only.
internal sealed class WindowsNetwork : INetwork
{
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
                NameResolution.AddRule(rule);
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
            case NameRuleChange rule: NameResolution.RemoveRule(rule); break;
            default: throw new InvalidOperationException();
        }
    }
}

/// Who Windows asks for which name. A rule of the Name Resolution Policy Table (NRPT) sends names to the VPN's servers and to no
/// others, whatever servers the adapters have; the servers of an adapter alone would only be asked next to the others.
///
/// The rules are values in the registry ([MS-GPNRPT] 2.2.2) and survive a restart of Windows, so the journal has them. OpenVPN's own
/// service for Windows sets them in the same way (interactive.c, `SetNrptRule`).
internal static class NameResolution
{
    private const string OwnRules = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";

    /// Where this key exists, Windows reads only the rules below it.
    private const string PolicyRules = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";

    /// Its own key, so that no rule of somebody else is ever replaced.
    public static NameRuleChange NewRule(string[] names, string servers)
    {
        using var policy = Registry.LocalMachine.OpenSubKey(PolicyRules);
        return new NameRuleChange(policy != null, $"PassTunnel-{Guid.NewGuid()}", names, servers);
    }

    public static void AddRule(NameRuleChange rule)
    {
        const int version = 2, genericServers = 8;
        using (var rules = Registry.LocalMachine.CreateSubKey(PathOf(rule)))
        using (var key = rules.CreateSubKey(rule.Key))
        {
            key.SetValue("Version", version, RegistryValueKind.DWord);
            key.SetValue("ConfigOptions", genericServers, RegistryValueKind.DWord);
            key.SetValue("GenericDNSServers", rule.Servers, RegistryValueKind.String);
            key.SetValue("Name", rule.Names, RegistryValueKind.MultiString);
        }
        Announce(rule.IsPolicy);
    }

    public static bool HasRule(NameRuleChange rule)
    {
        using var policy = Registry.LocalMachine.OpenSubKey(PolicyRules);
        // Rules that came with group policy meanwhile put ours out of use.
        if (policy != null != rule.IsPolicy) return false;
        using var key = Registry.LocalMachine.OpenSubKey($@"{PathOf(rule)}\{rule.Key}");
        return key?.GetValue("GenericDNSServers") as string == rule.Servers
            && key.GetValue("Name") is string[] names && names.SequenceEqual(rule.Names);
    }

    public static void RemoveRule(NameRuleChange rule)
    {
        using (var rules = Registry.LocalMachine.OpenSubKey(PathOf(rule), writable: true))
            rules?.DeleteSubKeyTree(rule.Key, throwOnMissingSubKey: false);
        // Also when the rule was gone: the last try may have ended in between.
        Announce(rule.IsPolicy);
    }

    /// Lists with commas; an empty one takes the setting away.
    public static void SetAdapter(Guid adapter, string servers, string search)
    {
        const uint nameServer = 0x2, searchList = 0x4;
        var settings = new Native.DnsInterfaceSettings { Version = 1, Flags = nameServer | searchList, NameServer = servers, SearchList = search };
        Win32.Check(Native.SetInterfaceDnsSettings(adapter, ref settings));
    }

    public static void ClearAdapter(Guid adapter)
    {
        const int errorFileNotFound = 2, errorNotFound = 1168;
        try { SetAdapter(adapter, "", ""); }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is errorFileNotFound or errorNotFound) { /* No such adapter any more. */ }
    }

    private static string PathOf(NameRuleChange rule) => rule.IsPolicy ? PolicyRules : OwnRules;

    /// Tells the DNS client to read its settings again.
    private static void Announce(bool isPolicy)
    {
        const uint connect = 1, pauseContinue = 0x40, paramChange = 6, force = 1;
        if (isPolicy) Win32.Check(Native.RefreshPolicyEx(true, force));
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
