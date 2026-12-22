using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PassTunnel.App.Windows;

/// The group whose members may use the service.
internal static class ServiceGroup
{
    /// As the service and the installer have it.
    private const string Name = "PassTunnel Users";

    /// Whether the user, or a group the user is in, is a member. What the user has signed in with can be older than that.
    public static bool HasUser()
    {
        if (NetLocalGroupGetMembers(null, Name, 0, out var members, -1, out var count, out _, 0) != 0) return false;
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            for (var i = 0; i < count; i++)
            {
                var member = new SecurityIdentifier(Marshal.ReadIntPtr(members, i * nint.Size));
                if (member == user.User || user.Groups?.Contains(member) == true) return true;
            }
            return false;
        }
        finally { _ = NetApiBufferFree(members); }
    }

    /// With level 0, `members` is an array of pointers to security identifiers.
    [DllImport("netapi32", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string name, uint level, out nint members, int size, out uint count, out uint total, nint resume);

    [DllImport("netapi32")]
    private static extern int NetApiBufferFree(nint buffer);
}
