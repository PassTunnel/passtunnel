using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PassTunnel.Setup;

/// The group whose members may use the service's pipe.
internal static class LocalGroup
{
    private const int NotFound = 1376, NotFoundEither = 2220, IsMemberAlready = 1378, IsNoMember = 1377;

    public static bool Exists
    {
        get
        {
            var error = Native.NetLocalGroupGetInfo(null, Setup.Group, 0, out var buffer);
            if (buffer != 0) Native.NetApiBufferFree(buffer);
            return error switch { 0 => true, NotFound or NotFoundEither => false, _ => throw Native.Failed("the group", error) };
        }
    }

    public static void Add()
    {
        var group = new Native.GroupInfo { Name = Setup.Group, Comment = "May connect VPNs with PassTunnel" };
        Check(Native.NetLocalGroupAdd(null, 1, ref group, 0));
    }

    public static void Remove() => Check(Native.NetLocalGroupDel(null, Setup.Group), NotFound, NotFoundEither);

    public static bool Contains(string sid) => Members.Any(member => member.Sid == sid);

    /// An account that was deleted stays in the group as a number.
    public static bool HasKnownMembers => Members.Any(member => member.IsKnown);

    private static List<(string Sid, bool IsKnown)> Members
    {
        get
        {
            const int isDeleted = 6, isInvalid = 7, isUnknown = 8;
            Check(Native.NetLocalGroupGetMembers(null, Setup.Group, 1, out var members, -1, out var count, out _, 0));
            try
            {
                var found = new List<(string, bool)>();
                for (var i = 0; i < count; i++)
                {
                    var member = Marshal.PtrToStructure<Native.GroupMember>(members + i * Marshal.SizeOf<Native.GroupMember>());
                    found.Add((new SecurityIdentifier(member.Sid).Value, member.Kind is not (isDeleted or isInvalid or isUnknown)));
                }
                return found;
            }
            finally { if (members != 0) Native.NetApiBufferFree(members); }
        }
    }

    public static void AddMember(string sid) => WithSid(sid, pointer => Native.NetLocalGroupAddMembers(null, Setup.Group, 0, ref pointer, 1), IsMemberAlready);
    public static void RemoveMember(string sid) => WithSid(sid, pointer => Native.NetLocalGroupDelMembers(null, Setup.Group, 0, ref pointer, 1), IsNoMember);

    private static void WithSid(string sid, Func<nint, int> call, int isFine)
    {
        var identifier = new SecurityIdentifier(sid);
        var bytes = new byte[identifier.BinaryLength];
        identifier.GetBinaryForm(bytes, 0);
        var memory = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Check(call(memory), isFine);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static void Check(int error, params int[] isFine)
    {
        if (error != 0 && !isFine.Contains(error)) throw Native.Failed("the group", error);
    }
}
