using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;

namespace PassTunnel.App.Windows;

/// Empties the clipboard after a while, as the app does, although `passtunnel code -c` and `passtunnel copy` are long over then. A second
/// `passtunnel` without a window stays for that. What it needs to know the text again comes through a pipe: every program of this user can read a command line.
internal static class ClipboardHelper
{
    public const string Argument = "--empty-clipboard";
    private const int HashLength = 32;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// The part that puts it there. First the other program, so that nothing stays on the clipboard if that cannot be started.
    /// <returns>False if nothing was copied.</returns>
    public static bool Copy(string secret, int seconds)
    {
        try
        {
            var name = $"PassTunnel.Clipboard.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
            using var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            if (!LeftBehind.Start(Environment.ProcessPath!, $"{Argument} {name}")) return false;
            using var limit = new CancellationTokenSource(Patience);
            pipe.WaitForConnectionAsync(limit.Token).GetAwaiter().GetResult();
            var clipboard = new WindowsClipboard();
            if (clipboard.Put(secret, isSecret: true) is not byte[] put) return false;
            var what = new byte[HashLength + sizeof(int)];
            put.CopyTo(what, 0);
            BinaryPrimitives.WriteInt32LittleEndian(what.AsSpan(HashLength), seconds);
            try
            {
                pipe.WriteAsync(what, limit.Token).AsTask().GetAwaiter().GetResult();
                pipe.WaitForPipeDrain();
                return true;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                clipboard.Clear(put);
                return false;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException) { return false; }
    }

    /// The part that stays.
    public static int Run(string name)
    {
        var what = new byte[HashLength + sizeof(int)];
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.In, PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            pipe.Connect(Patience);
            pipe.ReadExactly(what);
        }
        // It copied nothing.
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return 1; }
        Thread.Sleep(TimeSpan.FromSeconds(Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(what.AsSpan(HashLength)), 1, 600)));
        var clipboard = new WindowsClipboard();
        // Another program can have it open. Five minutes, because nobody else takes the secret away again.
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (clipboard.Clear(what[..HashLength])) return 0;
            Thread.Sleep(1000);
        }
        return 1;
    }
}
