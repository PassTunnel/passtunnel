using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

internal static class Pipe
{
    public const uint RejectRemoteClients = 0x8;

    /// Owner SYSTEM, which a standard user cannot give to a pipe of their own: the client checks it.
    private static readonly string Common = "O:SYG:SYD:P(D;;GA;;;NU)(D;;GA;;;AN)(A;;GA;;;SY)";

    /// For who was in the group at the sign-in. Nobody else can even open this one, so nobody else can keep the members from it.
    public static string SecurityForMembers(string group) => $"{Common}(A;;0x{PipeClient.Access:X};;;{group})";

    /// For who was added since, whom Windows cannot tell from others by the token: everybody who is signed in at a screen or by Remote Desktop, but
    /// no service. The label keeps programs of low integrity out, as Windows does by itself, and from reading too. Opening it gives no
    /// right: who may ask for something is decided for each request (`SessionManager.Admit`).
    public static string SecurityForNewMembers { get; } = $"{Common}(A;;0x{PipeClient.Access:X};;;IU)S:(ML;;NWNR;;;ME)";

    public static NamedPipeServerStream CreateInstance(string name, string sddl, uint mode, bool first)
    {
        const uint duplex = 0x3, overlapped = 0x40000000, firstInstance = 0x00080000;
        Win32.Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, IntPtr.Zero));
        try
        {
            var security = new Native.SecurityAttributes
            {
                Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = descriptor
            };
            var handle = Native.CreateNamedPipeW(
                $@"\\.\pipe\{name}", duplex | overlapped | (first ? firstInstance : 0), mode, 255, 65536, 65536, 0, ref security);
            Win32.Check(!handle.IsInvalid);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            Native.LocalFree(descriptor);
        }
    }

    /// Under a client's identity the runtime could not load what the calls below need.
    private static readonly Lazy<bool> Prelinked = new(() =>
    {
        foreach (var name in new[] { nameof(Native.OpenThreadToken), nameof(Native.RevertToSelf) })
            Marshal.Prelink(typeof(Native).GetMethod(name)!);
        return true;
    });

    /// The user at the other end of the pipe. Only valid once a message was read from it.
    /// <param name="group">The one whose members may use the service.</param>
    public static Caller Client(NamedPipeServerStream pipe, string group)
    {
        _ = Prelinked.Value;
        var thread = Native.GetCurrentThread();
        if (!Native.ImpersonateNamedPipeClient(pipe.SafePipeHandle)) throw new RefusedException("unidentified_client");
        bool opened;
        SafeAccessTokenHandle token;
        try
        {
            opened = Native.OpenThreadToken(thread, Native.TokenQuery, true, out token);
        }
        finally
        {
            if (!Native.RevertToSelf()) Environment.FailFast("Cannot stop impersonating a client.");
        }
        using (token)
        {
            // A client that connected with the anonymous level gives the service no token to look at.
            if (!opened) throw new RefusedException("unidentified_client");
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            if (identity.IsAnonymous || identity.User == null) throw new RefusedException("unidentified_client");
            const int tokenGroups = 2, tokenSessionId = 12;
            var groups = Sids(Information(token, tokenGroups));
            return new Caller(
                identity.User.Value, BitConverter.ToUInt32(Information(token, tokenSessionId)),
                [.. groups.Where(found => (found.Attributes & (Enabled | DenyOnly)) == Enabled).Select(found => found.Sid)],
                IsRestricted(token) || groups.Any(found => found.Sid == group && (found.Attributes & DenyOnly) != 0));
        }
    }

    private const uint Enabled = 0x4, DenyOnly = 0x10;

    /// Whether the program has fewer rights than its user, as one in a sandbox. Windows looks at that when such a program opens a pipe that names
    /// the group. The look at the members of the group is about the user alone, so this has to be asked as well. Not meant is
    /// the usual program of an administrator, which Windows starts without the rights of one.
    private static bool IsRestricted(SafeAccessTokenHandle token)
    {
        const int tokenUser = 1, tokenRestrictedSids = 11, tokenIntegrityLevel = 25, tokenIsAppContainer = 29, medium = 0x2000;
        var level = SidAt(Information(token, tokenIntegrityLevel), 0).Sid;
        return (SidAt(Information(token, tokenUser), 0).Attributes & DenyOnly) != 0
            || BitConverter.ToUInt32(Information(token, tokenRestrictedSids)) != 0
            || BitConverter.ToUInt32(Information(token, tokenIsAppContainer)) != 0
            || uint.Parse(level[(level.LastIndexOf('-') + 1)..]) < medium;
    }

    /// Pinned, because what Windows writes has pointers into itself.
    private static byte[] Information(SafeAccessTokenHandle token, int kind)
    {
        _ = Native.GetTokenInformation(token, kind, [], 0, out var size);
        var value = GC.AllocateArray<byte>(Math.Max(size, sizeof(uint)), pinned: true);
        Win32.Check(Native.GetTokenInformation(token, kind, value, value.Length, out _));
        return value;
    }

    /// TOKEN_GROUPS on 64-bit Windows
    private static List<(string Sid, uint Attributes)> Sids(byte[] groups) =>
        [.. Enumerable.Range(0, BitConverter.ToInt32(groups)).Select(i => SidAt(groups, 8 + 16 * i))];

    /// SID_AND_ATTRIBUTES
    private static (string Sid, uint Attributes) SidAt(byte[] value, int offset)
    {
        var sid = new SecurityIdentifier((nint)BitConverter.ToInt64(value, offset)).Value;
        return (sid, BitConverter.ToUInt32(value, offset + 8));
    }

    /// The user of the process that opened the pipe, known before it says anything. Good enough to count connections
    /// and for nothing else: Windows can have given the process id to another process since. Null if it is gone.
    public static string? ProcessUser(NamedPipeServerStream pipe)
    {
        const uint queryLimitedInformation = 0x1000;
        if (!Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id)) return null;
        using var process = Native.OpenProcess(queryLimitedInformation, false, id);
        if (process.IsInvalid || !Native.OpenProcessToken(process, Native.TokenQuery, out var token)) return null;
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            return identity.User?.Value;
    }
}

/// Counts what each user has open, so that one user cannot take everybody's share.
internal sealed class Quota(int perUser, int total)
{
    private readonly Dictionary<string, int> open = [];

    public bool TryTake(string user)
    {
        lock (open)
        {
            var count = open.GetValueOrDefault(user);
            if (count >= perUser || open.Values.Sum() >= total) return false;
            open[user] = count + 1;
            return true;
        }
    }

    public void Return(string user)
    {
        lock (open)
            if (--open[user] == 0) open.Remove(user);
    }
}

/// Accepts clients on one pipe until the service stops. Clients are handled side by side, each with its own deadline.
/// <param name="group">The one whose members may use the service.</param>
/// <param name="clients">Fewer in all than Windows allows instances of a pipe, or a crowd could end the service.</param>
internal sealed class PipeServer(SessionManager sessions, string name, string sddl, string group, Quota clients) : IDisposable
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    /// Created with the server, so that a name somebody else already has stops the service from starting.
    private NamedPipeServerStream listener = Pipe.CreateInstance(name, sddl, Pipe.RejectRemoteClients, first: true);

    public async Task Run(CancellationToken stop)
    {
        while (true)
        {
            var hasLeft = false;
            try { await listener.WaitForConnectionAsync(stop); }
            catch (OperationCanceledException) { return; }
            catch (IOException) { hasLeft = true; }
            var client = listener;
            // The next instance exists before this one can close: the name is never free.
            listener = Pipe.CreateInstance(name, sddl, Pipe.RejectRemoteClients, first: false);
            // Counted here and not side by side, so that there are never more instances than the quota has.
            if (hasLeft || Count(client) is not { } user) await client.DisposeAsync();
            else _ = Task.Run(() => Handle(client, user, stop), CancellationToken.None);
        }
    }

    public void Dispose() => listener.Dispose();

    /// The user this client counts for, or null if it has to go.
    private string? Count(NamedPipeServerStream pipe)
    {
        try { return Pipe.ProcessUser(pipe) is { } user && clients.TryTake(user) ? user : null; }
        catch (Exception e)
        {
            Log.Write($"client: {e}");
            return null;
        }
    }

    private async Task Handle(NamedPipeServerStream pipe, string user, CancellationToken stop)
    {
        await using var _ = pipe;
        try
        {
            Reply reply;
            Request? request = null;
            try
            {
                (var caller, request) = await Receive(pipe, stop);
                reply = await sessions.Handle(caller, request);
            }
            catch (RefusedException e) { reply = e.Reply; }
            finally { request?.Wipe(); }
            using (var deadline = Deadline(CancellationToken.None))
            {
                await Frame.Write(pipe, reply, deadline.Token);
                // The client closes the pipe when it has the reply.
                await pipe.ReadAtLeastAsync(new byte[1], 1, throwOnEndOfStream: false, deadline.Token);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The client left, or took too long. A session it started goes on.
        }
        catch (Exception e)
        {
            Log.Write($"client: {e}");
        }
        finally { clients.Return(user); }
    }

    /// Reads the whole message in any case, because a client that is still writing would not get the refusal. But nothing looks into it before it
    /// is known that the client may ask for something.
    private async Task<(Caller, Request)> Receive(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var deadline = Deadline(stop);
        var message = await Frame.ReadMessage(pipe, deadline.Token);
        try
        {
            var caller = Pipe.Client(pipe, group);
            sessions.Admit(caller);
            return (caller, Frame.Parse<Request>(message));
        }
        finally { CryptographicOperations.ZeroMemory(message); }
    }

    private static CancellationTokenSource Deadline(CancellationToken stop)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        source.CancelAfter(IoTimeout);
        return source;
    }
}
