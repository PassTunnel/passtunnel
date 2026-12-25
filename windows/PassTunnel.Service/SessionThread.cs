using System.Diagnostics;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// What the sessions of all kinds of tunnels have in common. A thread of its own does all of a session, so that a dead process is cleaned up without anybody asking.
internal abstract class SessionThread(string owner) : ISession
{
    protected static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(PipeClient.ConnectSeconds), LossTimeout = TimeSpan.FromSeconds(3);

    protected readonly ManualResetEvent stopRequested = new(false);
    private readonly Stopwatch connecting = new();
    private readonly TaskCompletionSource<Reply> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Reply> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? stopReason;
    private Exception? failure;

    public string Owner => owner;
    public virtual Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new Reply("connecting");

    public Task<Reply> Connected => connected.Task;
    public Task<Reply> Ended => ended.Task;

    public void RequestStop(string reason)
    {
        Interlocked.CompareExchange(ref stopReason, reason, null);
        stopRequested.Set();
    }

    /// For the threads that listen to a program. What goes wrong there because of a line ends this session, as on its own thread, and not the service with all of them.
    protected void Fail(Exception e)
    {
        if (Interlocked.CompareExchange(ref failure, e, null) != null) return;
        // Before the log: the session does not have to wait for that.
        stopRequested.Set();
        // Not its message, which can have the line.
        Log.Write($"{e.GetType()}\n{e.StackTrace}");
    }

    protected Reply Stopped => stopReason == null && failure is { } e ? new("internal_error", e.GetType().Name) : new("disconnected", Reason: stopReason);

    /// From the start of the process to its end, for whatever reason.
    protected abstract Reply Run();

    /// Everything the session has set and opened.
    protected abstract void CleanUp();
    protected abstract bool MaySignInBeSent { get; }

    /// What the app has given.
    protected abstract void Wipe();

    public void Start(Action<Reply> onEnd) => new Thread(() =>
    {
        connecting.Start();
        var end = Conclude(Run, CleanUp, () => MaySignInBeSent);
        Wipe();
        onEnd(end);
        connected.TrySetResult(end);
        ended.SetResult(end);
    }) { IsBackground = true }.Start();

    /// With the time that it took.
    protected void ComeUp(Reply reply) => connected.TrySetResult(reply with { Since = DateTimeOffset.UtcNow, ConnectMilliseconds = connecting.ElapsedMilliseconds });

    /// The sign at the very end: by it the setup sees that it is over.
    internal static void CleanUp(Action undo, Action closeLog, Action removeSign)
    {
        try { undo(); }
        finally
        {
            try { closeLog(); }
            finally { removeSign(); }
        }
    }

    /// However a session ends, its reply has the first reason, and says whether the sign-in was sent.
    internal static Reply Conclude(Func<Reply> run, Action cleanUp, Func<bool> maySignInBeSent)
    {
        var end = Try(run);
        var cleaned = Try(() => { cleanUp(); return end; });
        if (cleaned != end)
        {
            Log.Write($"cleanup: {cleaned}");
            if (end.Code != cleaned.Code) end = end with { Detail = $"{end.Detail}; {cleaned.Code} {cleaned.Detail}".TrimStart(' ', ';') };
        }
        return end with { SignInSent = maySignInBeSent() };

        static Reply Try(Func<Reply> action)
        {
            try { return action(); }
            catch (RefusedException e) { return e.Reply; }
            catch (System.ComponentModel.Win32Exception e)
            {
                Log.Write(e.ToString());
                return new Reply("internal_error", $"Windows error {e.NativeErrorCode}");
            }
            catch (Exception e)
            {
                Log.Write(e.ToString());
                return new Reply("internal_error", e.GetType().Name);
            }
        }
    }
}
