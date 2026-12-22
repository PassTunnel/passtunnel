using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App;

internal static class CommandLine
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static int Start(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        return Run(args, () => new ProfileStore(new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(),
            new Library(new PassTunnelCore(Path.Combine(AppContext.BaseDirectory, Library.FileName)))),
            new PipeService(ServiceManager.IsInstalled), TimeProvider.System, Console.Out, Console.Error).GetAwaiter().GetResult();
    }

    internal static async Task<int> Run(string[] args, Func<ProfileStore> open, IService service, TimeProvider time,
        TextWriter output, TextWriter errors)
    {
        var json = args.Contains("--json");
        int Error(int exit, string code, string message)
        {
            if (json) output.WriteLine(JsonSerializer.Serialize(new { error = new { code, message } }));
            else errors.WriteLine(message);
            return exit;
        }

        if (args is not (["list" or "status"] or ["list" or "status", "--json"]))
            return Error(2, "invalid_argument", "Usage: passtunnel status|list [--json]");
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
                    id = p.Id, name = p.Name, otp_mode = (string?)p.Data["otp_mode"],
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

                var rows = profiles.Select(p => (Profile: p, Status: TunnelStatus.For(p, reply))).ToList();
                if (reply.Code is "connecting" or "connected"
                    ? !rows.Any(row => row.Status.State == reply.Code)
                    : reply.Code != "disconnected" && reply.LastEnd == null)
                    return Unavailable();
                var now = time.GetUtcNow();
                if (json) output.WriteLine(JsonSerializer.Serialize(rows.Select(row => Report(row.Profile, row.Status, now)), Json));
                else foreach (var (profile, status) in rows) output.WriteLine(Describe(profile, status, now));
            }
            if (!json && profiles.Count == 0) output.WriteLine("No profiles.");
            return 0;
        }
        catch (Exception) { return Error(1, "file_error", "Could not read PassTunnel profiles."); }

        int Unavailable() => Error(5, "helper_unavailable", "The PassTunnel service could not report the connection.");
    }

    private static string TypeOf(StoredProfile p) => p.IsAccount ? "code" : "openvpn";
    private static string Label(StoredProfile p) => $"{p.Id}  {new string(p.Name.Select(c => char.IsControl(c) ? ' ' : c).ToArray())}  {TypeOf(p)}";
    private static long? Duration(TunnelStatus s, DateTimeOffset now) =>
        s.Since is { } since ? Math.Max(0, (long)(now - since).TotalSeconds) : null;

    private static string Utc(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    // No serialization of a stored profile or a pipe reply. In particular, Detail can contain arbitrary server text.
    private static object Report(StoredProfile p, TunnelStatus s, DateTimeOffset now) => new
    {
        connect_milliseconds = s.ConnectMilliseconds,
        duration_seconds = Duration(s, now),
        error = FailureKindOf(s) == null ? null : s.LastEnd!.Reason ?? s.LastEnd.Code,
        failure = FailureKindOf(s) is { } kind ? new
        {
            at = Utc(s.LastEnd!.At), credentials_sent = s.LastEnd.CredentialsSent, kind
        } : null,
        id = p.Id,
        ip = s.Ip,
        last_end = s.LastEnd is { } end ? new
        {
            at = Utc(end.At), code = end.Code, connect_milliseconds = end.ConnectMilliseconds, reason = end.Reason
        } : null,
        name = p.Name,
        since = s.Since is { } since ? Utc(since) : null,
        state = s.State,
        type = TypeOf(p)
    };

    // A drop after the tunnel came up is not a failed connect.
    private static string? FailureKindOf(TunnelStatus s) => s.State != "disconnected" ? null : s.LastEnd switch
    {
        null or { ConnectMilliseconds: not null } or { Code: "disconnected" } => null,
        { Code: "sign_in_refused" } => "auth_rejected",
        { Reason: Reasons.Timeout, CredentialsSent: false } => "unreachable",
        { Reason: Reasons.Timeout, CredentialsSent: true } => "timeout",
        _ => "failed"
    };

    private static string Describe(StoredProfile p, TunnelStatus s, DateTimeOffset now)
    {
        var line = $"{Label(p)}  {s.State}";
        if (s.Ip != null) line += $"  {s.Ip}";
        if (s.Since != null) line += $"  since {Utc(s.Since.Value)} ({Duration(s, now)} s)";
        if (s.ConnectMilliseconds != null) line += $"  connected in {s.ConnectMilliseconds} ms";
        if (s.LastEnd is { } end)
        {
            line += $"  last end {Utc(end.At)}  {end.Code}";
            if (end.Reason != null) line += $" ({end.Reason})";
            if (end.ConnectMilliseconds != null) line += $"  connected in {end.ConnectMilliseconds} ms";
        }
        return line;
    }
}
