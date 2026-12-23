using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PassTunnel.Service;

/// Who may use the service: the members the local group has now. A token only has the groups of the moment its user signed in, so it knows
/// neither who was added since nor who was removed.
internal static class Membership
{
    /// Only an administrator can change it.
    public const string Group = "PassTunnel Users";

    private const string LocalSystem = "S-1-5-18";
    private static int lastError;

    /// Whether this user is a member, or a group is that Windows put the user in at the sign-in. For the second only the token can tell: the members of
    /// a group of a domain are known to its server, which is often reached through the VPN alone.
    public static bool Has(IReadOnlySet<string> members, Caller caller) =>
        caller.User == LocalSystem || members.Contains(caller.User) || caller.Groups.Any(members.Contains);

    /// The security identifiers of the members, or null if Windows does not say.
    public static IReadOnlySet<string>? Read()
    {
        const int noGroup = 2220, noAlias = 1376, noLimit = -1;
        var error = Native.NetLocalGroupGetMembers(null, Group, 0, out var members, noLimit, out var count, out _, 0);
        try
        {
            if (error is noGroup or noAlias) return new HashSet<string>();
            // Once, because everybody who is signed in can make the service ask.
            if (Interlocked.Exchange(ref lastError, error) != error && error != 0) Log.Write($"the members of the group: error {error}");
            if (error != 0) return null;
            return Enumerable.Range(0, count).Select(i => new SecurityIdentifier(Marshal.ReadIntPtr(members, i * nint.Size)).Value).ToHashSet();
        }
        finally { if (members != 0) _ = Native.NetApiBufferFree(members); }
    }
}
