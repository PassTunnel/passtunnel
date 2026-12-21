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

    /// <summary>How long the service lets a connect take.</summary>
    public const int ConnectSeconds = 60;

    /// Read and write, but not FILE_CREATE_PIPE_INSTANCE, which GENERIC_WRITE would include.
    internal const uint Access = 0x0012019B;

    /// <summary>Sends a request and waits for the reply; <c>connect</c> replies when the tunnel is up or has failed.</summary>
    /// <exception cref="RefusedException"><c>server_not_trusted</c>: the pipe is not the service's. Nothing was sent.</exception>
    /// <exception cref="Win32Exception">The service does not run (2), or this user may not use it (5).</exception>
    /// <exception cref="IOException">The service hung up, for example because this user has too many connections open.</exception>
    public static Task<Reply> Send(Request request) => Send(request, TokenImpersonationLevel.Identification);

    internal static Task<Reply> Send(Request request, TokenImpersonationLevel level) =>
        Send(request, level, PipeName, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), TimeSpan.FromSeconds(90));

    /// The checks have a pipe of their own.
    internal static async Task<Reply> Send(Request request, TokenImpersonationLevel level, string name, SecurityIdentifier trusted, TimeSpan patience)
    {
        using var deadline = new CancellationTokenSource(patience);
        await using var pipe = Open(name, level: level);
        // Before anything is sent: a request holds a private key and a password.
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        if (!trusted.Equals(owner))
            throw new RefusedException("server_not_trusted", $"the pipe belongs to {owner}");
        await Frame.Write(pipe, request, deadline.Token);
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
