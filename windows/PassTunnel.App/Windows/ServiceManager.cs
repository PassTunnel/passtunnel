using System.Runtime.InteropServices;

namespace PassTunnel.App.Windows;

/// Asks Windows whether the service is installed. Every user may.
internal static class ServiceManager
{
    public static bool IsInstalled()
    {
        const uint connect = 0x1, queryStatus = 0x4;
        const int doesNotExist = 1060;
        var manager = OpenSCManagerW(null, null, connect);
        if (manager == 0) return true;
        var service = OpenServiceW(manager, "PassTunnel", queryStatus);
        // With any other error it is there, and this user may not ask.
        var isInstalled = service != 0 || Marshal.GetLastPInvokeError() != doesNotExist;
        if (service != 0) CloseServiceHandle(service);
        CloseServiceHandle(manager);
        return isInstalled;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint manager, string name, uint access);

    [DllImport("advapi32")]
    private static extern bool CloseServiceHandle(nint handle);
}
