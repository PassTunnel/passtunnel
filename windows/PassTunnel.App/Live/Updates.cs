using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

public interface IReleases
{
    /// What GitHub says about the latest release, or null when it does not answer. Nothing of it can be trusted.
    Task<byte[]?> Latest();
}

/// The app's one connection to the internet. It tells nothing about the user, the profiles or the version.
public sealed class GitHubReleases(Uri? address = null) : IReleases
{
    public const string Address = "https://api.github.com/repos/PassTunnel/passtunnel/releases/latest";
    private const int MaxAnswer = 1024 * 1024;

    // Not on the caller's thread: Windows can take a while to find a proxy.
    public Task<byte[]?> Latest() => Task.Run(Ask);

    private async Task<byte[]?> Ask()
    {
        // No redirect: GitHub needs none, and it could lead anywhere.
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = MaxAnswer };
        using var request = new HttpRequestMessage(HttpMethod.Get, address ?? new Uri(Address));
        // GitHub refuses requests without a name.
        request.Headers.Add("User-Agent", "PassTunnel");
        request.Headers.Add("Accept", "application/vnd.github+json");
        try
        {
            using var response = await client.SendAsync(request);
            return response.StatusCode == HttpStatusCode.OK ? await response.Content.ReadAsByteArrayAsync() : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { return null; }
    }
}

/// Takes one thing from an answer: the number of a version that can be installed on Windows. No address, name or text.
public static partial class Release
{
    /// <param name="version">Null when the release has no installer for Windows.</param>
    /// <returns>False for everything that is not the answer about a release.</returns>
    public static bool TryRead(byte[] answer, out Version? version)
    {
        version = null;
        try
        {
            using var document = JsonDocument.Parse(answer);
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } release
                || !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String || Parse(tag.GetString()!) is not { } number
                || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return false;
            if (IsTrue(release, "draft") || IsTrue(release, "prerelease")) return true;
            var installer = $"PassTunnel-{number}-Windows-x64.exe";
            if (assets.EnumerateArray().Any(asset => asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String && name.GetString() == installer)) version = number;
            return true;
        }
        // The second: text that is not Unicode.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
    }

    private static bool IsTrue(JsonElement release, string name) => release.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// `v1.8.11`, as every tag here is.
    public static Version? Parse(string tag) => Tag().IsMatch(tag) ? new Version(tag[1..]) : null;

    [GeneratedRegex(@"\Av(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z")]
    private static partial Regex Tag();
}

/// Asks once a day whether there is a newer version, and only says so. The installer is the user's to download and run.
public sealed class Updates
{
    /// <param name="Newer">The tag of the newer version that was there, so that it is still shown after a restart.</param>
    private sealed record Seen(DateTimeOffset At, string? Newer);

    private const string FileName = "updates.json";
    private static readonly TimeSpan Day = TimeSpan.FromDays(1), AfterStart = TimeSpan.FromMinutes(1);

    private readonly IReleases releases;
    private readonly IFiles files;
    private readonly TimeProvider time;
    private readonly SettingsState shown;
    private readonly Version own;
    private readonly long start;
    private DateTimeOffset? last;

    /// `files` keeps when it was asked, and what it said.
    public Updates(IReleases releases, IFiles files, TimeProvider time, SettingsState shown)
    {
        (this.releases, this.files, this.time, this.shown, own, start) = (releases, files, time, shown, shown.AppVersion, time.GetTimestamp());
        Seen? seen = null;
        try { seen = files.Read(FileName) is { } data ? JsonSerializer.Deserialize<Seen>(data) : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { /* As if it had never asked. */ }
        if (seen == null) return;
        last = seen.At;
        shown.LastUpdateCheck = seen.At.ToLocalTime();
        if (Release.Parse(seen.Newer ?? "") is { } version && version > own) (shown.NewVersion, shown.Update) = (version, UpdateState.Available);
    }

    /// Several times a second. Not at once after the start, when Windows may just be connecting to the network.
    public void Tick()
    {
        if (!shown.CheckForUpdates || shown.Update == UpdateState.Checking || time.GetElapsedTime(start) < AfterStart) return;
        // Also when the clock was set back, and the last time is far ahead.
        if (last is { } before && (time.GetUtcNow() - before).Duration() < Day) return;
        Check();
    }

    public async void Check()
    {
        if (shown.Update == UpdateState.Checking) return;
        shown.Update = UpdateState.Checking;
        // Before the answer: one that never comes counts too, so that it is not more than once a day.
        last = time.GetUtcNow();
        Save();
        var answer = await releases.Latest();
        shown.LastUpdateCheck = last.Value.ToLocalTime();
        if (answer == null || !Release.TryRead(answer, out var version))
        {
            // What was seen before still holds.
            shown.Update = UpdateState.Failed;
            return;
        }
        shown.NewVersion = version > own ? version : null;
        shown.Update = shown.HasNewVersion ? UpdateState.Available : UpdateState.UpToDate;
        Save();
    }

    private void Save()
    {
        var seen = new Seen(last!.Value, shown.NewVersion is { } version ? $"v{version}" : null);
        try { files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(seen)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* It holds until the app ends. */ }
    }
}
