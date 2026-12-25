using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App;

/// `passtunnel status` and `passtunnel list`, for people and, with `--json`, for programs (docs/WINDOWS_APP.md). They read the profiles and ask the
/// service, and change nothing. `passtunnel update` is in `UpdateCommand`.
internal static class CommandLine
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// `bin\passtunnel.exe` runs the same program as `PassTunnel.exe`, but from a console and one folder further down.
    public static bool IsMeant => string.Equals(
        Path.GetDirectoryName(Environment.ProcessPath), Path.Combine(AppContext.BaseDirectory, "bin"), StringComparison.OrdinalIgnoreCase);

    public static int Start(string[] args)
    {
        if (args is ["update", ..]) return Update(args);
        var (output, errors) = (new StringWriter(), new StringWriter());
        var exit = Run(args, () => new ProfileStore(new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(),
            new Library(new PassTunnelCore(Path.Combine(AppContext.BaseDirectory, Library.FileName)))),
            new PipeService(ServiceManager.IsInstalled), TimeProvider.System, output, errors,
            () => ReconnectRecord.Load(new DiskFiles(DiskFiles.DefaultRoot)), () => SignInRecord.Load(new DiskFiles(DiskFiles.DefaultRoot))).GetAwaiter().GetResult();
        // The code page is the terminal's, and stays after this program has ended.
        var before = Console.OutputEncoding;
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.Out.Write(output);
            Console.Error.Write(errors);
        }
        finally { Console.OutputEncoding = before; }
        return exit;
    }

    /// It takes a while, so what it says is shown at once.
    private static int Update(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, press) =>
        {
            press.Cancel = true;
            stop.Cancel();
        };
        var before = Console.OutputEncoding;
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            var updater = UpdateInstaller.OfThisBuild;
            return UpdateCommand.Run(args, updater, () => Preferences.Load(new DiskFiles(DiskFiles.DefaultRoot)).GetsBetas(updater.Own), new PipeService(ServiceManager.IsInstalled),
                TimeProvider.System, Console.Out, Console.Error, Ask, () => SingleInstance.LeaveForUpdate(DiskFiles.DefaultRoot), stop.Token).GetAwaiter().GetResult();
        }
        finally { Console.OutputEncoding = before; }

        static bool? Ask(string question)
        {
            if (Console.IsInputRedirected) return null;
            // Not into the output, which can go to a file.
            Console.Error.Write(question);
            return Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes";
        }
    }

    /// <returns>The exit code, as on the Mac (docs/CLI-JSON.md).</returns>
    internal static async Task<int> Run(string[] args, Func<ProfileStore> open, IService service, TimeProvider time,
        TextWriter output, TextWriter errors, Func<IReadOnlyList<ReconnectRecord>>? reconnects = null, Func<IReadOnlyList<SignInRecord>>? signIns = null)
    {
        var json = args.Contains("--json");
        int Error(int exit, string code, string message)
        {
            if (json) output.WriteLine(JsonSerializer.Serialize(new { error = new { code, message } }));
            else errors.WriteLine(message);
            return exit;
        }

        if (args is not (["list" or "status"] or ["list" or "status", "--json"]))
            return Error(2, "invalid_argument", $"Usage: passtunnel status|list [--json], or {UpdateCommand.Usage}");
        try
        {
            var store = open();
            store.Load();
            if (store.Damaged.Count != 0) errors.WriteLine("Some profiles could not be read.");
            var profiles = store.All;
            if (args[0] == "list")
            {
                if (json) output.WriteLine(JsonSerializer.Serialize(profiles.Select(p => new
                {
                    auto_reconnect = p.Reconnects, id = p.Id, name = p.Name, otp_mode = (string?)p.Data["otp_mode"],
                    password_mode = (string?)p.Data["password_mode"], type = TypeOf(p), username = p.UserName
                }), Json));
                else foreach (var p in profiles) output.WriteLine(Label(p));
            }
            else
            {
                Reply reply;
                try { reply = await TunnelStatus.Read(service, time).ConfigureAwait(false); }
                catch (ServiceFailure e) when (e.State == ServiceState.NoAccess)
                {
                    return Error(5, "helper_unavailable", "Access denied. Check membership in PassTunnel Users.");
                }
                catch (ServiceFailure e) when (e.State == ServiceState.NotInstalled)
                {
                    return Error(5, "helper_not_installed", "The PassTunnel service is not installed.");
                }
                catch (ServiceFailure e) when (e.State == ServiceState.NotRunning)
                {
                    return Error(5, "helper_unavailable", "The PassTunnel service is not running.");
                }
                catch (Exception) { return Unavailable(); }

                var rows = profiles.Select(p => (Profile: p, Status: TunnelStatus.For(p, reply), Reconnect: (ReconnectRecord?)null, SignIn: (SignInRecord?)null)).ToList();
                // Better no answer than a wrong "disconnected": there is a connection, but of no profile that is here.
                if (reply.Sessions is { Length: > 0 } sessions
                    ? !sessions.All(session => rows.Any(row => row.Profile.Id == session.ProfileId && row.Status.State == session.Code))
                    : reply.Code != "disconnected" && reply.LastEnd == null)
                    return Unavailable();
                var now = time.GetUtcNow();
                // The service knows of a connection better than the app's file, and a file of an app that has ended says nothing of what comes.
                foreach (var record in reconnects?.Invoke() ?? [])
                    if (record.IsAlive && rows.FindIndex(row => row.Profile.Id == record.Profile) is >= 0 and var at && rows[at].Status.State != "connected")
                        rows[at] = rows[at] with { Reconnect = record };
                // Before the service has the session of an AnyConnect server, only the app knows of the sign-in. What the service has heard since counts more.
                foreach (var record in signIns?.Invoke() ?? [])
                    if (rows.FindIndex(row => row.Profile.Id == record.Profile && row.Profile.IsAnyConnect) is >= 0 and var at && rows[at].Status is { State: "disconnected" } status
                        && !(status.LastEnd?.At > record.At) && (record.Failure != null || record.IsAlive))
                        rows[at] = rows[at] with { SignIn = record, Status = record.Failure == null ? status with { State = "connecting" } : status };
                if (json) output.WriteLine(JsonSerializer.Serialize(rows.Select(row => Report(row.Profile, row.Status, row.Reconnect, row.SignIn, now)), Json));
                else foreach (var (profile, status, reconnect, signIn) in rows) output.WriteLine(Describe(profile, status, reconnect, signIn, now));
            }
            if (!json && profiles.Count == 0) output.WriteLine("No profiles.");
            return 0;
        }
        catch (Exception) { return Error(1, "file_error", "Could not read PassTunnel profiles."); }

        int Unavailable() => Error(5, "helper_unavailable", "The PassTunnel service could not report the connection.");
    }

    private static string TypeOf(StoredProfile p) => p.IsAccount ? "code" : p.IsAnyConnect ? "anyconnect" : "openvpn";
    private static string Label(StoredProfile p) => $"{p.Id}  {new string(p.Name.Select(c => char.IsControl(c) ? ' ' : c).ToArray())}  {TypeOf(p)}";
    private static long? Duration(TunnelStatus s, DateTimeOffset now) =>
        s.Since is { } since ? Math.Max(0, (long)(now - since).TotalSeconds) : null;

    private static string Utc(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// Field by field, so that nothing else of a profile or a reply gets out: `Detail` can have the server's own words.
    private static object Report(StoredProfile p, TunnelStatus s, ReconnectRecord? r, SignInRecord? signIn, DateTimeOffset now) => new
    {
        auto_reconnect = p.Reconnects,
        connect_milliseconds = s.ConnectMilliseconds,
        duration_seconds = Duration(s, now),
        error = signIn is { Failure: { } wrong } ? wrong : FailureKindOf(s) is null or Cancelled ? null : s.LastEnd!.Reason ?? s.LastEnd.Code,
        failure = signIn is { Failure: { } failed } ? new
        {
            at = Utc(signIn.At), credentials_sent = signIn.Sent, kind = failed, server_cert = signIn.ServerCert
        } : FailureKindOf(s) is { } kind ? new
        {
            // The service only gets a session that came of a sign-in.
            at = Utc(s.LastEnd!.At), credentials_sent = s.LastEnd.SignInSent || p.IsAnyConnect, kind, server_cert = s.LastEnd.Server?.Pin
        } : null,
        id = p.Id,
        ip = s.Ip,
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
        { Reason: Reasons.KeyChanged } => "configuration",
        { SignInSent: false } end when Failures.IsNoAnswer(end.Code, end.Reason, false) => "unreachable",
        { Reason: Reasons.Timeout } => "timeout",
        _ => "failed"
    };

    private static string Describe(StoredProfile p, TunnelStatus s, ReconnectRecord? r, SignInRecord? signIn, DateTimeOffset now)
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
        if (signIn is { Failure: { } failed }) line += $"  sign-in failed {Utc(signIn.At)} ({failed})";
        if (s.LastEnd is { } end)
        {
            line += $"  last end {Utc(end.At)}  {end.Code}";
            if (end.Reason != null) line += $" ({end.Reason})";
            if (end.ConnectMilliseconds != null) line += $"  connected in {end.ConnectMilliseconds} ms";
        }
        return line;
    }
}
