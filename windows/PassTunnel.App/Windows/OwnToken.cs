using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PassTunnel.App.Windows;

/// What Windows says about the sign-in that this program runs with.
internal static class OwnToken
{
    /// Came over the network, as with SSH or remote PowerShell. The service refuses all of these.
    public static bool IsRemote
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var mine = WindowsIdentity.GetCurrent();
            return mine.Groups?.Contains(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)) == true;
        }
    }

    /// "Run as administrator", while the desktop of the same user is not. False when Windows does not make that difference.
    public static bool IsRaised
    {
        get
        {
            const int elevationType = 18, full = 2;
            using var mine = WindowsIdentity.GetCurrent();
            return GetTokenInformation(mine.AccessToken.DangerousGetHandle(), elevationType, out var type, sizeof(int), out _) && type == full;
        }
    }

    [DllImport("advapi32", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int kind, out int value, int size, out int needed);
}
