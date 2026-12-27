using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PassTunnel.ServiceClient;

/// <summary>The app's side of the pipe. One connection per request.</summary>
public static class PipeClient
{
    /// Windows lets only administrators and SYSTEM create names below this prefix.
    internal const string PipeName = @"ProtectedPrefix\Administrators\PassTunnel";

    /// Until the next sign-in, Windows does not know a user as a member of the group who was added to it since the last one, and refuses the first
    /// pipe. At this one the service itself looks who is in the group.
    internal const string NewMembersPipeName = @"ProtectedPrefix\Administrators\PassTunnelNewMembers";

    /// <summary>How long the service lets a connect take.</summary>
    public const int ConnectSeconds = 60;

    /// <summary>The code of the <see cref="RefusedException"/> for a request that nobody wanted any more when the pipe was open.</summary>
    public const string Unwanted = "unwanted";

    /// Read and write, but not FILE_CREATE_PIPE_INSTANCE, which GENERIC_WRITE would include.
    internal const uint Access = 0x0012019B;

    /// <summary>Sends a request and waits for the reply; <c>connect</c> replies when the tunnel is up or has failed.</summary>
    /// <param name="isUnwanted">Asked on another thread, right before the request goes out: opening the pipe can take a while.</param>
    /// <exception cref="RefusedException"><c>server_not_trusted</c>: the pipe is not the service's. <c>no_pipe_for_new_members</c>: the service runs, but only
    /// takes requests of those who were members at their sign-in now. <see cref="Unwanted"/>. Nothing was sent.</exception>
    /// <exception cref="Win32Exception">The service does not run (2), or Windows lets this program not even ask (5).</exception>
    /// <exception cref="IOException">The service hung up, for example because this user has too many connections open.</exception>
    public static Task<Reply> Send(Request request, Func<bool>? isUnwanted = null) => Send(request, TokenImpersonationLevel.Identification, isUnwanted);

    /// <summary>Hands the service an installer that it is to start as administrator. Throws as <see cref="Send(Request)"/>.</summary>
    /// <param name="statement">The signed file about it.</param>
    /// <param name="inBackground">Whether the app is opened again without its window.</param>
    /// <param name="installer">Read only when the service wants it.</param>
    /// <returns>One of <see cref="UpdateCodes"/>, or why this user may not ask.</returns>
    public static Task<Reply> Update(byte[] statement, bool inBackground, Stream installer) =>
        Send(new Request("update", Statement: statement, Background: inBackground ? true : null), () => OpenService(TokenImpersonationLevel.Identification),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), TimeSpan.FromMinutes(10), installer);

    internal static Task<Reply> Send(Request request, TokenImpersonationLevel level, Func<bool>? isUnwanted = null) =>
        Send(request, () => OpenService(level), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), TimeSpan.FromSeconds(90), isUnwanted: isUnwanted);

    /// The checks have a pipe of their own.
    internal static Task<Reply> Send(Request request, TokenImpersonationLevel level, string name, SecurityIdentifier trusted, TimeSpan patience, Func<bool>? isUnwanted = null) =>
        Send(request, () => Open(name, level: level), trusted, patience, isUnwanted: isUnwanted);

    private static NamedPipeClientStream OpenService(TokenImpersonationLevel level) => OpenEither(name => Open(name, level: level));

    internal static T OpenEither<T>(Func<string, T> open)
    {
        const int notFound = 2, accessDenied = 5;
        try { return open(PipeName); }
        catch (Win32Exception e) when (e.NativeErrorCode == accessDenied) { /* The first one is there, but not for this user. */ }
        try { return open(NewMembersPipeName); }
        // The service goes on without this one and tries to get it back, so "not found" does not mean here that nothing runs.
        catch (Win32Exception e) when (e.NativeErrorCode == notFound) { throw new RefusedException("no_pipe_for_new_members"); }
    }

    private static async Task<Reply> Send(
        Request request, Func<NamedPipeClientStream> open, SecurityIdentifier trusted, TimeSpan patience, Stream? installer = null, Func<bool>? isUnwanted = null)
    {
        const int notConnected = 233;
        using var deadline = new CancellationTokenSource(patience);
        await using var pipe = open();
        // Before anything is sent: a request holds a private key and a password.
        IdentityReference? owner;
        try { owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)); }
        // The service has hung up already, as it does with too many at once. As an error of its own kind, because nothing was sent yet.
        catch (Exception e) when (e is InvalidOperationException or IOException) { throw new Win32Exception(notConnected, e.Message); }
        if (!trusted.Equals(owner))
            throw new RefusedException("server_not_trusted", $"the pipe belongs to {owner}");
        if (isUnwanted?.Invoke() == true) throw new RefusedException(Unwanted);
        await Frame.Write(pipe, request, deadline.Token);
        var reply = await Frame.Read<Reply>(pipe, deadline.Token);
        if (reply.Code != UpdateCodes.SendInstaller || installer == null) return reply;
        await installer.CopyToAsync(pipe, 64 * 1024, deadline.Token);
        return await Frame.Read<Reply>(pipe, deadline.Token);
    }

    /// The server may learn who the client is, but not act as the client.
    internal static NamedPipeClientStream Open(
        string name, string server = ".", TokenImpersonationLevel level = TokenImpersonationLevel.Identification)
    {
        const uint openExisting = 3, overlapped = 0x40000000, qosPresent = 0x00100000;
        const int errorPipeBusy = 231;
        var flags = overlapped | qosPresent | ((uint)level - 1) << 16;
        for (var attempt = 0; ; attempt++)
        {
            var handle = Win32.CreateFileW($@"\\{server}\pipe\{name}", Access, 0, IntPtr.Zero, openExisting, flags, IntPtr.Zero);
            var error = Marshal.GetLastPInvokeError();
            if (!handle.IsInvalid)
                return new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
            if (error != errorPipeBusy || attempt == 100) throw new Win32Exception(error);
            Thread.Sleep(20);
        }
    }
}
