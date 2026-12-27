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
