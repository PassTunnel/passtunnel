using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace PassTunnel.App.Live;

/// One app for each user, whatever session it runs in. The file that only one process can have open decides; the pipe only tells the first
/// app to show its window, or to end for an update. Another user can reach neither: the file is in this user's folder, and the pipe checks who is at the other end.
public sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly FileStream file;
    private readonly CancellationTokenSource stop = new();

    /// What the pipe can say.
    private const byte Show = 1, Leave = 2;

    private SingleInstance(FileStream file, string pipe, Action onSecond, Action? onUpdate)
    {
        this.file = file;
        _ = Task.Run(() => Listen(pipe, onSecond, onUpdate, stop.Token));
    }

    /// It has nothing of the user in it, because every user can list the pipes.
    internal static string PipeOf(string folder) =>
        "PassTunnel." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..16];

    /// Null when the app runs already. Then that one was told to show its window, unless this one would show none either.
    /// <param name="onSecond">Called on any thread when the app is started again.</param>
    /// <param name="onUpdate">Called on any thread when an installer waits for the app to end.</param>
    public static SingleInstance? Start(string folder, Action onSecond, Action? onUpdate = null, bool isInBackground = false)
    {
        Directory.CreateDirectory(folder);
        var pipe = PipeOf(folder);
        FileStream file;
        try { file = new FileStream(Path.Combine(folder, "running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            if (!isInBackground) Tell(pipe, Show);
            return null;
        }
        return new SingleInstance(file, pipe, onSecond, onUpdate);
    }

    /// If one runs.
    public static void LeaveForUpdate(string folder)
    {
        try { using var file = new FileStream(Path.Combine(folder, "running"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (IOException) { Tell(PipeOf(folder), Leave); }
    }

    private static void Tell(string pipe, byte what)
    {
        try
        {
            // Whoever has the pipe may learn who this is, but not act as this user: the owner is only checked after the connection is made.
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            // The first one may only just have started.
            client.Connect(Patience);
            // On Windows a write ends when the other side reads. One that hangs, or has only taken the name, never does.
            using var limit = new CancellationTokenSource(Patience);
            client.WriteAsync(new[] { what }, limit.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException) { /* It is about to end, or hangs. */ }
    }

    private static async Task Listen(string name, Action onSecond, Action? onUpdate, CancellationToken stop)
    {
        NamedPipeServerStream? pipe = null;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? next = null;
            try
            {
                pipe ??= Open(name);
                await pipe.WaitForConnectionAsync(stop);
                // Before this one is closed: the name must never be free for somebody else.
                next = Open(name);
                // Somebody who connects and says nothing must not keep others from it.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(Patience);
                var what = new byte[1];
                if (await pipe.ReadAsync(what, limit.Token) == 1) (what[0] == Leave ? onUpdate : onSecond)?.Invoke();
            }
            catch (OperationCanceledException) { }
            // Also when somebody else has the name. The app works without it, and gets it when it is free.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500, CancellationToken.None); }
            if (pipe != null) await pipe.DisposeAsync();
            pipe = next;
        }
        if (pipe != null) await pipe.DisposeAsync();
    }

    private static NamedPipeServerStream Open(string name) => new(
        name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public void Dispose()
    {
        stop.Cancel();
        file.Dispose();
    }
}
