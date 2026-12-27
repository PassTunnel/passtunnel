using PassTunnel.App.Live;

namespace PassTunnel.App.Commands;

/// Everything a command needs from outside, so that the checks can give it something else.
/// <param name="Library">Only loaded by a command that needs it: `version` and `help` also work without the file.</param>
/// <param name="Copy">Puts a secret on the clipboard, which is emptied after so many seconds. False if either cannot be done.</param>
/// <param name="Cancel">Ctrl-C.</param>
internal sealed record Around(
    IFiles Files, IProtector Protector, Lazy<Library> Library, IService Service, TimeProvider Time, ITerminal Terminal, IOpenApp App,
    Func<string, int, bool> Copy, string Version, string AppPath, CancellationToken Cancel);

/// Who started the command: a person at a terminal, or another program.
internal interface ITerminal
{
    /// The result, and what else there is to say.
    TextWriter Output { get; }
    TextWriter Errors { get; }

    /// Whether a person reads the output, and not a file or a program.
    bool ShowsOutput { get; }

    /// Whether somebody can type an answer.
    bool CanAsk { get; }

    /// What is typed is not shown. Null if nothing comes.
    Task<string?> Ask(string question);
}

/// The app of this user, which can be open or not. No command depends on it: it hears what happens and can always ask the service itself.
internal interface IOpenApp
{
    bool IsRunning { get; }

    /// If it runs.
    Task Tell(CommandNews news);

    /// In the notification area, without a window.
    /// <returns>Why that is not possible here, as a sentence. Null when it was started.</returns>
    string? Open();
}

/// Why a command does not do what it was asked for, with the code and the exit code of docs/CLI-JSON.md.
internal sealed class CommandProblem(string code, string message) : Exception(message)
{
    public string Code => code;

    /// Of a connect, as `ConnectionFailure`.
    public object? Failure { get; init; }

    /// For a person only: what more there is to know, and what helps. The first can be somebody else's words.
    public string? Detail { get; init; }
    public string? Hint { get; init; }

    public int Exit => code switch
    {
        "invalid_argument" => 2,
        "profile_not_found" or "not_connected" => 3,
        "input_required" or "cancelled" => 4,
        "helper_not_installed" or "helper_unavailable" => 5,
        "connect_failed" or "server_unreachable" or "credentials_rejected" or "credentials_missing" or "other_vpn_active" or "destination_changed" => 6,
        "timeout" => 7,
        _ => 1
    };

    public const int Interrupted = 130;
}
