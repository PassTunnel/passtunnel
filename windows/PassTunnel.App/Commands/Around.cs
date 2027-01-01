using System.Net;
using PassTunnel.App.Live;

namespace PassTunnel.App.Commands;

/// Everything a command needs from outside, so that the checks can give it something else.
/// <param name="Library">Only loaded by a command that needs it: `version` and `help` also work without the file.</param>
/// <param name="Hello">Windows Hello, for protected profiles.</param>
/// <param name="Copy">Puts a secret on the clipboard, which is emptied after so many seconds. False if either cannot be done.</param>
/// <param name="UpdateWaits">For this program to end, as for every one of PassTunnel. Only one that would run for long has to ask.</param>
/// <param name="UpdateRuns">Then such a one must not begin: it would be in the way of the files.</param>
/// <param name="Cancel">Ctrl-C.</param>
internal sealed record Around(
    IFiles Files, IProtector Protector, Lazy<Library> Library, IService Service, TimeProvider Time, ITerminal Terminal, IOpenApp App, IHello Hello,
    Func<string, int, bool> Copy, IComputer Computer, string Version, string AppPath, Func<bool> UpdateWaits, Func<bool> UpdateRuns, CancellationToken Cancel);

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

    /// Null if nothing comes.
    /// <param name="isShown">What is typed can be seen.</param>
    Task<string?> Ask(string question, bool isShown = false);

    /// Whether the input is a file or another program, and all of it. Null if that is longer than any secret.
    bool HasInput { get; }
    Task<byte[]?> ReadInput();

    /// What has come since the last time, or as soon as there is anything. Null when there will be nothing more.
    Task<byte[]?> ReadSome();

    /// The same two for a command that must go on when nobody reads what it says. It uses nothing else then.
    (ILines Output, ILines Errors) Behind();
}

/// Lines that are written as fast as somebody reads them, while the command goes on. They end with "\n" alone.
internal interface ILines
{
    void Add(string line);

    /// Nobody reads any more, or not nearly fast enough.
    bool IsGone { get; }

    /// Nothing comes after this. Done when all is written.
    Task End();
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

/// What Windows knows of this PC and its networks. Nothing of it needs administrator rights.
internal interface IComputer
{
    /// "10.0.26100"
    string WindowsVersion { get; }

    /// Whether there is a way out of this PC, apart from the VPN's own. Null if Windows does not say.
    bool? IsOnline { get; }

    /// Which way Windows would send something to this address now. Null if there is none.
    /// <exception cref="System.ComponentModel.Win32Exception">Windows does not say.</exception>
    Route? RouteTo(IPAddress address);

    /// <exception cref="System.Net.Sockets.SocketException">There is no such name.</exception>
    Task<IReadOnlyList<IPAddress>> Resolve(string name, CancellationToken stop);

    /// The time server that Windows is set up with, and how far its clock is ahead of the one here.
    /// <exception cref="IOException">There is no answer that can be used.</exception>
    Task<(string Server, TimeSpan Ahead)> AskTime(CancellationToken stop);
}

/// <param name="Adapter">As Windows shows it to people.</param>
/// <param name="Addresses">Of this adapter.</param>
/// <param name="IsTunnel">Of a VPN, of PassTunnel or of another program.</param>
internal sealed record Route(string Adapter, IReadOnlyList<IPAddress> Addresses, bool IsTunnel, IPAddress? Gateway, IPAddress Destination, int PrefixLength);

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
        "input_required" or "cancelled" or "auth_cancelled" or "auth_unavailable" => 4,
        "helper_not_installed" or "helper_unavailable" => 5,
        "connect_failed" or "server_unreachable" or "credentials_rejected" or "credentials_missing" or "other_vpn_active" or "destination_changed" => 6,
        "timeout" => 7,
        _ => 1
    };

    public const int Interrupted = 130;
}
