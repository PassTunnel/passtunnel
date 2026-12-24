using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.App.Live;

/// Updates without a click and with nothing to see (docs/WINDOWS_INSTALLER.md, "By itself"): downloads what the daily look has found, and has the service
/// install it at a moment when nobody is disturbed. Everything runs on the thread of the window.
public sealed class SilentUpdate
{
    /// <param name="Failures">In a row, of this version. A bad moment is none.</param>
    /// <param name="IsRunning">The service has taken it. How it ended, only the next app learns, unless this one could not leave.</param>
    /// <param name="IsByUser">The button did it, and the user wants to know.</param>
    private sealed record Tries(string Version, int Failures = 0, DateTimeOffset NotBefore = default, bool IsRunning = false, bool IsByUser = false);

    private const string FileName = "attempts.json";

    /// So often it has to fail before the settings say so.
    private const int Many = 3;
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5), Quiet = TimeSpan.FromMinutes(2), Asleep = TimeSpan.FromSeconds(30), BadMoment = TimeSpan.FromMinutes(10), NoAnswer = TimeSpan.FromHours(1);
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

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
    private Task? download;
    private ReleaseVersion? loading;
    private CancellationTokenSource? cancel;
    private bool isAsking, hasHanded;
    private long lastPoll;
    private long? goodSince, noAnswerAt;

    /// <param name="leave">Ends the app.</param>
    public SilentUpdate(AppState app, Updates updates, Updater updater, IFiles files, IDesktop desktop, TimeProvider time, Action leave)
    {
        (this.app, this.updates, this.updater, this.files, this.desktop, this.time, this.leave, shown) = (app, updates, updater, files, desktop, time, leave, app.Settings);
        try { tries = files.Read(FileName) is { } data ? JsonSerializer.Deserialize<Tries>(data) : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { /* As if it had never tried. */ }
        Settle();
        Show();
        kept = updater.Kept;
        // Also what is installed by now.
        if (kept == null) updater.Clear();
    }

    private bool IsWanted => shown is { CheckForUpdates: true, InstallsAutomatically: true } && updater.CanInstall;

    /// Nobody would notice that the app is gone for a moment.
    private bool IsIdle => !desktop.IsWindowOpen && app is { Dialog: null, Page: not ReviewState, Active: null } && shown.Step == UpdateStep.None;

    /// Several times a second.
    public void Tick()
    {
        if (isAsking) return;
        if (download is { IsCompleted: false })
        {
            if (!IsWanted || IsOutdated(loading)) cancel?.Cancel();
            return;
        }
        if (tries is { IsRunning: true })
        {
            if (!IsTime()) return;
            Settle();
            // The setup waits a minute for it. Whoever has opened the window meanwhile keeps the app, and the setup gives up.
            if (hasHanded && tries is { IsRunning: true, IsByUser: false } && IsIdle) leave();
            return;
        }
        if (kept != null && (!IsWanted || IsOutdated(kept.Version))) Drop();
        if (!IsWanted || shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        if (updates.Proven is { } release && release.Version != kept?.Version && !IsOutdated(release.Version))
        {
            if (IsPaused(release.Version) || noAnswerAt is { } at && time.GetElapsedTime(at) < NoAnswer) return;
            download = Download(release);
            return;
        }
        if (kept == null || !IsTime()) return;
        if (!IsIdle || IsPaused(kept.Version) || updater.Installer.HasConnection || updater.Installer.IsOpenElsewhere) goodSince = null;
        else if (goodSince is not { } since) goodSince = time.GetTimestamp();
        else if (time.GetElapsedTime(since) >= Quiet) Install(kept);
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

    /// Not wanted any more, or taken back. When nobody answers, what was found before still holds.
    private bool IsOutdated(ReleaseVersion? version) =>
        version is { IsBeta: true } && !shown.GetsBetas || shown.Update is UpdateState.UpToDate or UpdateState.Available && shown.NewVersion != version;

    private bool IsPaused(ReleaseVersion version) =>
        // Longer than the longest pause: the clock was set back.
        tries is { } last && last.Version == version.ToString() && last.NotBefore - time.GetUtcNow() is var left && left > TimeSpan.Zero && left <= Pauses[^1];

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
            (kept, loading) = (null, release.Version);
            kept = await updater.Fetch(release, stop.Token);
            (goodSince, noAnswerAt) = (null, null);
        }
        catch (OperationCanceledException) { }
        catch (UpdateFailed e) when (e.Problem is UpdateProblem.NoAnswer or UpdateProblem.Busy) { noAnswerAt = time.GetTimestamp(); }
        catch (UpdateFailed) { Failed(release.Version); }
        finally { cancel = null; }
    }

    private async void Install(UpdateStatement update)
    {
        (isAsking, goodSince) = (true, null);
        try
        {
            var reply = await updater.InstallKept(update, () => IsWanted && IsIdle && !updater.Installer.HasConnection);
            switch (reply)
            {
                case { Code: UpdateCodes.Started }:
                    Started(update.Version, isByUser: false);
                    break;
                case { Code: "already_connected" or "in_use" or "busy" or "service_stopping" or UpdateCodes.AppOpen or UpdateCodes.Later or UpdateCodes.InProgress or UpdateCodes.Updating }:
                case { Code: UpdateCodes.Failed, Detail: "25" or "27" or "28" }:
                    Later(update.Version);
                    break;
                default:
                    if (reply?.Code is UpdateCodes.NotGenuine or UpdateCodes.NotNewer) Drop();
                    Failed(update.Version);
                    break;
            }
        }
        finally { isAsking = false; }
    }

    /// The service has it, and its setup waits until this app has ended.
    public void Started(ReleaseVersion version, bool isByUser)
    {
        hasHanded = true;
        Keep(new(version.ToString(), FailuresOf(version), IsRunning: true, IsByUser: isByUser));
    }

    /// Before the user's own update. What is downloaded already stays.
    public async Task Stop()
    {
        cancel?.Cancel();
        if (download is { } running) await running;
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
        if (code == 0) Keep(null);
        else if (UpdateResult.IsOnlyLater(code)) Later(version);
        else Failed(version);
        if (code != 0 && running.IsByUser) shown.Problem = UpdateProblem.Failed;
    }

    private int FailuresOf(ReleaseVersion version) => tries?.Version == version.ToString() ? tries.Failures : 0;

    private void Later(ReleaseVersion version) => Keep(new(version.ToString(), FailuresOf(version), time.GetUtcNow() + BadMoment));

    private void Failed(ReleaseVersion version)
    {
        var failures = FailuresOf(version) + 1;
        Keep(new(version.ToString(), failures, time.GetUtcNow() + Pauses[Math.Min(failures, Pauses.Length) - 1]));
    }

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

    private void Show() => shown.CannotUpdateItself = tries is { Failures: >= Many };
}
