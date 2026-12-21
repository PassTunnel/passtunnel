using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

internal static class Pipe
{
    /// Members of this local group may use the service. Only an administrator can change it.
    public const string Group = "PassTunnel Users";

    public const uint RejectRemoteClients = 0x8;

    /// Owner SYSTEM, which a standard user cannot give to a pipe of their own: the client checks it.
    public static string SecurityFor(SecurityIdentifier group) =>
        $"O:SYG:SYD:P(D;;GA;;;NU)(D;;GA;;;AN)(A;;GA;;;SY)(A;;0x{PipeClient.Access:X};;;{group.Value})";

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
    public static Caller Client(NamedPipeServerStream pipe)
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
            const int tokenSessionId = 12;
            var session = new byte[sizeof(uint)];
            Win32.Check(Native.GetTokenInformation(token, tokenSessionId, session, session.Length, out _));
            return new Caller(identity.User.Value, BitConverter.ToUInt32(session));
        }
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

/// Accepts clients until the service stops. Clients are handled side by side, each with its own deadline.
internal sealed class PipeServer(SessionManager sessions, string sddl) : IDisposable
{
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    private readonly Quota clients = new(perUser: 8, total: 64);

    /// Created with the server, so that a name somebody else already has stops the service from starting.
    private NamedPipeServerStream listener = Pipe.CreateInstance(PipeClient.PipeName, sddl, Pipe.RejectRemoteClients, first: true);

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
            listener = Pipe.CreateInstance(PipeClient.PipeName, sddl, Pipe.RejectRemoteClients, first: false);
            if (hasLeft) await client.DisposeAsync();
            else _ = Task.Run(() => Handle(client, stop), CancellationToken.None);
        }
    }

    public void Dispose() => listener.Dispose();

    private async Task Handle(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using var _ = pipe;
        string? user = null;
        try
        {
            user = Pipe.ProcessUser(pipe);
            if (user == null || !clients.TryTake(user))
            {
                user = null;
                return;
            }
            Reply reply;
            Request? request = null;
            try
            {
                using (var deadline = Deadline(stop)) request = await Frame.Read<Request>(pipe, deadline.Token);
                reply = await sessions.Handle(Pipe.Client(pipe), request);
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
        finally
        {
            if (user != null) clients.Return(user);
        }
    }

    private static CancellationTokenSource Deadline(CancellationToken stop)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        source.CancelAfter(IoTimeout);
        return source;
    }
}
