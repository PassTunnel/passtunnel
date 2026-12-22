using Microsoft.Win32;

namespace PassTunnel.Shared;

/// The device behind a network adapter, and which ovpn-dco is good enough. Compiled into the installer's program and into the service, so that both go by the
/// same rules.
/// <param name="Instance">Windows' name for it, such as `ROOT\NET\0001`. Windows gives the number of one that is gone to the next.</param>
/// <param name="IsOpenVpn">Whether it belongs to the driver ovpn-dco.</param>
/// <param name="Inf">The name of the driver package it uses, or null when it has none.</param>
internal sealed record AdapterDevice(string Instance, bool IsOpenVpn, string? Inf, Version? Version)
{
    public const string HardwareId = "ovpn-dco", Networks = @"SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}";

    /// What the installer writes on the device of the adapter it has made. Windows deletes it with the device, so the next one with the same number does not have it.
    public const string Mark = "PassTunnelAdapter";

    /// Read in the source: every user can crash Windows with 1.3.0 and older, and with 2.0 to 2.5.8 (CVE-2025-50054). 2.8.0 and 2.8.1 write past
    /// a buffer with the keys that OpenVPN 2.7 uses from 2.8 on. Who may open the adapter is no question here: the service sees to that.
    public static bool IsUsable(Version version) =>
        version >= new Version(1, 3, 1) && version < new Version(2, 0) || version >= new Version(2, 5, 9) && version < new Version(2, 8, 0) || version >= new Version(2, 8, 2);

    /// Null when the adapter is gone, also when only its name is left, or when its device now belongs to another adapter.
    public static AdapterDevice? Of(Guid adapter)
    {
        if (InstanceOf($"{adapter:B}") is not { } instance) return null;
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}");
        if (device == null) return null;
        var isOpenVpn = (device.GetValue("HardwareID") as string[] ?? []).Contains(HardwareId, StringComparer.OrdinalIgnoreCase);
        var hasDriver = device.GetValue("Driver") is string { Length: > 0 };
        using var parameters = hasDriver ? null : device.OpenSubKey("Device Parameters");
        using var settings = hasDriver ? Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{device.GetValue("Driver")}") : null;
        if (!Belongs(adapter, isOpenVpn, hasDriver, (hasDriver ? settings?.GetValue("NetCfgInstanceId") : parameters?.GetValue(Mark)) as string, () => IsNamedByOthers(adapter, instance))) return null;
        return new(instance, isOpenVpn, (settings?.GetValue("InfPath") as string)?.ToLowerInvariant(), Version.TryParse(settings?.GetValue("DriverVersion") as string, out var version) ? version : null);
    }

    /// The driver's settings say whose device it is. Without a driver there are none: then only the installer's mark shows that it is ours, and not one that got its
    /// number and never had a driver.
    /// <param name="owner">The adapter in the driver's settings, or without a driver the one in the mark.</param>
    internal static bool Belongs(Guid adapter, bool isOpenVpn, bool hasDriver, string? owner, Func<bool> isNamedByOthers) =>
        Guid.TryParse(owner, out var id) && id == adapter && (hasDriver || isOpenVpn && !isNamedByOthers());

    public static bool HasMark(Guid adapter)
    {
        using var parameters = InstanceOf($"{adapter:B}") is { } instance ? Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}\Device Parameters") : null;
        return Guid.TryParse(parameters?.GetValue(Mark) as string, out var id) && id == adapter;
    }

    /// The device that Windows names for the adapter, if it has no driver and nothing shows whose it is. Nobody may touch it then.
    public static string? Doubtful(Guid adapter)
    {
        if (InstanceOf($"{adapter:B}") is not { } instance || Of(adapter) != null) return null;
        using var device = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instance}");
        return device != null && device.GetValue("Driver") is not string { Length: > 0 } ? instance : null;
    }

    private static string? InstanceOf(string adapter)
    {
        using var connection = Registry.LocalMachine.OpenSubKey($@"{Networks}\{adapter}\Connection");
        return connection?.GetValue("PnPInstanceId") is string { Length: > 0 } instance ? instance : null;
    }

    private static bool IsNamedByOthers(Guid adapter, string instance)
    {
        using var networks = Registry.LocalMachine.OpenSubKey(Networks);
        return (networks?.GetSubKeyNames() ?? []).Any(name => Guid.TryParse(name, out var id) && id != adapter && instance.Equals(InstanceOf(name), StringComparison.OrdinalIgnoreCase));
    }
}
