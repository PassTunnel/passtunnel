using System.Text;
using PassTunnel.App.Commands;

namespace PassTunnel.App.Windows;

internal sealed class ConsoleTerminal : ITerminal
{
    public TextWriter Output => Console.Out;
    public TextWriter Errors => Console.Error;
    public bool ShowsOutput => !Console.IsOutputRedirected;

    /// Also not if nobody would see the question. It would wait for ever.
    public bool CanAsk => !Console.IsInputRedirected && !Console.IsErrorRedirected;

    /// Key by key, because Windows shows a line while it is typed.
    public Task<string?> Ask(string question)
    {
        Errors.Write(question);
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
}
