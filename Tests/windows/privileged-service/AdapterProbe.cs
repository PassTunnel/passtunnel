using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// What can be seen of an adapter with the driver ovpn-dco, for whoever runs this: may it be opened, with which list, and which driver is loaded.
internal static class AdapterProbe
{
    [DllImport("advapi32", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(SafePipeHandle handle, uint parts, byte[] descriptor, int size, out int needed);

    /// <param name="denies">First makes the adapter one that only SYSTEM and administrators may open, as an older driver has it on some computers.</param>
    /// <param name="holds">Keeps it open until this program is ended, as another OpenVPN does.</param>
    public static int Run(string name, bool denies, bool holds)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(found => found.Name == name);
        if (adapter == null)
        {
            Console.WriteLine($"no adapter {name}");
            return 1;
        }
        var id = Guid.Parse(adapter.Id);
        if (holds)
        {
            using var handle = Win32.CreateFileW(AdapterAccess.PathOf(id)!, 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            Console.WriteLine(handle.IsInvalid ? $"error {Marshal.GetLastPInvokeError()}" : "held");
            if (!handle.IsInvalid) Thread.Sleep(TimeSpan.FromMinutes(2));
            return 0;
        }
        if (denies)
        {
            AdapterAccess.Restart(id, "D:P(A;;GA;;;SY)(A;;GA;;;BA)");
            for (var i = 0; i < 40 && AdapterAccess.Open(id) != 0; i++) Thread.Sleep(250);
        }
        Console.WriteLine($"open={AdapterAccess.Open(id)}");
        // What OpenVPN asks first, to know whether there is a driver: 0 or 5 is yes.
        Console.WriteLine($"name={AdapterAccess.OpenName()}");
        Console.WriteLine($"list={AccessList(id)}");
        Console.WriteLine($"loaded={AdapterAccess.LoadedVersion()}");
        return 0;
    }

    /// Whether whoever runs this may open an adapter with the driver tap-windows6: "tap=0" is yes, 5 is no, 2 is that its device is not there.
    public static int OpenTap(string name)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(found => found.Name == name);
        using var handle = Win32.CreateFileW($@"\\.\Global\{adapter?.Id}.tap", 0xC0000000, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        Console.WriteLine($"tap={(handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0)}");
        return 0;
    }

    private static string AccessList(Guid id)
    {
        const uint readControl = 0x20000, existing = 3, ownerGroupAndList = 7;
        if (AdapterAccess.PathOf(id) is not { } path) return "no path";
        using var handle = Win32.CreateFileW(path, readControl, 0, IntPtr.Zero, existing, 0, IntPtr.Zero);
        if (handle.IsInvalid) return $"error {Marshal.GetLastPInvokeError()}";
        var bytes = new byte[8192];
        return GetKernelObjectSecurity(handle, ownerGroupAndList, bytes, bytes.Length, out _)
            ? new RawSecurityDescriptor(bytes, 0).GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access)
            : $"error {Marshal.GetLastPInvokeError()}";
    }
}
