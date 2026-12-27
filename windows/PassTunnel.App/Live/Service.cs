using System.ComponentModel;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

public interface IService
{
    /// The caller wipes the request.
    /// <param name="isUnwanted">As in `PipeClient.Send`.</param>
    /// <exception cref="ServiceFailure">There is no reply.</exception>
    Task<Reply> Send(Request request, Func<bool>? isUnwanted = null);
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

public sealed class PipeService(Func<bool> isInstalled) : IService
{
    public async Task<Reply> Send(Request request, Func<bool>? isUnwanted = null)
    {
        // Not on the caller's thread: opening the pipe can take a while when the service is busy.
        Reply reply;
        try { reply = await Task.Run(() => PipeClient.Send(request, isUnwanted)); }
        catch (Exception e) { throw Explain(e, isInstalled); }
        return Refusal(reply) is { } refusal ? throw refusal : reply;
    }

    /// Of a user who may not ask for anything. The service has not looked into the request then.
    internal static ServiceFailure? Refusal(Reply reply) => reply.Code switch
    {
        "not_a_member" => new(ServiceState.NoAccess, false),
        "membership_unknown" or "restricted_client" => new(null, false, reply.Code),
        _ => null
    };

    /// `PipeClient.Send` says which of its exceptions come before anything was sent. With every other, the service may have the request.
    internal static ServiceFailure Explain(Exception e, Func<bool> isInstalled)
    {
        const int fileNotFound = 2, accessDenied = 5;
        return e switch
        {
            Win32Exception { NativeErrorCode: fileNotFound } => new(isInstalled() ? ServiceState.NotRunning : ServiceState.NotInstalled, false),
            Win32Exception { NativeErrorCode: accessDenied } => new(ServiceState.NoAccess, false),
            Win32Exception => new(null, false),
            RefusedException { Reply.Code: "no_pipe_for_new_members" } refused => new(ServiceState.Limited, false, refused.Reply.Code),
            RefusedException { Reply.Code: "server_not_trusted" } refused => new(null, false, refused.Reply.Code),
            RefusedException { Reply.Code: PipeClient.Unwanted } => new(null, false),
            _ => new(null, true)
        };
    }
}
