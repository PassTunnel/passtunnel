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

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafePipeHandle handle, uint code, IntPtr input, int inputSize, [Out] uint[] output, int outputSize, out int returned, IntPtr overlapped);

    /// <param name="denies">First makes the adapter one that only SYSTEM and administrators may open, as an older driver has it on some computers.</param>
    public static int Run(string name, bool denies)
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(found => found.Name == name);
        if (adapter == null)
        {
            Console.WriteLine($"no adapter {name}");
            return 1;
        }
        var id = Guid.Parse(adapter.Id);
        if (denies)
        {
            AdapterAccess.SetAccessList(id, "D:P(A;;GA;;;SY)(A;;GA;;;BA)");
            for (var i = 0; i < 40 && AdapterAccess.Open(id) != 0; i++) Thread.Sleep(250);
        }
        Console.WriteLine($"open={AdapterAccess.Open(id)}");
        Console.WriteLine($"list={AccessList(id)}");
        Console.WriteLine($"loaded={LoadedVersion()}");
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

    /// Asks the driver itself, not the files. It answers everybody while any adapter is there.
    private static string LoadedVersion()
    {
        const uint read = 0x80000000, existing = 3, getVersion = 0x22 << 16 | 8 << 2;
        using var handle = Win32.CreateFileW(@"\\.\ovpn-dco-ver", read, 0, IntPtr.Zero, existing, 0, IntPtr.Zero);
        if (handle.IsInvalid) return $"error {Marshal.GetLastPInvokeError()}";
        var numbers = new uint[3];
        return DeviceIoControl(handle, getVersion, IntPtr.Zero, 0, numbers, 12, out _, IntPtr.Zero) ? string.Join('.', numbers) : $"error {Marshal.GetLastPInvokeError()}";
    }
}
