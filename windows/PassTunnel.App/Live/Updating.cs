using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// The button "Update". Everything runs on the thread of the window.
public sealed class Updating
{
    private static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(250), Poll = TimeSpan.FromSeconds(1);

    private readonly AppState app;
    private readonly Updates updates;
    private readonly Updater updater;
    private readonly IDesktop desktop;
    private readonly TimeProvider time;
    private readonly SettingsState shown;
    private readonly SilentUpdate silent;
    private readonly Func<ProfileState, Task<bool>> isStill;
    private readonly Func<Task<bool>> disconnect;
    private readonly Action leave;
    private CancellationTokenSource? cancel;
    private bool isBeta, waitsForApp;
    private long lastLook;

    /// <param name="isStill">Whether the service has the connection that this profile shows.</param>
    /// <param name="disconnect">Ends the connection of this app. Returns whether it has.</param>
    /// <param name="leave">Ends the app.</param>
    public Updating(AppState app, Updates updates, Updater updater, SilentUpdate silent, IDesktop desktop, TimeProvider time, Func<ProfileState, Task<bool>> isStill,
        Func<Task<bool>> disconnect, Action leave) =>
        (this.app, this.updates, this.updater, this.silent, this.desktop, this.time, this.isStill, this.disconnect, this.leave, shown) =
            (app, updates, updater, silent, desktop, time, isStill, disconnect, leave, app.Settings);

    /// Something is just being typed or answered.
    private bool IsTyping => app.Dialog != null || app.Page is ReviewState;

    /// Several times a second.
    public void Tick()
    {
        // Not wanted any more.
        if (isBeta && !shown.GetsBetas) Cancel();
        if (shown.Step != UpdateStep.Installing || time.GetElapsedTime(lastLook) < Poll) return;
        lastLook = time.GetTimestamp();
        if (waitsForApp && !IsTyping && updater.Installer.Last is { ExitCode: null })
        {
            leave();
            return;
        }
        // An installer that got as far as closing the app also starts it again, so this one is still here because it ended before.
        if (updater.Installer.Last is { ExitCode: null }) return;
        (shown.Step, shown.Problem) = (UpdateStep.None, UpdateProblem.Failed);
    }

    public void Cancel() => cancel?.Cancel();

    /// `passtunnel update` has handed one to the service, which waits for this app to end.
    public void Follow()
    {
        if (shown.Step == UpdateStep.None) (shown.Step, shown.Problem, waitsForApp, lastLook) = (UpdateStep.Installing, null, true, 0);
    }

    public async void Start()
    {
        if (shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        shown.Problem = null;
        // What the user has clicked.
        var offer = shown.NewVersion;
        // First of all, so that nobody waits for a download that is not wanted then.
        var agreed = Connection;
        if (agreed != null && !await Ask(agreed.Profile)) return;
        // The list can be a day old, and a release can have been taken back. Another one is shown now, and needs another click.
        if (await updates.Look() is not { } release || release.Version != offer) return;

        (shown.Downloaded, shown.Step) = (0, UpdateStep.Downloading);
        using var stop = cancel = new CancellationTokenSource();
        isBeta = release.Version.IsBeta;
        var progress = new Progress<double>(done => { if (cancel == stop && done - shown.Downloaded is >= 0.01 or < 0) shown.Downloaded = done; });
        try
        {
            await silent.Stop();
            var started = await updater.Install(release, ((IProgress<double>)progress).Report, MayStart, IsAgreed, disconnect, () => shown.Step = UpdateStep.Asking, stop.Token);
            waitsForApp = started == Started.ByService;
            // An installer without windows says nothing when it fails, and this app is gone by then.
            if (waitsForApp) silent.Started(release.Version, isByUser: true);
            (shown.Step, lastLook) = (started == Started.No ? UpdateStep.None : UpdateStep.Installing, time.GetTimestamp());
        }
        catch (OperationCanceledException) { shown.Step = UpdateStep.None; }
        catch (UpdateFailed e) { (shown.Step, shown.Problem) = (UpdateStep.None, e.Problem); }
        finally { cancel = null; }

        async Task<Consent> MayStart()
        {
            // The installer closes the app, and with it what is just being typed.
            while (IsTyping) await Task.Delay(Moment, time, stop.Token);
            // Made while it downloaded.
            var now = Connection;
            if (now != null && now != agreed && !await Ask(now.Profile) || isBeta && !shown.GetsBetas) return Consent.No;
            agreed = now;
            shown.Step = UpdateStep.Starting;
            return now == null ? Consent.Yes : Consent.YesAndDisconnect;
        }

        async Task<bool> IsAgreed() => Connection == agreed && (agreed?.Profile is not { } profile || await isStill(profile));
    }

    /// <param name="Profile">Null: of another user of this PC.</param>
    /// <param name="Run">`ProfileState.Run`</param>
    private sealed record Ending(ProfileState? Profile, object? Run);

    /// What the update would end, or null for nothing.
    private Ending? Connection => app.Active is { } profile ? new(profile, profile.Run) : updater.Installer.HasConnection ? new(null, null) : null;

    private Task<bool> Ask(ProfileState? profile)
    {
        var question = new UpdateQuestion(profile, app);
        desktop.ShowWindow();
        app.Dialog = question;
        return question.Answer;
    }
}
