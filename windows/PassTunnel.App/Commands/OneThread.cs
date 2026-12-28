using System.Collections.Concurrent;

namespace PassTunnel.App.Commands;

/// What the window's thread is for the app: `Connector` relies on it that everything of it runs on one thread.
internal sealed class OneThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback, object?)> posted = [];

    public override void Post(SendOrPostCallback callback, object? state)
    {
        try { posted.Add((callback, state)); }
        // The command is done. A connection that it has made stays, and nobody looks after it here any more.
        catch (InvalidOperationException) { }
    }

    /// Runs `command` on this thread until it is done, and nothing after that.
    public static T Run<T>(Func<Task<T>> command)
    {
        var before = Current;
        var thread = new OneThread();
        SetSynchronizationContext(thread);
        try
        {
            var running = command();
            running.ContinueWith(_ => thread.posted.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            foreach (var (callback, state) in thread.posted.GetConsumingEnumerable())
            {
                callback(state);
                if (running.IsCompleted) break;
            }
            return running.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(before); }
    }
}

/// For a command that runs beside others in a process that stays, on the thread that they share. When it is done, nothing of it goes on, as if its process had
/// ended: the `Connector` of a connect would otherwise look after the connection, which is up to the app, and write down its end a second time.
internal sealed class UntilOver : SynchronizationContext
{
    private readonly SynchronizationContext thread;
    private Task? running;

    private UntilOver(SynchronizationContext thread) => this.thread = thread;

    public static Task<T> Run<T>(Func<Task<T>> command)
    {
        var thread = Current ?? throw new InvalidOperationException("there is no thread for it");
        var own = new UntilOver(thread);
        SetSynchronizationContext(own);
        try
        {
            var running = command();
            own.running = running;
            return running;
        }
        finally { SetSynchronizationContext(thread); }
    }

    public override void Post(SendOrPostCallback callback, object? state) => thread.Post(_ =>
    {
        if (running is { IsCompleted: true }) return;
        var before = Current;
        SetSynchronizationContext(this);
        try { callback(state); }
        finally { SetSynchronizationContext(before); }
    }, null);
}
