using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App;

/// `passtunnel status` and `passtunnel list`, for people and, with `--json`, for programs (docs/WINDOWS_APP.md). They read the profiles and ask the
/// service, and change nothing. `passtunnel update` is in `UpdateCommand`, and all the others in `Commands`.
internal static class CommandLine
{
    internal static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// `bin\passtunnel.exe` runs the same program as `PassTunnel.exe`, but from a console and one folder further down.
    public static bool IsMeant => string.Equals(
        Path.GetDirectoryName(Environment.ProcessPath), Path.Combine(AppContext.BaseDirectory, "bin"), StringComparison.OrdinalIgnoreCase);

    public static int Start(string[] args)
    {
        if (args is [ClipboardHelper.Argument, var pipe]) return ClipboardHelper.Run(pipe);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, press) =>
        {
            // The second one ends the program, whatever it does.
            press.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        };
        // The code page is the terminal's, and stays after this program has ended.
        var before = Console.OutputEncoding;
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var files = new DiskFiles(DiskFiles.DefaultRoot);
            var around = new Around(
                files, new Dpapi(), new(() => new Library(new PassTunnelCore(Path.Combine(AppContext.BaseDirectory, Library.FileName)))), new PipeService(ServiceManager.IsInstalled),
                TimeProvider.System, new ConsoleTerminal(), new OpenApp(DiskFiles.DefaultRoot), new WindowsHello(), ClipboardHelper.Copy, new Computer(), UpdateInstaller.OfThisBuild.Own.ToString(),
                Path.Combine(AppContext.BaseDirectory, "PassTunnel.exe"), () => new UpdateInstaller() is { WaitsForApp: true, Last.ExitCode: null }, () => UpdateInstaller.IsAtWork, stop.Token);
            return OneThread.Run(() => Runner.Run(args, around, Environment.GetEnvironmentVariable, Update));
        }
        finally { Console.OutputEncoding = before; }
    }

    private static Task<int> Update(Invocation asked, Around from)
    {
        var updater = UpdateInstaller.OfThisBuild;
        string[] args = ["update", .. asked.Check ? ["--check"] : (string[])[], .. asked.Yes ? ["--yes"] : (string[])[], .. asked.Json ? ["--json"] : (string[])[]];
        return UpdateCommand.Run(args, updater, () => Preferences.Load(from.Files).GetsBetas(updater.Own), from.Service, from.Time, from.Terminal.Output, from.Terminal.Errors, Ask,
            () => SingleInstance.LeaveForUpdate(DiskFiles.DefaultRoot), from.Cancel);

        bool? Ask(string question)
        {
            if (asked.NoInput || !from.Terminal.CanAsk) return null;
            // Not into the output, which can go to a file.
            Console.Error.Write(question);
            return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
        }
    }

    /// <param name="only">The id of a profile that there is: `status` of that one alone.</param>
    /// <param name="standard">That of the default profile.</param>
    /// <returns>The exit code, as on the Mac (docs/CLI-JSON.md).</returns>
    internal static async Task<int> Run(string[] args, Func<ProfileStore> open, IService service, TimeProvider time,
        TextWriter output, TextWriter errors, Func<IReadOnlyList<ReconnectRecord>>? reconnects = null, string? only = null, string? standard = null)
    {
        var json = args.Contains("--json");
        int Error(int exit, string code, string message)
        {
            if (json) output.WriteLine(JsonSerializer.Serialize(new { error = new { code, message } }));
            else errors.WriteLine(message);
            return exit;
        }

        try
        {
            var store = open();
            store.Load();
            if (store.Damaged.Count != 0) errors.WriteLine(SomeDamaged);
            var profiles = store.All;
            if (args[0] == "list")
            {
                if (json) output.WriteLine(JsonSerializer.Serialize(profiles.Select(p => Summary(p, p.Id == standard)), Json));
                else foreach (var p in profiles) output.WriteLine(Label(p) + (p.Id == standard ? "  default" : ""));
            }
            else
            {
                Reply reply;
                try { reply = await TunnelStatus.Read(service, time).ConfigureAwait(false); }
                catch (Exception e)
                {
                    var problem = Explain(e);
                    return Error(problem.Exit, problem.Code, problem.Message);
                }

                var rows = profiles.Select(p => (Profile: p, Status: TunnelStatus.For(p, reply), Reconnect: (ReconnectRecord?)null)).ToList();
                // Better no answer than a wrong "disconnected": there is a connection, but of no profile that is here.
                if (reply.Sessions is { Length: > 0 } sessions
                    ? !sessions.All(session => rows.Any(row => row.Profile.Id == session.ProfileId && row.Status.State == session.Code))
                    : reply.Code != "disconnected" && reply.LastEnd == null)
                    return Error(5, "helper_unavailable", NoReport);
                var now = time.GetUtcNow();
                // The service knows of a connection better than the app's file, and a file of an app that has ended says nothing of what comes.
                foreach (var record in reconnects?.Invoke() ?? [])
                    if (record.IsAlive && rows.FindIndex(row => row.Profile.Id == record.Profile) is >= 0 and var at && rows[at].Status.State != "connected")
                        rows[at] = rows[at] with { Reconnect = record };
                if (only != null && rows.Find(row => row.Profile.Id == only) is { Profile: not null } one)
                {
                    output.WriteLine(json ? JsonSerializer.Serialize(Report(one.Profile, one.Status, one.Reconnect, now, one.Profile.Id == standard), Json) : Describe(one.Profile, one.Status, one.Reconnect, now));
                    return one.Status.State == "connected" ? 0 : 3;
                }
                if (json) output.WriteLine(JsonSerializer.Serialize(rows.Select(row => Report(row.Profile, row.Status, row.Reconnect, now, row.Profile.Id == standard)), Json));
                else foreach (var (profile, status, reconnect) in rows) output.WriteLine(Describe(profile, status, reconnect, now));
            }
            if (!json && profiles.Count == 0) output.WriteLine("No profiles.");
            return 0;
        }
        catch (Exception) { return Error(1, "file_error", NoProfiles); }
    }

    internal const string NoProfiles = "Could not read PassTunnel profiles.", SomeDamaged = "Some profiles could not be read.";
    private const string NoReport = "The PassTunnel service could not report the connection.";

    /// Why the service does not say what is connected.
    internal static CommandProblem Explain(Exception e) => (e as ServiceFailure)?.State switch
    {
        ServiceState.NoAccess => new("helper_unavailable", OwnToken.IsRemote
            ? "Access denied. The PassTunnel service does not answer over SSH or another remote shell. Use a terminal on the desktop of this PC."
            : "Access denied. Check membership in PassTunnel Users."),
        ServiceState.NotInstalled => new("helper_not_installed", "The PassTunnel service is not installed."),
        ServiceState.NotRunning => new("helper_unavailable", "The PassTunnel service is not running."),
        _ => new("helper_unavailable", NoReport)
    };

    internal static string TypeOf(StoredProfile p) => p.IsAccount ? "code" : "openvpn";
    private static string Label(StoredProfile p) => $"{p.Id}  {Plain.Harmless(p.Name)}  {TypeOf(p)}";
    private static long? Duration(TunnelStatus s, DateTimeOffset now) =>
        s.Since is { } since ? Math.Max(0, (long)(now - since).TotalSeconds) : null;

    private static string Utc(DateTimeOffset time) => Plain.Utc(time);

    /// `ProfileSummary` of docs/CLI-JSON.md.
    internal static object Summary(StoredProfile p, bool isDefault) => new
    {
        auto_reconnect = p.Reconnects, id = p.Id, is_default = isDefault, name = p.Name, otp_mode = (string?)p.Data["otp_mode"],
        password_mode = (string?)p.Data["password_mode"], @protected = p.IsProtected ? true : (bool?)null, require_auth = p.IsProtected ? "always" : null, type = TypeOf(p), username = p.UserName
    };

    /// Field by field, so that nothing else of a profile or a reply gets out: `Detail` can have the server's own words.
    internal static object Report(StoredProfile p, TunnelStatus s, ReconnectRecord? r, DateTimeOffset now, bool isDefault) => new
    {
        auto_reconnect = p.Reconnects,
        connect_milliseconds = s.ConnectMilliseconds,
        duration_seconds = Duration(s, now),
        error = FailureKindOf(s) is null or Cancelled ? null : s.LastEnd!.Reason ?? s.LastEnd.Code,
        failure = FailureKindOf(s) is { } kind ? new
        {
            at = Utc(s.LastEnd!.At), credentials_sent = s.LastEnd.SignInSent, kind
        } : null,
        id = p.Id,
        ip = s.Ip,
        is_default = isDefault,
        last_end = s.LastEnd is { } end ? new
        {
            at = Utc(end.At), code = end.Code, connect_milliseconds = end.ConnectMilliseconds, reason = end.Reason
        } : null,
        name = p.Name,
        next_try_at = r?.NextTryAt is { } next ? Utc(next) : null,
        reconnect = r == null ? null : new
        {
            attempt = r.Try, of = r.Of, phase = r.Phase, reason = r.Stopped, stopped_at = r.StoppedAt is { } stopped ? Utc(stopped) : null
        },
        since = s.Since is { } since ? Utc(since) : null,
        state = s.State,
        // Those that have failed. As on the Mac, only while it goes on.
        tries = r is null or { Phase: ReconnectRecord.GaveUp } ? (int?)null : r.Try - 1,
        type = TypeOf(p)
    };

    private const string Cancelled = "cancelled";

    /// Only of a connect that failed. What ended a connection that was up is in `last_end`.
    private static string? FailureKindOf(TunnelStatus s) => s.State != "disconnected" ? null : s.LastEnd switch
    {
        null or { ConnectMilliseconds: not null } => null,
        { Code: "disconnected" } => Cancelled,
        { Code: "sign_in_refused" } => "auth_rejected",
        { SignInSent: false } end when Failures.IsNoAnswer(end.Code, end.Reason, false) => "unreachable",
        { Reason: Reasons.Timeout } => "timeout",
        _ => "failed"
    };

    private static string Describe(StoredProfile p, TunnelStatus s, ReconnectRecord? r, DateTimeOffset now)
    {
        var line = $"{Label(p)}  {s.State}";
        if (s.Ip != null) line += $"  {s.Ip}";
        if (s.Since != null) line += $"  since {Utc(s.Since.Value)} ({Duration(s, now)} s)";
        if (s.ConnectMilliseconds != null) line += $"  connected in {s.ConnectMilliseconds} ms";
        if (r != null) line += r switch
        {
            { Phase: ReconnectRecord.GaveUp } => $"  stopped reconnecting {Utc(r.StoppedAt ?? now)} ({r.Stopped})",
            { Phase: ReconnectRecord.NoNetwork } => "  reconnecting when there is a network",
            { NextTryAt: { } next } => $"  reconnecting, try {r.Try} of {r.Of} at {Utc(next)}",
            _ => $"  reconnecting, try {r.Try} of {r.Of} now"
        };
        if (s.LastEnd is { } end)
        {
            line += $"  last end {Utc(end.At)}  {end.Code}";
            if (end.Reason != null) line += $" ({end.Reason})";
            if (end.ConnectMilliseconds != null) line += $"  connected in {end.ConnectMilliseconds} ms";
        }
        return line;
    }
}
