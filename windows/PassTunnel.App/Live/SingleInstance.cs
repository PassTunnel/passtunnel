using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace PassTunnel.App.Live;

/// One app for each user, whatever session it runs in. The file that only one process can have open decides; the pipe only tells the first
/// app to show its window. Another user can reach neither: the file is in this user's folder, and the pipe checks who is at the other end.
public sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly FileStream file;
    private readonly CancellationTokenSource stop = new();

    private SingleInstance(FileStream file, string pipe, Action onSecond)
    {
        this.file = file;
        _ = Listen(pipe, onSecond, stop.Token);
    }

    /// Null when the app runs already. Then that one was told to show its window.
    /// <param name="onSecond">Called on any thread when the app is started again.</param>
    public static SingleInstance? Start(string folder, Action onSecond)
    {
        Directory.CreateDirectory(folder);
        // The name has nothing of the user in it, because every user can list the pipes.
        var pipe = "PassTunnel." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(folder))))[..16];
        FileStream file;
        try { file = new FileStream(Path.Combine(folder, "running"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            Tell(pipe);
            return null;
        }
        return new SingleInstance(file, pipe, onSecond);
    }

    private static void Tell(string pipe)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            // The first one may only just have started.
            client.Connect(Patience);
            client.WriteByte(1);
            client.Flush();
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { /* It is about to end. */ }
    }

    private static async Task Listen(string name, Action onSecond, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(
                    name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                // Somebody who connects and says nothing must not keep others from it.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(Patience);
                if (await pipe.ReadAsync(new byte[1], limit.Token) == 1) onSecond();
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500, CancellationToken.None); }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        file.Dispose();
    }
}
