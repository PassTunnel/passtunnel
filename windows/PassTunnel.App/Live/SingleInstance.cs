using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace PassTunnel.App.Live;

/// One app for each user, whatever session it runs in. The file that only one process can have open decides; the pipe only tells the first
/// app to show its window, to end for an update, or what the command line does. Another user can reach neither: the file is in this user's folder, and the
/// pipe checks who is at the other end.
public sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3), Moment = TimeSpan.FromMilliseconds(50);

    private readonly FileStream file;
    private readonly CancellationTokenSource stop = new();

    /// What the pipe can say. After `End` come two bytes with a length, and so many bytes of text: see `CommandNews`.
    private const byte Show = 1, Leave = 2, Look = 3, End = 4;

    private SingleInstance(FileStream file, string pipe, Action onSecond, Action? onUpdate, Action<CommandNews>? onCommand)
    {
        this.file = file;
        _ = Task.Run(() => Listen(pipe, onSecond, onUpdate, onCommand, stop.Token));
    }

    /// It has nothing of the user in it, because every user can list the pipes.
    internal static string PipeOf(string folder) =>
        "PassTunnel." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..16];

    /// Null when the app runs already. Then that one was told to show its window, unless this one would show none either.
    /// <param name="onSecond">Called on any thread when the app is started again.</param>
    /// <param name="onUpdate">Called on any thread when an installer waits for the app to end.</param>
    /// <param name="onCommand">Called on any thread when the command line has something to say.</param>
    public static SingleInstance? Start(string folder, Action onSecond, Action? onUpdate = null, bool isInBackground = false, Action<CommandNews>? onCommand = null)
    {
        Directory.CreateDirectory(folder);
        var pipe = PipeOf(folder);
        FileStream file;
        for (var start = Stopwatch.GetTimestamp(); ; Thread.Sleep(Moment))
        {
            try
            {
                file = new FileStream(Path.Combine(folder, "running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException)
            {
                // An app has it until it ends, and listens. `IsRunning` has it for a moment only, which can be a long one on a slow computer.
                if (!isInBackground && Tell(pipe, [Show], Moment) || Stopwatch.GetElapsedTime(start) >= Patience) return null;
            }
        }
        return new SingleInstance(file, pipe, onSecond, onUpdate, onCommand);
    }

    /// Whether an app of this user runs, in any session.
    public static bool IsRunning(string folder)
    {
        try
        {
            using var file = new FileStream(Path.Combine(folder, "running"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return false; }
        catch (IOException) { return true; }
    }

    /// If one runs.
    public static void LeaveForUpdate(string folder)
    {
        if (IsRunning(folder)) Tell(PipeOf(folder), [Leave]);
    }

    /// If one runs. It does not matter to the command line whether that worked.
    public static void Tell(string folder, CommandNews news)
    {
        if (!IsRunning(folder)) return;
        var text = Encoding.UTF8.GetBytes($"{news.Profile}\n{news.Sessions}\n{news.At?.UtcTicks}");
        Tell(PipeOf(folder), !news.IsEnd ? [Look] : [End, (byte)text.Length, checked((byte)(text.Length >> 8)), .. text]);
    }

    /// <param name="wait">For somebody who listens. The first app may only just have started.</param>
    private static bool Tell(string pipe, byte[] what, TimeSpan? wait = null)
    {
        try
        {
            // Whoever has the pipe may learn who this is, but not act as this user: the owner is only checked after the connection is made.
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            client.Connect(wait ?? Patience);
            // On Windows a write ends when the other side reads. One that hangs, or has only taken the name, never does.
            using var limit = new CancellationTokenSource(Patience);
            client.WriteAsync(what, limit.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        // It is about to end, or hangs.
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or OperationCanceledException) { return false; }
    }

    private static async Task Listen(string name, Action onSecond, Action? onUpdate, Action<CommandNews>? onCommand, CancellationToken stop)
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
                if (await pipe.ReadAsync(what, limit.Token) == 1)
                    switch (what[0])
                    {
                        case Leave:
                            onUpdate?.Invoke();
                            break;
                        case Look:
                            onCommand?.Invoke(new());
                            break;
                        case End:
                            var length = new byte[2];
                            await pipe.ReadExactlyAsync(length, limit.Token);
                            var text = new byte[length[0] | length[1] << 8];
                            await pipe.ReadExactlyAsync(text, limit.Token);
                            if (Encoding.UTF8.GetString(text).Split('\n') is [var profile, var sessions, var at])
                                onCommand?.Invoke(new(IsEnd: true, profile, sessions, long.TryParse(at, out var ticks) ? new DateTimeOffset(ticks, TimeSpan.Zero) : null));
                            break;
                        default:
                            onSecond();
                            break;
                    }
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

/// What `passtunnel` says to an app that runs. It never waits for an answer: the service knows what is connected, and both ask it.
/// <param name="IsEnd">The user wants the end of something, as with a click on "Disconnect". Otherwise there is a new connection, or one less.</param>
/// <param name="Profile">Which one it is about. Empty: all of them.</param>
/// <param name="Sessions">The connections that are to end, by `Reply.SessionId`, with a space between two.</param>
/// <param name="At">When the command asked the service which there are. Whatever the app has been doing since before then ends too, also a wait for a code or for
/// the next try, which the service knows nothing of. What somebody has begun after it goes on. Null: only the connections that are named.</param>
public sealed record CommandNews(bool IsEnd = false, string Profile = "", string Sessions = "", DateTimeOffset? At = null)
{
    public bool Names(string session) => Sessions.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(session);
}
