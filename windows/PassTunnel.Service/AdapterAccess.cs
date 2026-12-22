using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Whether openvpn.exe, with its few rights, may open the adapter. From 2.8.6 on the driver brings an access list that lets everybody. An older one,
/// which another program can have brought, has none: then it depends on the computer, and on some only SYSTEM and administrators may. In that case the
/// service's own adapter gets a list, and no other adapter, no driver and no process gets more rights.
internal static class AdapterAccess
{
    /// SYSTEM and administrators everything, LOCAL SERVICE reads and writes, nobody else anything: narrower than the driver's own from 2.8.6 on.
    private const string AccessList = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)";
    private const int AccessDenied = 5;

    /// <returns>Whether the adapter was restarted.</returns>
    public static bool Ensure(Guid adapter)
    {
        // A new version of the driver, or another program's installer, can change it at any time. So it is tried before every session.
        if (OpenAsOpenVpn(adapter) is var error && error != AccessDenied)
        {
            if (error != 0) Log.Write($"the adapter cannot be opened yet: error {error}");
            return false;
        }
        // The driver lets one program in at a time and says "denied" to the next, whoever it is. Our own last one may have ended a moment ago.
        for (var attempt = 0; Open(adapter) != 0; attempt++)
        {
            if (attempt == 20) throw new RefusedException("adapter_in_use", TunnelAdapter.Name);
            Thread.Sleep(250);
        }
        if (OpenAsOpenVpn(adapter) == 0) return false;

        Log.Write("the driver does not let openvpn.exe open the adapter. The adapter gets an access list for it");
        try { SetAccessList(adapter, AccessList); }
        catch (Win32Exception e)
        {
            Log.Write(e.ToString());
            throw new RefusedException("adapter_not_usable", $"Windows error {e.NativeErrorCode}");
        }
        for (var attempt = 0; attempt < 60; attempt++, Thread.Sleep(250))
        {
            if (OpenAsOpenVpn(adapter) == 0 && NetworkInterface.GetAllNetworkInterfaces().Any(found => Guid.Parse(found.Id) == adapter)) return true;
        }
        throw new RefusedException("adapter_not_usable", "the access list has no effect");
    }

    /// Opens it as openvpn.exe does, with the same rights, and closes it.
    internal static int OpenAsOpenVpn(Guid adapter)
    {
        using var token = LowRights.CreateToken();
        return WindowsIdentity.RunImpersonated(token, () => Open(adapter));
    }

    /// The error of Windows, or 0. As `tun_try_open_device` in OpenVPN's tun.c.
    internal static int Open(Guid adapter)
    {
        const uint readAndWrite = 0xC0000000, existing = 3, system = 0x4, overlapped = 0x40000000;
        const int notFound = 2;
        if (PathOf(adapter) is not { } path) return notFound;
        using var handle = Win32.CreateFileW(path, readAndWrite, 0, IntPtr.Zero, existing, system | overlapped, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    /// What OpenVPN opens, or null while the driver does not run.
    internal static string? PathOf(Guid adapter)
    {
        if (InstanceOf(adapter) is not { } instance) return null;
        var kind = new Guid("cac88484-7515-4c03-82e6-71a87abac361"); // GUID_DEVINTERFACE_NET
        var list = new char[4096];
        if (Native.CM_Get_Device_Interface_ListW(ref kind, instance, list, list.Length, 0) != 0) return null;
        return new string(list).Split('\0').FirstOrDefault(path => path.EndsWith(@"\ovpn-dco", StringComparison.OrdinalIgnoreCase));
    }

    /// Windows' name for the device of an adapter, such as `ROOT\NET\0001`.
    private static string? InstanceOf(Guid adapter)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Network\{{4d36e972-e325-11ce-bfc1-08002be10318}}\{adapter:B}\Connection");
        return key?.GetValue("PnPInstanceId") as string;
    }

    /// The same two settings as in the driver's own file from 2.8.6 on, for this one device. Windows keeps them for it, and uses them when the device starts.
    internal static void SetAccessList(Guid adapter, string list)
    {
        const uint characteristics = 0x1B, accessList = 0x18, changeSettings = 0x12;
        const int invalidHandle = -1;
        // Without it, Windows would not look at the list for a name below the device, and OpenVPN opens such a name.
        const int secureOpen = 0x100;
        var instance = InstanceOf(adapter) ?? throw new Win32Exception(2);
        var devices = Native.SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        Win32.Check(devices != invalidHandle);
        try
        {
            var device = new Native.DeviceInfo { Size = Marshal.SizeOf<Native.DeviceInfo>() };
            Win32.Check(Native.SetupDiOpenDeviceInfoW(devices, instance, IntPtr.Zero, 0, ref device));
            Win32.Check(Native.SetupDiSetDeviceRegistryPropertyW(devices, ref device, characteristics, BitConverter.GetBytes(secureOpen), sizeof(int)));
            var text = System.Text.Encoding.Unicode.GetBytes(list + '\0');
            Win32.Check(Native.SetupDiSetDeviceRegistryPropertyW(devices, ref device, accessList, text, text.Length));
            // Stops and starts this device. The others with this driver go on.
            var restart = new Native.PropertyChange { HeaderSize = 8, Function = changeSettings, Change = 3, Scope = 2 };
            Win32.Check(Native.SetupDiSetClassInstallParamsW(devices, ref device, ref restart, Marshal.SizeOf(restart)));
            Win32.Check(Native.SetupDiCallClassInstaller(changeSettings, devices, ref device));
        }
        finally { Native.SetupDiDestroyDeviceInfoList(devices); }
    }
}
