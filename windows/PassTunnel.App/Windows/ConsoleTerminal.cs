using System.Runtime.InteropServices;
using System.Text;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

internal sealed class ConsoleTerminal : ITerminal
{
    public TextWriter Output => Console.Out;
    public TextWriter Errors => Console.Error;
    public bool ShowsOutput => !Console.IsOutputRedirected;

    /// Also not if nobody would see the question. It would wait for ever.
    public bool CanAsk => !Console.IsInputRedirected && !Console.IsErrorRedirected;

    public bool HasInput => Console.IsInputRedirected;

    public Task<byte[]?> ReadInput() => Task.Run(() =>
    {
        const int longest = 64 * 1024;
        var input = SecretBytes.New(longest + 1);
        using var stream = Console.OpenStandardInput();
        var length = stream.ReadAtLeast(input, input.Length, throwOnEndOfStream: false);
        try { return length > longest ? null : SecretBytes.Copy(input.AsSpan(0, length)); }
        finally { SecretBytes.Wipe(input); }
    });

    private Stream? input;

    public Task<byte[]?> ReadSome() => Task.Run(() =>
    {
        const int standardInput = -10;
        if (input == null)
        {
            input = Console.OpenStandardInput();
            // A library that Windows loads later can ask what kind of input there is, and gets no answer as long as somebody reads from a pipe. So only this
            // stream knows it from here on.
            SetStdHandle(standardInput, 0);
        }
        var part = new byte[64 * 1024];
        try { return input.Read(part) is > 0 and var length ? part[..length] : null; }
        catch (IOException) { return null; }
    });

    /// Not by `Console.Out`: whoever ends the program would wait for a line that nobody reads.
    public (ILines Output, ILines Errors) Behind() =>
        (new LinesBehind(Console.OpenStandardOutput(), mayLeaveOut: false), new LinesBehind(Console.OpenStandardError(), mayLeaveOut: true));

    /// Key by key, because Windows shows a line while it is typed.
    public Task<string?> Ask(string question, bool isShown = false)
    {
        Errors.Write(question);
        if (isShown) return Task.Run(Console.ReadLine);
        return Task.Run(() =>
        {
            var typed = new StringBuilder();
            try
            {
                while (true)
                {
                    var key = Console.ReadKey(intercept: true);
                    if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n') break;
                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (typed.Length > 0) typed.Length -= typed.Length > 1 && char.IsSurrogatePair(typed[^2], typed[^1]) ? 2 : 1;
                    }
                    else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
                }
            }
            // The terminal was closed.
            catch (Exception e) when (e is IOException or InvalidOperationException) { return null; }
            Errors.WriteLine();
            return typed.ToString();
        });
    }

    [DllImport("kernel32")] private static extern bool SetStdHandle(int which, nint handle);
}
