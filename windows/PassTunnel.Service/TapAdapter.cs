using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.Service;

/// The adapter for AnyConnect: one of tap-windows6, which the installer makes for this service alone. libopenconnect cannot use one of ovpn-dco.
internal static class TapAdapter
{
    /// The installer's. Somebody can have renamed it since, so it is found by the record.
    public const string Name = AdapterDevice.TapName;
    private const string Driver = "TAP-Windows Adapter";

    /// The driver lets every account open its adapters. With this it is SYSTEM and administrators, and LOCAL SERVICE to read and write.
    private const string AccessList = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;LS)";

    /// <returns>Also the name it has now, by which the program opens it.</returns>
    public static (TunnelAdapter Adapter, string Name) FindIdle()
    {
        for (var attempt = 0; ; attempt++)
        {
            var adapter = Find(NetworkInterface.GetAllNetworkInterfaces().Select(found => (found.Id, found.Description, found)), TunnelAdapter.Recorded);
            if (TunnelAdapter.IsIdle(adapter))
            {
                var id = Guid.Parse(adapter.Id);
                Win32.Check(Native.ConvertInterfaceGuidToLuid(ref id, out var luid));
                return (new TunnelAdapter(luid, id), adapter.Name);
            }
            // Our own last session may have ended a moment ago.
            if (attempt == 20) throw new RefusedException("adapter_in_use", Name);
            Thread.Sleep(250);
        }
    }

    private static RefusedException Missing(string detail, string reason = Reasons.NotAdded) => new(ConnectCodes.AdapterMissing, detail, reason: reason);

    /// Why the installer has left none, by its record alone, or null. Asked again and again, so it does not look for the adapter.
    /// <param name="record">A value of the installer's record.</param>
    internal static string? Problem(Func<string, object?> record) =>
        // The word first, because a broken adapter that the installer could not remove is still in its record. One that is newer than this service means that installing again is all there is to try.
        record(AdapterDevice.TapProblem) is { } problem ? problem is AdapterDevice.OtherTapDriver ? Reasons.OtherDriver : Reasons.NotAdded
        : Recorded(record) == null ? Reasons.NotAdded : null;

    private static Guid? Recorded(Func<string, object?> record) => Guid.TryParse(record(AdapterDevice.TapRecord) as string, out var own) && own != Guid.Empty ? own : null;

    /// The one in the installer's record, whatever others are called.
    internal static T Find<T>(IEnumerable<(string Id, string Description, T Adapter)> all, Func<string, object?> record)
    {
        if (Problem(record) is { } problem) throw Missing(Name, problem);
        var own = Recorded(record);
        foreach (var (id, description, adapter) in all)
            if (Guid.TryParse(id, out var found) && found == own)
                return description.StartsWith(Driver) ? adapter : throw Missing($"{Name} has another driver");
        throw Missing(Name);
    }

    /// Only this driver has such a name.
    private static string PathOf(Guid adapter) => $@"\\.\Global\{adapter.ToString("B").ToUpperInvariant()}.tap";

    /// Before each session, because the list goes when the device starts again. The driver lets one program at a time in, so this also finds out whether another one is there.
    public static void Protect(Guid adapter)
    {
        const uint writeAccess = 0x40000, accessList = 4, existing = 3, system = 0x4, overlapped = 0x40000000;
        const int fileNotFound = 2, pathNotFound = 3;
        Win32.Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(AccessList, 1, out var descriptor, IntPtr.Zero));
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var device = Win32.CreateFileW(PathOf(adapter), writeAccess, 0, IntPtr.Zero, existing, system | overlapped, IntPtr.Zero);
                var error = Marshal.GetLastPInvokeError();
                if (!device.IsInvalid)
                {
                    if (!Native.SetKernelObjectSecurity(device, accessList, descriptor)) throw new RefusedException("adapter_not_usable", $"Windows error {Marshal.GetLastPInvokeError()}");
                    return;
                }
                if (error is fileNotFound or pathNotFound) throw Missing($"{Name}: its driver does not run");
                if (attempt == 8)
                {
                    Log.Write($"{Name} cannot be opened: error {error}");
                    throw new RefusedException("adapter_in_use", Name);
                }
                Thread.Sleep(250);
            }
        }
        finally { Native.LocalFree(descriptor); }
    }
}
