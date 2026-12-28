using PassTunnel.App.State;
using PassTunnel.Shared;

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
    private readonly Func<Task<IReadOnlyDictionary<string, string>>> sessions;
    private readonly Func<IReadOnlyDictionary<ProfileState, string?>, Task<bool>> disconnect;
    private readonly Action leave;
    private CancellationTokenSource? cancel;
    private bool isBeta;
    private long lastLook;

    /// <param name="sessions">What the service calls the connection of each profile. None when there is no answer.</param>
    /// <param name="disconnect">Ends those and no other. Without a name there is only a next try to call off. Returns whether it has.</param>
    /// <param name="leave">Ends the app.</param>
    public Updating(AppState app, Updates updates, Updater updater, SilentUpdate silent, IDesktop desktop, TimeProvider time, Func<Task<IReadOnlyDictionary<string, string>>> sessions,
        Func<IReadOnlyDictionary<ProfileState, string?>, Task<bool>> disconnect, Action leave) =>
        (this.app, this.updates, this.updater, this.silent, this.desktop, this.time, this.sessions, this.disconnect, this.leave, shown) =
            (app, updates, updater, silent, desktop, time, sessions, disconnect, leave, app.Settings);

    /// The app ends in a moment, and the window of the update is there or about to be.
    public bool IsLeaving { get; private set; }

    /// Something is just being typed or answered.
    private bool IsTyping => app.Dialog != null || app.Page is ReviewState;

    /// Several times a second.
    public void Tick()
    {
        // Not wanted any more.
        if (isBeta && !shown.GetsBetas) Cancel();
        if (IsLeaving || shown.Step != UpdateStep.Installing || time.GetElapsedTime(lastLook) < Poll) return;
        lastLook = time.GetTimestamp();
        // Not sooner: the setup needs a minute or two, in which nothing would be left to say that it works, and it can still find something in the way.
        if (!IsTyping && updater.Installer is { WaitsForApp: true, Last.ExitCode: null })
        {
            LeaveForSetup();
            return;
        }
        // An installer that got as far as closing the app also starts it again, so this one is still here because it ended before.
        if (updater.Installer.Last is { ExitCode: null }) return;
        (shown.Step, shown.Problem) = (UpdateStep.None, UpdateProblem.Failed);
    }

    /// Whoever has the window open sees another one in its place until the next app is there, which opens its own. Nobody misses a window that is closed.
    private async void LeaveForSetup()
    {
        IsLeaving = true;
        if (desktop.IsWindowVisible) await desktop.ShowUpdate();
        if (updater.Installer.WaitsForApp && !IsTyping) leave();
        else
        {
            // The setup has given up meanwhile, and `Tick` says so. Or the user has opened a form, and it tries again after that.
            desktop.HideUpdate();
            IsLeaving = false;
        }
    }

    public void Cancel() => cancel?.Cancel();

    /// `passtunnel update` has handed one to the service, or `SilentUpdate` had when the user clicked. Its setup waits for this app to end.
    public void Follow()
    {
        if (shown.Step == UpdateStep.None && !Follows()) Wait(null);
    }

    /// Whoever has asked for the one that is being installed already: the click has what it wants, and the setup waits for this app.
    private bool Follows()
    {
        if (updater.Installer.Last is not { ExitCode: null } running) return false;
        Wait(running.Version);
        return true;
    }

    private void Wait(ReleaseVersion? version)
    {
        // An installer without windows says nothing when it fails, and this app is gone by then. The next one does.
        if (version != null) silent.Started(version, isByUser: true);
        (shown.Step, shown.Problem, lastLook) = (UpdateStep.Installing, null, time.GetTimestamp());
    }

    public async void Start()
    {
        if (cancel != null || shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        shown.Problem = null;
        // What the user has clicked.
        var offer = shown.NewVersion;
        var wasCancelled = false;
        using var stop = cancel = new CancellationTokenSource();
        isBeta = false;
        try
        {
            if (silent.IsAsking) shown.Step = UpdateStep.Starting;
            await silent.Claim();
            shown.Step = UpdateStep.None;
            if (Follows()) return;
            // Before the download, so that nobody waits for one that is not wanted then.
            var agreed = await Connection();
            if (agreed != null && !await Ask(agreed.Profiles)) return;
            // The list can be a day old, and a release can have been taken back. Another one is shown now, and needs another click.
            var found = await updates.Look();
            // `passtunnel update` was quicker, and this app follows it already.
            if (shown.Step != UpdateStep.None) return;
            if (found is not { } release || release.Version != offer)
            {
                if (shown.Update == UpdateState.Failed) shown.Problem = UpdateProblem.NoAnswer;
                return;
            }

            if (!shown.IsFetching) shown.Downloaded = 0;
            // One that is there is only looked at again.
            var hasAll = false;
            shown.Step = shown.IsReady ? UpdateStep.Starting : UpdateStep.Downloading;
            isBeta = release.Version.IsBeta;
            var progress = new Progress<double>(done =>
            {
                if (cancel != stop || hasAll) return;
                if (done - shown.Downloaded is >= 0.01 or < 0) shown.Downloaded = done;
                // It was not whole any more.
                shown.Step = UpdateStep.Downloading;
            });
            await silent.Join(release.Version, stop.Token);
            if (await updater.Install(release, ((IProgress<double>)progress).Report, MayStart, async () => agreed is { HasNames: true } && await disconnect(agreed.Named), stop.Token))
                Wait(release.Version);
            else shown.Step = UpdateStep.None;

            async Task<Consent> MayStart()
            {
                hasAll = true;
                // The installer closes the app, and with it what is just being typed.
                for (; IsTyping; await Task.Delay(Moment, time, stop.Token)) shown.Step = UpdateStep.Waiting;
                shown.Step = UpdateStep.Starting;
                // Made while it downloaded.
                var now = await Connection();
                if (now != null && agreed?.Covers(now) != true && !await Ask(now.Profiles) || isBeta && !shown.GetsBetas) return Consent.No;
                agreed = now;
                return now == null ? Consent.Yes : Consent.YesAndDisconnect;
            }
        }
        catch (OperationCanceledException) { (shown.Step, wasCancelled) = (UpdateStep.None, true); }
        catch (UpdateFailed e) when (e.Problem == UpdateProblem.Busy && Follows()) { }
        catch (UpdateFailed e) { (shown.Step, shown.Problem) = (UpdateStep.None, e.Problem); }
        finally
        {
            cancel = null;
            silent.Release(wasCancelled);
        }
    }

    /// <param name="Sessions">What the service calls them, by profile. Without that nobody can agree to an end.</param>
    private sealed record Ending(IReadOnlyList<ProfileState> Profiles, IReadOnlyDictionary<string, string> Sessions)
    {
        public bool HasNames => Sessions.Count > 0;
        public IReadOnlyDictionary<ProfileState, string?> Named => Profiles.ToDictionary(profile => profile, profile => Sessions.GetValueOrDefault(profile.Id));

        /// Whether a yes to this one is a yes to `now` as well. It is when some have ended since, and not when there is another one, also of the same profile.
        public bool Covers(Ending now) => !now.Profiles.Except(Profiles).Any()
            && now.Sessions.All(session => Profiles.Any(profile => profile.Id == session.Key) && Sessions.GetValueOrDefault(session.Key) == session.Value);
    }

    /// What the update would end, or null for nothing.
    /// <exception cref="UpdateFailed">The service would not take it now, so nothing has to be downloaded for it.</exception>
    private async Task<Ending?> Connection()
    {
        var now = await sessions();
        if (Updater.Explain(shown.Service) is { } problem) throw new UpdateFailed(problem);
        if (updater.Installer.IsOpenElsewhere) throw new UpdateFailed(UpdateProblem.OtherUser);
        // Of this user, but not one that the app could end by the name of a profile. The list beside has a button for it.
        if (app.HasStrangers) throw new UpdateFailed(UpdateProblem.Connected);
        // The service tells nobody whose it is, and ends it for nobody.
        if (app.Connections.Count == 0 && updater.Installer.HasConnection) throw new UpdateFailed(UpdateProblem.OtherUser);
        // One can have ended or begun while the service answered.
        return app.Connections is { Count: > 0 } profiles ? new(profiles, now) : null;
    }

    private Task<bool> Ask(IReadOnlyList<ProfileState> profiles)
    {
        var question = new UpdateQuestion(profiles, app);
        desktop.ShowWindow();
        app.Dialog = question;
        return question.Answer;
    }
}
