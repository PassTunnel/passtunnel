using System.ComponentModel;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

public interface IService
{
    /// The caller wipes the request.
    /// <exception cref="ServiceFailure">There is no reply.</exception>
    Task<Reply> Send(Request request);
}

/// <param name="state">What the user has to do something about, or null.</param>
/// <param name="mayHaveSent">Whether the service may have the request all the same.</param>
public sealed class ServiceFailure(ServiceState? state, bool mayHaveSent, string? code = null) : Exception(code ?? state?.ToString() ?? "no answer")
{
    public ServiceState? State => state;
    public bool MayHaveSent => mayHaveSent;

    /// As in a reply of the service, when there is a text for it.
    public string? Code => code;
}

/// <param name="isMember">Whether the user is in the service's group. Asked only when Windows refuses the user.</param>
public sealed class PipeService(Func<bool> isInstalled, Func<bool> isMember) : IService
{
    public async Task<Reply> Send(Request request)
    {
        // Not on the caller's thread: opening the pipe can take a while when the service is busy.
        try { return await Task.Run(() => PipeClient.Send(request)); }
        catch (Exception e) { throw Explain(e, isInstalled, isMember); }
    }

    /// `PipeClient.Send` says which of its exceptions come before anything was sent. With every other, the service may have the request.
    internal static ServiceFailure Explain(Exception e, Func<bool> isInstalled, Func<bool> isMember)
    {
        const int fileNotFound = 2, accessDenied = 5;
        return e switch
        {
            Win32Exception { NativeErrorCode: fileNotFound } => new(isInstalled() ? ServiceState.NotRunning : ServiceState.NotInstalled, false),
            Win32Exception { NativeErrorCode: accessDenied } => new(isMember() ? ServiceState.NeedsSignIn : ServiceState.NoAccess, false),
            Win32Exception => new(null, false),
            RefusedException { Reply.Code: "server_not_trusted" } refused => new(null, false, refused.Reply.Code),
            _ => new(null, true)
        };
    }
}
