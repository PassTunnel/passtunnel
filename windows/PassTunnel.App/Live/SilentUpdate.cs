using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.App.Live;

/// Updates without a click (docs/WINDOWS_INSTALLER.md, "By itself"): downloads what the daily look has found, and has the service install it at a moment when
/// nobody is disturbed. Whoever has the window open sees what is downloaded, and a click takes it over. Everything runs on the thread of the window.
public sealed class SilentUpdate
{
    /// <param name="Failures">In a row, of this version. A bad moment is none.</param>
    /// <param name="IsRunning">The service has taken it. How it ended, only the next app learns, unless this one could not leave.</param>
    /// <param name="IsByUser">The button did it, and the user wants to know.</param>
    /// <param name="HasLeft">The app has ended for it.</param>
    /// <param name="Leaves">How often the setup has worked for nothing, whatever the reason was. Not when the app was in its way.</param>
    private sealed record Tries(string Version, int Failures = 0, DateTimeOffset NotBefore = default, bool IsRunning = false, bool IsByUser = false, bool HasLeft = false, int Leaves = 0);

    private const string FileName = "attempts.json";

    /// So often it has to fail before the settings say so.
    private const int Many = 3;
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5), Quiet = TimeSpan.FromMinutes(2), Asleep = TimeSpan.FromSeconds(30), BadMoment = TimeSpan.FromMinutes(10), NoAnswer = TimeSpan.FromHours(1);
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)], AfterNothing = [BadMoment, TimeSpan.FromHours(1), TimeSpan.FromHours(6)];

    private readonly AppState app;
    private readonly Updates updates;
    private readonly Updater updater;
    private readonly IFiles files;
    private readonly IDesktop desktop;
    private readonly TimeProvider time;
    private readonly Action leave;
    private readonly SettingsState shown;
    private Tries? tries;

    /// What lies there, checked and ready.
    private UpdateStatement? kept;
    private Task? download, asking;
    private ReleaseVersion? loading;
    private CancellationTokenSource? cancel;
    private bool isJoined, hasHanded;
    private long lastPoll;
    private long? goodSince, noAnswerAt;

    /// <param name="leave">Ends the app.</param>
    public SilentUpdate(AppState app, Updates updates, Updater updater, IFiles files, IDesktop desktop, TimeProvider time, Action leave)
    {
        (this.app, this.updates, this.updater, this.files, this.desktop, this.time, this.leave, shown) = (app, updates, updater, files, desktop, time, leave, app.Settings);
        try { tries = files.Read(FileName) is { } data ? JsonSerializer.Deserialize<Tries>(data) : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { /* As if it had never tried. */ }
        if (ReleaseVersion.Parse(tries?.Version ?? "") == null) tries = null;
        Settle();
        Show();
        kept = updater.Kept;
        // Also what is installed by now.
        if (kept == null) updater.Clear();
        ShowDownload();
    }

    private bool IsWanted => shown is { CheckForUpdates: true, InstallsAutomatically: true } && updater.CanInstall;

    /// Nobody would notice that the app is gone for a moment.
    private bool IsIdle => !desktop.IsWindowOpen && app is { Dialog: null, Page: not ReviewState, Connections.Count: 0 } && shown.Step == UpdateStep.None;

    /// Several times a second.
    public void Tick()
    {
        Go();
        ShowDownload();
    }

    private void ShowDownload() => (shown.IsFetching, shown.IsReady) = (download is { IsCompleted: false } && loading == shown.NewVersion, kept != null && kept.Version == shown.NewVersion);

    private void Go()
    {
        if (asking is { IsCompleted: false } || isJoined) return;
        if (download is { IsCompleted: false })
        {
            if (!IsWanted || IsOutdated(loading)) cancel?.Cancel();
            return;
        }
        if (tries is { IsRunning: true })
        {
            if (!IsTime()) return;
            Settle();
            // Whoever has opened the window meanwhile, or does not want the update any more, keeps the app, and the setup gives up after a minute.
            if (!hasHanded || tries is not { IsRunning: true, IsByUser: false } running || !updater.Installer.WaitsForApp || !IsIdle || !IsWanted || IsOutdated(ReleaseVersion.Parse(running.Version))) return;
            Keep(running with { HasLeft = true });
            leave();
            return;
        }
        if (kept != null && (!IsWanted || IsOutdated(kept.Version))) Drop();
        if (!IsWanted || shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        if (updates.Found is { } release && release.Version != kept?.Version && !IsOutdated(release.Version))
        {
            // Without the proof the user has just looked for it, and may click the button.
            if (!updates.MayAsk || release.Proof == null && desktop.IsWindowOpen) return;
            if (IsPaused(release.Version) || noAnswerAt is { } at && time.GetElapsedTime(at) < NoAnswer) return;
            download = Download(release);
            return;
        }
        if (kept == null || !IsTime()) return;
        if (!IsIdle || IsPaused(kept.Version) || updater.Installer.HasConnection || updater.Installer.IsOpenElsewhere) goodSince = null;
        else if (goodSince is not { } since) goodSince = time.GetTimestamp();
        else if (time.GetElapsedTime(since) >= Quiet) asking = Install(kept);
    }

    /// For what takes a look at Windows' list of programs.
    private bool IsTime()
    {
        var passed = time.GetElapsedTime(lastPoll);
        if (passed < Poll) return false;
        // Nobody knows what was in between.
        if (passed > Asleep) goodSince = null;
        lastPoll = time.GetTimestamp();
        return true;
    }

    /// Not wanted any more, or taken back.
    private bool IsOutdated(ReleaseVersion? version) => version is { IsBeta: true } && !shown.GetsBetas || updates.IsTakenBack(version);

    private bool IsPaused(ReleaseVersion version) =>
        // Longer than the longest pause: the clock was set back.
        tries is { } last && last.Version == version.ToString() && (HasGivenUp || last.NotBefore - time.GetUtcNow() is var left && left > TimeSpan.Zero && left <= Pauses[^1]);

    /// Whatever is in the way seems to stay, and each try unpacks everything and may close the app. Until there is another version, or a click.
    private bool HasGivenUp => tries is { } last && last.Leaves > AfterNothing.Length;

    private void Drop()
    {
        kept = null;
        updater.Clear();
    }

    private async Task Download(Release release)
    {
        using var stop = cancel = new CancellationTokenSource();
        try
        {
            (kept, loading, shown.Downloaded) = (null, release.Version, 0);
            var progress = new Progress<double>(done => { if (cancel == stop && done - shown.Downloaded is >= 0.01 or < 0) shown.Downloaded = done; });
            kept = await updater.Fetch(await updates.Prove(release, stop.Token), ((IProgress<double>)progress).Report, stop.Token);
            (goodSince, noAnswerAt) = (null, null);
        }
        catch (OperationCanceledException) { }
        catch (UpdateFailed e) when (e.Problem is UpdateProblem.NoAnswer or UpdateProblem.Busy) { noAnswerAt = time.GetTimestamp(); }
        catch (UpdateFailed) { Failed(release.Version); }
        finally { cancel = null; }
    }

    private async Task Install(UpdateStatement update)
    {
        goodSince = null;
        var reply = await updater.InstallKept(update, () => IsWanted && IsIdle && !updater.Installer.HasConnection);
        switch (reply)
        {
            case { Code: UpdateCodes.Started }:
                Started(update.Version, isByUser: false);
                break;
            case { Code: ConnectCodes.AlreadyConnected or ConnectCodes.InUse or "busy" or "service_stopping" or UpdateCodes.AppOpen or UpdateCodes.Later or UpdateCodes.InProgress or UpdateCodes.Updating }:
            case { Code: UpdateCodes.Failed, Detail: "25" or "27" or "28" }:
                Later(update.Version);
                break;
            default:
                if (reply?.Code is UpdateCodes.NotGenuine or UpdateCodes.NotNewer) Drop();
                Failed(update.Version);
                break;
        }
    }

    /// The service has it, and its setup will wait until this app has ended. A click starts anew.
    public void Started(ReleaseVersion version, bool isByUser)
    {
        hasHanded = true;
        Keep((isByUser ? new(version.ToString()) : Of(version)) with { IsRunning = true, IsByUser = isByUser });
    }

    /// The user has clicked, or used the command, so this does nothing by itself any more until `Release`. A download of the same version goes on, and what is
    /// there already is used: then the click has nothing left to wait for.
    /// <param name="stop">The user does not want it after all.</param>
    public async Task Join(ReleaseVersion version, CancellationToken stop)
    {
        isJoined = true;
        if (asking is { } question) await question;
        if (download is { IsCompleted: false } running)
        {
            if (loading != version) cancel?.Cancel();
            await using (stop.Register(() => cancel?.Cancel())) await running;
            stop.ThrowIfCancellationRequested();
        }
    }

    /// Whether the service has this version already, and its setup only waits for the app to end, or will.
    public bool HasHanded(ReleaseVersion? version) => tries is { IsRunning: true } last && last.Version == version?.ToString() && updater.Installer.Last is { ExitCode: null } setup && setup.Version == version;

    /// <param name="wasCancelled">Then it is not downloaded again right away.</param>
    public void Release(bool wasCancelled)
    {
        isJoined = false;
        kept = updater.Kept;
        if (wasCancelled) noAnswerAt = time.GetTimestamp();
    }

    /// What became of the one that was handed to the service.
    private void Settle()
    {
        if (tries is not { IsRunning: true } running) return;
        var version = ReleaseVersion.Parse(running.Version);
        var last = updater.Installer.Last;
        if (version == null || last?.Version == version && last.ExitCode == null) return;
        var code = last?.Version == version ? last.ExitCode!.Value : 1;
        hasHanded = false;
        // The app was in its way when it has not left, and the user will have closed the window by the next time.
        var isForNothing = running.HasLeft || !running.IsByUser && code != UpdateResult.AppOpen;
        if (code == 0) Keep(null);
        else if (UpdateResult.IsOnlyLater(code)) Later(version, isForNothing);
        else Failed(version, isForNothing);
        if (code != 0 && running.IsByUser) shown.Problem = UpdateProblem.Failed;
    }

    /// What is known of its tries, for the next one.
    /// <param name="isForNothing">The setup has just worked for nothing.</param>
    private Tries Of(ReleaseVersion version, bool isForNothing = false)
    {
        var known = tries?.Version == version.ToString() ? tries with { IsRunning = false, IsByUser = false, HasLeft = false } : new(version.ToString());
        return isForNothing ? known with { Leaves = known.Leaves + 1 } : known;
    }

    /// <param name="isForNothing">Then the PC had work for a minute or two, and perhaps the icon was gone. If what is in the way stays, that must not happen every ten minutes, nor for ever.</param>
    private void Later(ReleaseVersion version, bool isForNothing = false)
    {
        var next = Of(version, isForNothing);
        Keep(next with { NotBefore = time.GetUtcNow() + (isForNothing ? Pause(AfterNothing, next.Leaves) : BadMoment) });
    }

    private void Failed(ReleaseVersion version, bool isForNothing = false)
    {
        var next = Of(version, isForNothing);
        next = next with { Failures = next.Failures + 1 };
        Keep(next with { NotBefore = time.GetUtcNow() + Pause(Pauses, next.Failures) });
    }

    private static TimeSpan Pause(TimeSpan[] pauses, int count) => pauses[Math.Clamp(count, 1, pauses.Length) - 1];

    private void Keep(Tries? next)
    {
        tries = next;
        Show();
        try
        {
            if (next == null) files.Delete(FileName);
            else files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(next));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* It holds until the app ends. */ }
    }

    private void Show() => shown.CannotUpdateItself = HasGivenUp || tries is { Failures: >= Many };
}
