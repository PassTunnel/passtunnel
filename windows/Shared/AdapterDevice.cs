using Microsoft.Win32;

namespace PassTunnel.Shared;

/// The device behind a network adapter, and which driver is good enough. Compiled into the installer's program and into the service, so that both go by the
/// same rules.
/// <param name="Instance">Windows' name for it, such as `ROOT\NET\0001`. Windows gives the number of one that is gone to the next.</param>
/// <param name="IsOpenVpn">Whether it belongs to the driver ovpn-dco.</param>
/// <param name="IsTap">Whether it belongs to the driver tap-windows6.</param>
/// <param name="Inf">The name of the driver package it uses, or null when it has none.</param>
internal sealed record AdapterDevice(string Instance, bool IsOpenVpn, bool IsTap, string? Inf, Version? Version)
{
    public const string HardwareId = "ovpn-dco", Networks = @"SYSTEM\CurrentControlSet\Control\Network\{4d36e972-e325-11ce-bfc1-08002be10318}";

    /// What the installer calls the adapters it makes, one for each connection that can be up at the same time. The first has the name from when there was only one.
    public static IReadOnlyList<string> Names { get; } = ["PassTunnel", "PassTunnel 2", "PassTunnel 3", "PassTunnel 4"];

    /// The adapter for AnyConnect, and the value of the record that has its GUID. There is none when it could not be made.
    public const string TapName = "PassTunnel TAP", TapRecord = "TapAdapter";

    /// The value of the record that says why there is no adapter for AnyConnect, and its two words. With the first, installing again changes nothing until the other
    /// program has a newer driver. If there is a word, it counts, whatever `TapRecord` has: a broken adapter that did not go is still there for the uninstaller.
    public const string TapProblem = "TapProblem", OtherTapDriver = "other_driver", TapNotAdded = "not_added";

    /// The driver knows its adapters by two. New ones have the first, and very old ones the second.
    public const string TapHardwareId = @"root\tap0901", OldTapHardwareId = "tap0901";

    /// Those that the installer has made, from its record. One of somebody else can have the same name.
    /// <param name="get">A value of the key `InstalledVersion.Key`. Null for one that is not there.</param>
    public static IReadOnlyList<Guid> Recorded(Func<string, object?> get) =>
        [.. (get("MoreAdapters") as string[] ?? []).Prepend(get("Adapter") as string).Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty)];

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
        var hardware = device.GetValue("HardwareID") as string[] ?? [];
        var isOpenVpn = hardware.Contains(HardwareId, StringComparer.OrdinalIgnoreCase);
        var isTap = hardware.Any(id => id.ToLowerInvariant() is TapHardwareId or OldTapHardwareId);
        var hasDriver = device.GetValue("Driver") is string { Length: > 0 };
        using var settings = hasDriver ? Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{device.GetValue("Driver")}") : null;
        if (!Belongs(adapter, isOpenVpn || isTap, hasDriver, settings?.GetValue("NetCfgInstanceId") as string, () => IsNamedByOthers(adapter, instance))) return null;
        return new(instance, isOpenVpn, isTap, (settings?.GetValue("InfPath") as string)?.ToLowerInvariant(), Version.TryParse(settings?.GetValue("DriverVersion") as string, out var version) ? version : null);
    }

    /// The driver's settings say whose device it is. Without a driver there are none: then it is only taken for the adapter's if it was made for one of
    /// our two drivers and no other adapter names it.
    /// <param name="owner">The adapter in the driver's settings.</param>
    internal static bool Belongs(Guid adapter, bool isOurKind, bool hasDriver, string? owner, Func<bool> isNamedByOthers) =>
        hasDriver ? Guid.TryParse(owner, out var id) && id == adapter : isOurKind && !isNamedByOthers();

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
