using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// One thing that happened to a profile's connection, for `passtunnel log`. Names and fields are the Mac's (docs/CLI-JSON.md, "ActivityEvent"): facts
/// and no sentences, never a password, and of a code not one digit. In the order of the letters, as all JSON of the command.
public sealed record ActivityEvent
{
    public string? Address { get; init; }
    public string At { get; init; } = "";
    public int? Attempt { get; init; }
    public bool? Code { get; init; }
    public bool? CredentialsSent { get; init; }
    public string Event { get; init; } = "";
    public string? Failure { get; init; }
    public string? Format { get; init; }
    public string? Host { get; init; }
    public string? NextAt { get; init; }
    public int? Of { get; init; }
    public bool? Password { get; init; }
    public int? Port { get; init; }
    public string? Protocol { get; init; }

    /// OpenVPN's own words, or why a code is waited for.
    public string? Reason { get; init; }

    /// The server's own words.
    public string? Reply { get; init; }
    public int? Seconds { get; init; }
    public int? SecondsLeft { get; init; }
    public int? Tries { get; init; }
    public string? Username { get; init; }
    public bool? WillReconnect { get; init; }

    /// <param name="server">"vpn.example.com:1194", as the profile has it.</param>
    public static ActivityEvent Connecting(string server, string transport)
    {
        var colon = server.LastIndexOf(':');
        var hasPort = int.TryParse(server.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && colon > 0;
        return new() { Event = "connecting", Host = (hasPort ? server[..colon] : server).Trim('[', ']'), Port = hasPort ? port : null, Protocol = transport.ToLowerInvariant() };
    }

    public static ActivityEvent WaitingForCode(bool isUsed, int seconds) => new() { Event = "waiting_for_code", Reason = isUsed ? "used" : "expiring", Seconds = seconds };

    public static ActivityEvent Sending(StoredProfile profile, bool hasCode, int? secondsLeft) => new()
    {
        Event = "sending", Username = Plain.Line(profile.UserName), Password = true, Code = hasCode, SecondsLeft = secondsLeft,
        Format = !hasCode ? null : profile.SendsCodeSeparately ? "separate" : profile.Template
    };

    public static ActivityEvent Connected(string? address) => new() { Event = "connected", Address = address ?? "" };
    public static ActivityEvent Dropped(bool willReconnect) => new() { Event = "link_dropped", WillReconnect = willReconnect };
    public static ActivityEvent Reconnecting(int attempt, int of) => new() { Event = "reconnecting", Attempt = attempt, Of = of };
    public static ActivityEvent NextTry(DateTimeOffset at) => new() { Event = "next_try", NextAt = Plain.Utc(at) };

    /// <param name="wasUp">Otherwise the user stopped a connect, or a wait for the next one.</param>
    public static ActivityEvent Ended(bool wasUp) => new() { Event = wasUp ? ByUser : StoppedByUser };
    public const string ByUser = "disconnected_by_user", StoppedByUser = "stopped_by_user";

    /// Of a connect that came to nothing.
    public static ActivityEvent Failed(Failure failure) => failure.Kind switch
    {
        FailureKind.SignInRejected => new() { Event = "rejected", Reply = Plain.Line(failure.Reason) },
        FailureKind.Unreachable when !failure.SignInSent => new() { Event = "unreachable", Tries = 1, Reason = Plain.Line(failure.Word ?? failure.Reason) },
        _ => new()
        {
            Event = "failed", CredentialsSent = failure.SignInSent, Failure = Failures.KindOf(failure),
            Reason = Plain.Line(failure.Kind == FailureKind.ProfileRefused && failure.Line is { } line ? $"{line.Label}, {line.Text}: {failure.Reason}" : failure.Reason)
        }
    };

    /// "2026-10-25 09:41:02  Connecting to vpn.example.com:1194 (UDP)", in the time of this PC.
    public string Line(TimeZoneInfo zone) =>
        Plain.Harmless($"{TimeZoneInfo.ConvertTime(Plain.Time(At) ?? default, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  {Sentence}");

    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, ActivityLog.Json)!;

    private const string AnyPassword = "••••••••", AnyCode = "••• •••";

    /// The words are the Mac's.
    private string Sentence => Event switch
    {
        "connecting" => $"Connecting to {(Host?.Contains(':') == true ? $"[{Host}]" : Host)}{(Port is { } port ? $":{port}" : "")} ({Protocol?.ToUpperInvariant()})",
        "waiting_for_code" => Reason == "used" ? $"Code {AnyCode} was already used, waiting for the next one" : $"Code {AnyCode} has {Seconds} s left, waiting for the next one",
        "sending" => $"Sending {Username} / " + (Code != true ? AnyPassword : Format == "separate" ? $"{AnyPassword}, code {AnyCode} separately" : Masked)
            + (SecondsLeft is { } left ? $" · {left} s left" : ""),
        "connected" => string.IsNullOrEmpty(Address) ? "Connected" : $"Connected, {Address}",
        "link_dropped" => WillReconnect == true ? "Link dropped, reconnecting" : "Link dropped",
        "reconnecting" => $"Reconnecting, attempt {Attempt} of {Of}",
        "unreachable" => Because("No answer"),
        "next_try" => $"Next try in {Math.Max(0, (int)Math.Ceiling(((Plain.Time(NextAt) ?? default) - (Plain.Time(At) ?? default)).TotalSeconds))} s",
        // In quotation marks, unlike on the Mac: these are the words of somebody else.
        "rejected" => (Plain.Quote(Reply) is { } reply ? $"Sign-in rejected: {reply}" : "Sign-in rejected") + ". Stopped. Not retrying, to avoid a lockout",
        "failed" => Because(Failure switch { "configuration" => "Configuration or certificate refused", "timeout" => "Did not connect in time", _ => "Could not connect" }),
        StoppedByUser => "Stopped by you",
        ByUser => "Disconnected by you",
        _ => Event
    };

    private string Because(string text) => Plain.Quote(Reason) is { } reason ? $"{text} ({reason})" : text;

    private string Masked
    {
        get
        {
            var format = Format ?? "";
            // A "+" stands between the two when nothing else does.
            return format.Replace("}{", "}+{").Replace("{password}", AnyPassword).Replace("{otp}", AnyCode);
        }
    }
}

/// What happened to each profile, the last 500 events of it. The app and the command line both write it, so it also has what the other one did. The app's
/// window has a list of its own, which begins anew with each start.
public sealed class ActivityLog(IFiles files, TimeProvider time)
{
    public const int Kept = 500;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string FileOf(string profile) => $"activity/{profile}.jsonl";

    /// What nobody will ever read does not have to be in the file either.
    private static readonly Redactor patterns = new([]);

    /// <param name="at">If it was some time ago.</param>
    public void Add(string profile, ActivityEvent what, DateTimeOffset? at = null)
    {
        try
        {
            using var alone = files.Alone();
            // Deleted meanwhile, and its log with it. A new profile can get the same name.
            if (files.Read(ProfileStore.FileOf(profile)) == null) return;
            var lines = Lines(profile);
            var last = lines.Count > 0 ? Parse(lines[^1]) : null;
            what = patterns.Redact(what with { At = Plain.Utc(at ?? time.GetUtcNow()) });
            // `passtunnel disconnect` ends a connection together with the app, and both say so.
            if (what.Event is ActivityEvent.ByUser or ActivityEvent.StoppedByUser && last?.Event == what.Event) return;
            files.Write(FileOf(profile), Encoding.UTF8.GetBytes(string.Concat(lines.TakeLast(Kept - 1).Append(JsonSerializer.Serialize(what, Json)).Select(line => line + "\n"))));
            // `Delete` does not wait for ever. Then this was just at it.
            if (files.Read(ProfileStore.FileOf(profile)) == null) files.Delete(FileOf(profile));
        }
        // Nobody misses a connection because of this.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// The oldest first.
    public IReadOnlyList<ActivityEvent> Load(string profile) => [.. Lines(profile).Select(Parse).OfType<ActivityEvent>()];

    /// After the profile itself, so that nobody writes it anew.
    public void Delete(string profile)
    {
        IDisposable? alone = null;
        try { alone = files.Alone(); }
        // It goes all the same. Who the user was there is in it.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        using (alone)
            try { files.Delete(FileOf(profile)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private IReadOnlyList<string> Lines(string profile) =>
        files.Read(FileOf(profile)) is { } content ? Encoding.UTF8.GetString(content).Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];

    /// Null for a line that is damaged.
    private static ActivityEvent? Parse(string line)
    {
        try { return JsonSerializer.Deserialize<ActivityEvent>(line, Json) is { Event: not null } read && Plain.Time(read.At) != null ? read : null; }
        catch (JsonException) { return null; }
    }
}
