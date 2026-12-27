using System.Net;
using System.Reflection;
using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.Shared;

namespace PassTunnel.App.Live;

public interface IReleases
{
    /// The most that one page has.
    const int PerPage = 100;

    /// What GitHub says about its releases, or null when it does not answer. Nothing of it can be trusted.
    /// <param name="page">The first is 1 and has the last releases.</param>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    Task<byte[]?> List(int page, CancellationToken cancel);

    /// Writes a file of a release into `target`. Nothing of that can be trusted either.
    /// <param name="limit">In bytes. More than that is no answer.</param>
    /// <param name="progress">Called on any thread, with the bytes so far, and also with those that are too many.</param>
    /// <returns>False when GitHub does not answer, or stops in the middle.</returns>
    /// <exception cref="IOException">`target` does not take it.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    Task<bool> Download(long asset, long limit, Stream target, Action<long> progress, CancellationToken cancel);
}

/// The app's connections to the internet. They tell nothing about the user, the profiles or the version.
/// <param name="server">For the checks, instead of GitHub.</param>
public sealed class GitHubReleases(Uri? server = null) : IReleases
{
    /// `releases/latest` would leave out betas, and an installer for Windows whose release was followed by one for the Mac alone.
    public const string Address = "https://api.github.com/repos/PassTunnel/passtunnel/releases";
    private const string Storage = ".githubusercontent.com";

    /// 100 releases have about 1.3 MB.
    private const int MaxAnswer = 4 * 1024 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// However steadily it comes. The installer has 60 MB, which a line with 10 KB in a second gets in this time.
    internal TimeSpan LongestAnswer { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan LongestFile { get; init; } = TimeSpan.FromHours(2);

    private readonly string address = server == null ? Address : server.AbsoluteUri.TrimEnd('/') + "/repos/PassTunnel/passtunnel/releases";

    /// <summary>GitHub, or the server that the installer's proof was built with.</summary>
    public static GitHubReleases OfThisBuild => new(typeof(GitHubReleases).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(data => data.Key == "UpdateServer")?.Value is { Length: > 0 } own ? new Uri(own) : null);

    // Not on the caller's thread: Windows can take a while to find a proxy.
    public Task<byte[]?> List(int page, CancellationToken cancel) => Task.Run(async () =>
    {
        using var content = new MemoryStream();
        return await Get(new Uri($"{address}?per_page={IReleases.PerPage}&page={page}"), "application/vnd.github+json", follows: false, MaxAnswer, content, _ => { }, cancel)
            ? content.ToArray() : null;
    }, cancel);

    public Task<bool> Download(long asset, long limit, Stream target, Action<long> progress, CancellationToken cancel) =>
        Task.Run(() => Get(new Uri($"{address}/assets/{asset}"), "application/octet-stream", follows: true, limit, target, progress, cancel), cancel);

    /// <param name="follows">GitHub keeps files on another server and sends there once. The list needs no redirect, which could lead anywhere.</param>
    private async Task<bool> Get(Uri from, string accept, bool follows, long limit, Stream target, Action<long> progress, CancellationToken cancel)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var end = new CancellationTokenSource(limit <= MaxAnswer ? LongestAnswer : LongestFile);
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancel, end.Token);
        try
        {
            silence.CancelAfter(Patience);
            using var response = await Ask(from);
            if (!follows || response.StatusCode != HttpStatusCode.Found) return await Take(response);
            if (response.Headers.Location is not { } location || !Uri.TryCreate(from, location, out var next) || !MayFollow(server, next)) return false;
            using var file = await Ask(next);
            return await Take(file);
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return false; }

        async Task<HttpResponseMessage> Ask(Uri address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            // GitHub refuses requests without a name.
            request.Headers.Add("User-Agent", "PassTunnel");
            request.Headers.Add("Accept", accept);
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token);
        }

        async Task<bool> Take(HttpResponseMessage response)
        {
            if (response.StatusCode != HttpStatusCode.OK) return false;
            await using var body = await response.Content.ReadAsStreamAsync(silence.Token);
            var buffer = new byte[64 * 1024];
            for (long total = 0; ;)
            {
                // For each part anew: a slow line is no reason to stop, one that says nothing is.
                silence.CancelAfter(Patience);
                int read;
                try { read = await body.ReadAsync(buffer, silence.Token); }
                // An exception of `target` is not caught here.
                catch (IOException) { return false; }
                if (read == 0) return true;
                progress(total += read);
                if (total > limit) return false;
                await target.WriteAsync(buffer.AsMemory(0, read), cancel);
            }
        }
    }

    /// <param name="server">Null: GitHub.</param>
    internal static bool MayFollow(Uri? server, Uri to) => to.IsAbsoluteUri && to.UserInfo == ""
        && (server == null ? to is { Scheme: "https", IsDefaultPort: true } && to.Host.EndsWith(Storage, StringComparison.Ordinal)
            : to.GetLeftPart(UriPartial.Authority) == server.GetLeftPart(UriPartial.Authority));
}

/// A release that can be installed on Windows.
/// <param name="Installer">GitHub's number for the file.</param>
/// <param name="Statement">Of the signature. Null when the release has none.</param>
public sealed record Release(ReleaseVersion Version, long Installer, long? Statement)
{
    /// What the statement says, if it was read already and is right.
    public byte[]? Proof { get; init; }

    /// Takes from the answer the numbers of versions and files. No address and no text.
    /// <param name="found">The newest, or null when there is none for Windows.</param>
    /// <param name="count">Of all releases on the page.</param>
    /// <returns>False for everything that is not a list of releases.</returns>
    public static bool TryRead(byte[] answer, bool withBetas, out Release? found, out int count)
    {
        (found, count) = (null, 0);
        try
        {
            using var document = JsonDocument.Parse(answer);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var one in document.RootElement.EnumerateArray())
            {
                count++;
                if (one.ValueKind != JsonValueKind.Object) return false;
                // Another kind of release is nobody's fault.
                if (Read(one) is { } release && (withBetas || !release.Version.IsBeta) && release.Version > found?.Version) found = release;
            }
            return true;
        }
        // The second: text that is not Unicode.
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return false; }
    }

    private static Release? Read(JsonElement release)
    {
        if (!release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String || OfTag(tag.GetString()) is not { } version
            || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        // A number without "beta" that GitHub calls a pre-release was not meant for everybody yet.
        if (IsTrue(release, "draft") || !version.IsBeta && IsTrue(release, "prerelease")) return null;
        return Asset(UpdateStatement.InstallerOf(version)) is { } installer ? new(version, installer, Asset(UpdateStatement.NameOf(version))) : null;

        long? Asset(string name)
        {
            foreach (var asset in assets.EnumerateArray())
                if (asset.ValueKind == JsonValueKind.Object && asset.TryGetProperty("name", out var called) && called.ValueKind == JsonValueKind.String && called.GetString() == name
                    && asset.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && number > 0) return number;
            return null;
        }
    }

    private static bool IsTrue(JsonElement release, string name) => release.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// `v1.8.11`, as every tag here is.
    public static ReleaseVersion? OfTag(string? tag) => tag?.StartsWith('v') == true ? ReleaseVersion.Parse(tag[1..]) : null;
}

/// Asks once a day whether there is a newer version, and only says so in the window. What becomes of it is in `Updating` and `SilentUpdate`.
public sealed class Updates
{
    /// <param name="Newer">The tag of the newer version that was there, so that it is still shown after a restart.</param>
    /// <param name="Installs">Whether this app could install it.</param>
    /// <param name="Newest">The installed version, when an answer said that there is nothing newer.</param>
    /// <param name="Installer">With the two after it: what `Found` is made of again.</param>
    private sealed record Seen(DateTimeOffset At, string? Newer, bool Installs = false, string? Newest = null, long Installer = 0, long Statement = 0, byte[]? Proof = null);

    private const string FileName = "updates.json";
    private static readonly TimeSpan Day = TimeSpan.FromDays(1), AfterStart = TimeSpan.FromMinutes(1);

    private readonly Updater updater;
    private readonly IFiles files;
    private readonly TimeProvider time;
    private readonly SettingsState shown;
    private readonly long start;
    private DateTimeOffset? last;
    private bool withBetas, hasAnswer;

    /// `files` keeps when it was asked, and what it said.
    public Updates(Updater updater, IFiles files, TimeProvider time, SettingsState shown)
    {
        (this.updater, this.files, this.time, this.shown, start, withBetas) = (updater, files, time, shown, time.GetTimestamp(), shown.GetsBetas);
        Seen? seen = null;
        try { seen = files.Read(FileName) is { } data ? JsonSerializer.Deserialize<Seen>(data) : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { /* As if it had never asked. */ }
        if (seen == null) return;
        last = seen.At;
        shown.LastUpdateCheck = seen.At.ToLocalTime();
        if (Release.OfTag(seen.Newer) is { } version && updater.IsNews(version) && (withBetas || !version.IsBeta))
        {
            (shown.NewVersion, shown.InstallsUpdates, shown.Update) = (version, updater.CanInstall && seen.Installs, UpdateState.Available);
            if (seen is { Installer: > 0, Statement: > 0 }) Found = new(version, seen.Installer, seen.Statement) { Proof = seen.Proof };
            // Up to 1.9.2-beta.2 the numbers were not kept.
            hasAnswer = Found != null || !seen.Installs;
        }
        // What was downloaded before was taken back then.
        else if (seen.Newest == updater.Own.ToString()) (shown.Update, hasAnswer) = (UpdateState.UpToDate, true);
    }

    /// The newer version that the last look has found, whoever wanted that look, if it can be installed. With its proof, if a daily look has read that.
    /// Also after a restart: the next look may be a day away (issue #462).
    public Release? Found { get; private set; }

    /// The last answer did not name it any more, or not its signature. When nobody answers, the one before still holds.
    public bool IsTakenBack(ReleaseVersion? version) => hasAnswer && Found?.Version != version;

    /// Not at once after the start, when Windows may just be connecting to the network.
    public bool MayAsk => time.GetElapsedTime(start) >= AfterStart;

    /// Several times a second.
    public void Tick()
    {
        // An answer that is on its way sees by itself that it was another question.
        if (shown.Update == UpdateState.Checking) return;
        // The version that is shown is the one that is being installed.
        if (shown.Step != UpdateStep.None) return;
        if (shown.GetsBetas != withBetas) ChooseBetas();
        if (!shown.CheckForUpdates || !MayAsk) return;
        // Also when the clock was set back, and the last time is far ahead.
        if (last is { } before && (time.GetUtcNow() - before).Duration() < Day) return;
        Daily();
    }

    /// The user has just changed it. The last answer was to another question.
    private void ChooseBetas()
    {
        withBetas = shown.GetsBetas;
        (last, hasAnswer) = (null, false);
        DropBeta();
    }

    private void DropBeta()
    {
        if (shown.GetsBetas || shown.NewVersion is not { IsBeta: true }) return;
        (shown.NewVersion, shown.Update) = (null, UpdateState.Unknown);
    }

    public async void Check() => await Look();

    private async void Daily() => await Look(isDaily: true);

    /// <returns>What there is to install now. Null also when nobody answers, which the settings say.</returns>
    public async Task<Release?> Look(bool isDaily = false)
    {
        if (shown.Update == UpdateState.Checking) return null;
        shown.Update = UpdateState.Checking;
        // Before the answer: one that never comes counts too, so that it is not more than once a day.
        last = time.GetUtcNow();
        Save();
        Release? found;
        try
        {
            // Again if the user has changed that meanwhile: then the answer is not used.
            do found = await updater.Look(withBetas = shown.GetsBetas, CancellationToken.None, isDaily);
            while (withBetas != shown.GetsBetas);
        }
        catch (UpdateFailed)
        {
            DropBeta();
            shown.LastUpdateCheck = last?.ToLocalTime() ?? shown.LastUpdateCheck;
            // What was seen before still holds.
            shown.Update = UpdateState.Failed;
            return null;
        }
        shown.LastUpdateCheck = last?.ToLocalTime() ?? shown.LastUpdateCheck;
        shown.NewVersion = found?.Version;
        // What was read before is not read again.
        if (found is { Statement: { } statement, Proof: null } && Found?.Statement == statement) found = found with { Proof = Found.Proof };
        (Found, hasAnswer) = (found is { Statement: not null } ? found : null, true);
        shown.InstallsUpdates = updater.CanInstall && found is not { Statement: null };
        shown.Update = shown.HasNewVersion ? UpdateState.Available : UpdateState.UpToDate;
        Save();
        return found;
    }

    /// `Found` with its proof. That is read once and kept, because it is counted.
    /// <exception cref="UpdateFailed">There is no answer, or this copy cannot install it.</exception>
    /// <exception cref="OperationCanceledException">`cancel` was called.</exception>
    public async Task<Release> Prove(Release release, CancellationToken cancel)
    {
        if (release.Proof != null) return release;
        var proven = await updater.Prove(release, cancel);
        if (proven.Proof == null) throw new UpdateFailed(proven.Statement == null ? UpdateProblem.NotGenuine : UpdateProblem.NoAnswer);
        if (Found == release)
        {
            Found = proven;
            Save();
        }
        return proven;
    }

    private void Save()
    {
        if (last is not { } at) return;
        var known = Found?.Version == shown.NewVersion ? Found : null;
        var seen = new Seen(at, shown.NewVersion is { } version ? $"v{version}" : null, shown.InstallsUpdates, shown.Update == UpdateState.UpToDate ? updater.Own.ToString() : null,
            known?.Installer ?? 0, known?.Statement ?? 0, known?.Proof);
        try { files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(seen)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* It holds until the app ends. */ }
    }
}
