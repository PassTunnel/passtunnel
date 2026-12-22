using System.ComponentModel;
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

    /// The first instance of a pipe. By Microsoft's documentation the name can still be there after a service that was killed: it stays as long as a client of that one keeps
    /// its end open, and with `first` Windows would refuse until then. So that one is used again, but only if it is the service's.
    ///
    /// The owner and the access list belong to the pipe and not to the instance, and come from whoever made the first one. If they are the
    /// same as those of a pipe made here and now, then SYSTEM made it, and nobody but SYSTEM can add an instance and wait for clients there. Which
    /// program of SYSTEM it was, this does not say. Nor does it keep out an administrator who gives a pipe to SYSTEM on purpose, and who can
    /// change this service as well.
    /// <exception cref="Win32Exception">Also if the pipe is somebody else's.</exception>
    public static NamedPipeServerStream Take(string name, string sddl)
    {
        const int accessDenied = 5;
        try { return CreateInstance(name, sddl, RejectRemoteClients, first: true); }
        catch (Win32Exception e) when (e.NativeErrorCode == accessDenied) { /* The name is there. */ }
        var pipe = CreateInstance(name, sddl, RejectRemoteClients, first: false);
        try
        {
            // Compared with a real one, because Windows does not keep the list as it is written above.
            using var ours = CreateInstance($"{name}-{Guid.NewGuid():N}", sddl, RejectRemoteClients, first: true);
            if (!Security(pipe).AsSpan().SequenceEqual(Security(ours))) throw new Win32Exception(accessDenied);
        }
        catch
        {
            HangUp(pipe);
            throw;
        }
        Log.Write($"{name}: the pipe of an earlier service is used again");
        return pipe;
    }

    /// Owner, group, access list and integrity label.
    private static byte[] Security(NamedPipeServerStream pipe)
    {
        const uint what = 0x1 | 0x2 | 0x4 | 0x10;
        _ = Native.GetKernelObjectSecurity(pipe.SafePipeHandle, what, [], 0, out var size);
        var descriptor = new byte[size];
        Win32.Check(Native.GetKernelObjectSecurity(pipe.SafePipeHandle, what, descriptor, size, out _));
        return descriptor;
    }

    /// To close our end is not enough: an instance stays as long as either end is open, and the client decides about its own. Only once it is
    /// disconnected does the client's handle hold nothing any more. What the client has not read yet is lost.
    public static void HangUp(NamedPipeServerStream pipe)
    {
        // Without `NamedPipeServerStream.Disconnect`, which refuses when a client came while nobody waited for one any more.
        try { _ = Native.DisconnectNamedPipe(pipe.SafePipeHandle); }
        catch (ObjectDisposedException) { }
        pipe.Dispose();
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

/// Accepts clients on one pipe until the service stops. Clients are handled side by side, each with its own deadline. Whatever goes wrong with the
/// pipe is tried again: it must end neither the service nor a tunnel.
/// <param name="group">The one whose members may use the service.</param>
/// <param name="clients">Windows sets no limit to the instances of a pipe, and each takes memory of the system. With this there is never more than
/// one besides those that are counted.</param>
internal sealed class PipeServer(SessionManager sessions, string name, string sddl, string group, Quota clients) : IDisposable
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5), Pause = TimeSpan.FromSeconds(5), LastReplies = TimeSpan.FromSeconds(1);

    private NamedPipeServerStream? listener;

    /// Every client's, until it is hung up.
    private readonly HashSet<NamedPipeServerStream> open = [];

    /// For a service that must not start without this pipe. Otherwise `Run` does it, and goes on trying.
    /// <exception cref="Win32Exception">The name is somebody else's.</exception>
    public void Start() => listener = Pipe.Take(name, sddl);

    public async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                listener ??= await Obtain(() => Pipe.Take(name, sddl), Pause, text => Log.Write($"{name}: {text}"), stop);
                await Accept(listener, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                Log.Write($"{name}: {e}");
                if (listener is { } broken) Pipe.HangUp(broken);
                listener = null;
                try { await Task.Delay(Pause, stop); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// Tries until it works, and says each reason once.
    internal static async Task<T> Obtain<T>(Func<T> take, TimeSpan pause, Action<string> say, CancellationToken stop)
    {
        for (var said = 0; ;)
        {
            stop.ThrowIfCancellationRequested();
            try { return take(); }
            catch (Win32Exception e)
            {
                if (e.NativeErrorCode != said) say($"error {e.NativeErrorCode}, tried again until it works");
                said = e.NativeErrorCode;
            }
            await Task.Delay(pause, stop);
        }
    }

    private async Task Accept(NamedPipeServerStream client, CancellationToken stop)
    {
        var hasLeft = false;
        try { await client.WaitForConnectionAsync(stop); }
        catch (IOException) { hasLeft = true; }
        lock (open) open.Add(client);
        listener = null;
        // The next instance exists before this one can close: the name is never free, and still ours. If there is none, `Run` looks for one.
        try { listener = Pipe.CreateInstance(name, sddl, Pipe.RejectRemoteClients, first: false); }
        catch (Win32Exception e) { Log.Write($"{name}: no other instance, error {e.NativeErrorCode}"); }
        // Counted here and not side by side, so that there are never more instances than the quota has.
        if (hasLeft || Count(client) is not { } user) HangUp(client);
        else _ = Task.Run(() => Handle(client, user, stop), CancellationToken.None);
    }

    /// After `Run`. A client can still get its last reply. Then the names are free, whatever clients keep open: otherwise the next service would find them taken.
    public void Dispose()
    {
        if (listener is { } waiting) Pipe.HangUp(waiting);
        listener = null;
        for (var end = Environment.TickCount64 + (long)LastReplies.TotalMilliseconds; Environment.TickCount64 < end; Thread.Sleep(20))
            lock (open)
                if (open.Count == 0) return;
        NamedPipeServerStream[] left;
        lock (open) left = [.. open];
        foreach (var pipe in left) HangUp(pipe);
    }

    private void HangUp(NamedPipeServerStream pipe)
    {
        Pipe.HangUp(pipe);
        lock (open) open.Remove(pipe);
    }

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
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The client left or took too long, or the service stops. A session it started goes on.
        }
        catch (Exception e)
        {
            Log.Write($"client: {e}");
        }
        finally
        {
            // Before it no longer counts.
            HangUp(pipe);
            clients.Return(user);
        }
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
