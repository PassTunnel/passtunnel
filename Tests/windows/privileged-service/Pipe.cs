using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.WindowsPrototype;

internal static class Pipe
{
    /// Windows lets only administrators and SYSTEM create names below this prefix.
    public const string Name = @"ProtectedPrefix\Administrators\PassTunnelPrototype";

    /// Members of this local group may use the service. Only an administrator can change it.
    public const string Group = "PassTunnel Prototype Users";

    public const uint RejectRemoteClients = 0x8;

    /// Read and write, but not FILE_CREATE_PIPE_INSTANCE, which GENERIC_WRITE would include.
    private const uint ClientAccess = 0x0012019B;

    private const int ErrorPipeBusy = 231;

    /// Owner SYSTEM, which a standard user cannot give to a pipe of their own: the client checks it.
    public static string SecurityFor(SecurityIdentifier group) =>
        $"O:SYG:SYD:P(D;;GA;;;NU)(D;;GA;;;AN)(A;;GA;;;SY)(A;;0x{ClientAccess:X};;;{group.Value})";

    public static NamedPipeServerStream CreateInstance(string name, string sddl, uint mode, bool first)
    {
        const uint duplex = 0x3, overlapped = 0x40000000, firstInstance = 0x00080000;
        Native.Check(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, IntPtr.Zero));
        try
        {
            var security = new Native.SecurityAttributes
            {
                Length = Marshal.SizeOf<Native.SecurityAttributes>(), SecurityDescriptor = descriptor
            };
            var handle = Native.CreateNamedPipeW(
                $@"\\.\pipe\{name}", duplex | overlapped | (first ? firstInstance : 0), mode, 255, 65536, 65536, 0, ref security);
            Native.Check(!handle.IsInvalid);
            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            Native.LocalFree(descriptor);
        }
    }

    /// The server may learn who the client is, but not act as the client.
    public static NamedPipeClientStream Open(
        string name, string server = ".", TokenImpersonationLevel level = TokenImpersonationLevel.Identification)
    {
        const uint openExisting = 3, overlapped = 0x40000000, qosPresent = 0x00100000;
        var flags = overlapped | qosPresent | ((uint)level - 1) << 16;
        for (var attempt = 0; ; attempt++)
        {
            var handle = Native.CreateFileW($@"\\{server}\pipe\{name}", ClientAccess, 0, IntPtr.Zero, openExisting, flags, IntPtr.Zero);
            var error = Marshal.GetLastPInvokeError();
            if (!handle.IsInvalid)
                return new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
            if (error != ErrorPipeBusy || attempt == 100) throw new Win32Exception(error);
            Thread.Sleep(20);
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
    public static string ClientSid(NamedPipeServerStream pipe)
    {
        const uint tokenQuery = 0x8;
        _ = Prelinked.Value;
        var thread = Native.GetCurrentThread();
        if (!Native.ImpersonateNamedPipeClient(pipe.SafePipeHandle)) throw new RefusedException("unidentified_client");
        bool opened;
        SafeAccessTokenHandle token;
        try
        {
            opened = Native.OpenThreadToken(thread, tokenQuery, true, out token);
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
            return identity.User.Value;
        }
    }
}

/// Accepts clients until the service stops. Clients are handled side by side, each with its own deadline.
internal sealed class PipeServer(SessionManager sessions, string sddl) : IDisposable
{
    private const int MaxClients = 64;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    private int clients;

    /// Created with the server, so that a name somebody else already has stops the service from starting.
    private NamedPipeServerStream listener = Pipe.CreateInstance(Pipe.Name, sddl, Pipe.RejectRemoteClients, first: true);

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
            listener = Pipe.CreateInstance(Pipe.Name, sddl, Pipe.RejectRemoteClients, first: false);
            if (hasLeft) await client.DisposeAsync();
            else _ = Task.Run(() => Handle(client, stop), CancellationToken.None);
        }
    }

    public void Dispose() => listener.Dispose();

    private async Task Handle(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using var _ = pipe;
        try
        {
            if (Interlocked.Increment(ref clients) > MaxClients) return;
            Reply reply;
            try
            {
                Request request;
                using (var deadline = Deadline(stop)) request = await Frame.Read<Request>(pipe, deadline.Token);
                reply = await sessions.Handle(Pipe.ClientSid(pipe), request);
            }
            catch (RefusedException e) { reply = e.Reply; }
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
            Interlocked.Decrement(ref clients);
        }
    }

    private static CancellationTokenSource Deadline(CancellationToken stop)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        source.CancelAfter(IoTimeout);
        return source;
    }
}

internal static class PipeClient
{
    public static async Task<Reply> Send(Request request, TokenImpersonationLevel level = TokenImpersonationLevel.Identification)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var pipe = Pipe.Open(Pipe.Name, level: level);
        // Before anything is sent: a profile holds a private key.
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (owner is not SecurityIdentifier sid || !sid.IsWellKnown(WellKnownSidType.LocalSystemSid))
            throw new RefusedException("server_not_trusted", $"the pipe belongs to {owner}");
        await Frame.Write(pipe, request, deadline.Token);
        return await Frame.Read<Reply>(pipe, deadline.Token);
    }
}
