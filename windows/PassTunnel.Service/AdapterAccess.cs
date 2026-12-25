using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.Service;

/// Whether openvpn.exe, with its few rights, may open the adapter. From 2.8.6 on the driver brings an access list that lets everybody. An older one,
/// which another program can have brought, has none: then it depends on the computer, and on some only SYSTEM and administrators may. In that case the
/// service's own adapter gets a list, and no other adapter, no driver and no process gets more rights.
///
/// And whether OpenVPN finds the driver at all. Before anything else it opens the name `\\.\ovpn-dco` (`dco_available` in dco_win.c), and without it goes on as
/// if there were no driver. The driver gives this name to the first adapter alone (`WdfDeviceCreateSymbolicLink` in Driver.cpp), and it goes with that adapter: when
/// another OpenVPN is uninstalled, for example. Our adapter gets the name when it starts again.
internal static class AdapterAccess
{
    /// SYSTEM and administrators everything, LOCAL SERVICE reads and writes, nobody else anything: narrower than the driver's own from 2.8.6 on.
    private const string AccessList = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)";
    private const int AccessDenied = 5;

    internal enum Finding { Fine, NotThere, NoName, InUse, NotAllowed, Stopped }

    /// <param name="name">For people.</param>
    /// <param name="stop">Ends the waits. The caller has to look at it afterwards.</param>
    /// <returns>Whether the adapter was restarted.</returns>
    public static bool Ensure(Guid adapter, string name, WaitHandle stop)
    {
        // A new version of the driver, or another program's installer, can change it at any time. So it is tried before every session.
        var finding = Judge(() => OpenAsOpenVpn(adapter), OpenNameAsOpenVpn, () => Open(adapter), () => stop.WaitOne(250));
        if (finding == Finding.InUse) throw new RefusedException("adapter_in_use", name);
        if (finding is not (Finding.NotAllowed or Finding.NoName)) return false;

        Log.Write(finding == Finding.NoName ? "the driver's name went away with another adapter. The adapter is restarted to get it"
            : "the driver does not let openvpn.exe open the adapter. The adapter gets an access list for it");
        try { Restart(adapter, finding == Finding.NotAllowed ? AccessList : null); }
        catch (Win32Exception e)
        {
            Log.Write(e.ToString());
            throw new RefusedException("adapter_not_usable", $"Windows error {e.NativeErrorCode}");
        }
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (OpenAsOpenVpn(adapter) == 0 && IsName(OpenNameAsOpenVpn()) && NetworkInterface.GetAllNetworkInterfaces().Any(found => Guid.Parse(found.Id) == adapter)) return true;
            if (stop.WaitOne(250)) return true;
        }
        throw new RefusedException("adapter_not_usable", finding == Finding.NoName ? "the driver does not get its name back" : "the access list has no effect");
    }

    /// The driver lets one program at a time into each adapter and says "denied" to the next, whoever it is. So a refusal is only one of rights if SYSTEM gets in right after
    /// it, several times in a row: another program that comes and goes would have to hit every one of these moments.
    /// <param name="byName">Opens the driver's name.</param>
    /// <param name="waits">For a moment. True when there is no more time.</param>
    internal static Finding Judge(Func<int> asOpenVpn, Func<int> byName, Func<int> asSystem, Func<bool> waits)
    {
        const int needed = 4, most = 20;
        var inARow = 0;
        for (var attempt = 0; ; attempt++)
        {
            var error = asOpenVpn();
            if (error == 0) return IsName(byName()) ? Finding.Fine : Finding.NoName;
            if (error != AccessDenied)
            {
                // OpenVPN says itself what is wrong then.
                Log.Write($"the adapter cannot be opened yet: error {error}");
                return Finding.NotThere;
            }
            inARow = asSystem() == 0 ? inARow + 1 : 0;
            if (inARow == needed) return Finding.NotAllowed;
            // Our own last session may have ended a moment ago, so there is some patience.
            if (attempt >= most && inARow == 0) return Finding.InUse;
            if (waits()) return Finding.Stopped;
        }
    }

    /// As OpenVPN judges it: "denied" means that the adapter with the name is in use, which can be another one than ours.
    private static bool IsName(int error) => error is 0 or AccessDenied;

    /// Another program's installer can move the adapter to its own driver after ours has looked at it.
    public static void CheckDriver(Guid adapter) => CheckDriver(AdapterDevice.Of(adapter)?.Version, LoadedVersion());

    /// <param name="written">What Windows has written down for the adapter.</param>
    /// <param name="loaded">What runs: another one while Windows waits for a restart, for example.</param>
    internal static void CheckDriver(Version? written, Version? loaded)
    {
        Version[] known = [.. new[] { written, loaded }.OfType<Version>()];
        if (known.Length == 0) throw new RefusedException("driver_not_supported", "ovpn-dco without a version");
        if (known.FirstOrDefault(version => !AdapterDevice.IsUsable(version)) is { } bad) throw new RefusedException("driver_not_supported", $"ovpn-dco {bad}");
    }

    /// Asks the driver itself, as OpenVPN does, not the files. It answers everybody while any adapter is there. Null when it does not.
    internal static Version? LoadedVersion()
    {
        const uint read = 0x80000000, existing = 3, getVersion = 0x22 << 16 | 8 << 2;
        using var handle = Win32.CreateFileW(@"\\.\ovpn-dco-ver", read, 0, IntPtr.Zero, existing, 0, IntPtr.Zero);
        var numbers = new int[3];
        return !handle.IsInvalid && Native.DeviceIoControl(handle, getVersion, IntPtr.Zero, 0, numbers, sizeof(int) * numbers.Length, out _, IntPtr.Zero) && numbers.All(number => number >= 0)
            ? new(numbers[0], numbers[1], numbers[2]) : null;
    }

    /// Opens it as openvpn.exe does, with the same rights, and closes it.
    internal static int OpenAsOpenVpn(Guid adapter) => AsOpenVpn(() => Open(adapter));

    private static int OpenNameAsOpenVpn() => AsOpenVpn(OpenName);

    private static int AsOpenVpn(Func<int> open)
    {
        using var token = LowRights.CreateToken();
        return WindowsIdentity.RunImpersonated(token, open);
    }

    /// The error of Windows, or 0. As `tun_try_open_device` in OpenVPN's tun.c.
    internal static int Open(Guid adapter)
    {
        const int notFound = 2;
        return PathOf(adapter) is { } path ? Open(path) : notFound;
    }

    internal static int OpenName() => Open(@"\\.\ovpn-dco");

    private static int Open(string path)
    {
        const uint readAndWrite = 0xC0000000, existing = 3, system = 0x4, overlapped = 0x40000000;
        using var handle = Win32.CreateFileW(path, readAndWrite, 0, IntPtr.Zero, existing, system | overlapped, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    /// What OpenVPN opens, or null while the driver does not run.
    internal static string? PathOf(Guid adapter)
    {
        if (AdapterDevice.Of(adapter)?.Instance is not { } instance) return null;
        var kind = new Guid("cac88484-7515-4c03-82e6-71a87abac361"); // GUID_DEVINTERFACE_NET
        var list = new char[4096];
        if (Native.CM_Get_Device_Interface_ListW(ref kind, instance, list, list.Length, 0) != 0) return null;
        return new string(list).Split('\0').FirstOrDefault(path => path.EndsWith(@"\ovpn-dco", StringComparison.OrdinalIgnoreCase));
    }

    /// Stops and starts this one adapter. The others with its driver go on.
    /// <param name="list">Null: it keeps the one it has. Otherwise it gets the same two settings as in the driver's own file from 2.8.6 on. Windows keeps them for
    /// this device, and uses them when it starts.</param>
    internal static void Restart(Guid adapter, string? list)
    {
        const uint characteristics = 0x1B, accessList = 0x18, changeSettings = 0x12;
        const int invalidHandle = -1;
        // Without it, Windows would not look at the list for a name below the device, and OpenVPN opens such a name.
        const int secureOpen = 0x100;
        var instance = AdapterDevice.Of(adapter)?.Instance ?? throw new Win32Exception(2);
        var devices = Native.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        Win32.Check(devices != invalidHandle);
        try
        {
            var device = new Native.DeviceInfo { Size = Marshal.SizeOf<Native.DeviceInfo>() };
            Win32.Check(Native.SetupDiOpenDeviceInfoW(devices, instance, IntPtr.Zero, 0, ref device));
            if (list != null)
            {
                Win32.Check(Native.SetupDiSetDeviceRegistryPropertyW(devices, ref device, characteristics, BitConverter.GetBytes(secureOpen), sizeof(int)));
                var text = System.Text.Encoding.Unicode.GetBytes(list + '\0');
                Win32.Check(Native.SetupDiSetDeviceRegistryPropertyW(devices, ref device, accessList, text, text.Length));
            }
            var restart = new Native.PropertyChange { HeaderSize = 8, Function = changeSettings, Change = 3, Scope = 2 };
            Win32.Check(Native.SetupDiSetClassInstallParamsW(devices, ref device, ref restart, Marshal.SizeOf(restart)));
            Win32.Check(Native.SetupDiCallClassInstaller(changeSettings, devices, ref device));
        }
        finally { Native.SetupDiDestroyDeviceInfoList(devices); }
    }
}
