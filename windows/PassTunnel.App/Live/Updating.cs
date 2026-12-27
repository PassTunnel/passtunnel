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
    private readonly Func<Task<IReadOnlyDictionary<string, string>>> sessions;
    private readonly Func<IReadOnlyDictionary<ProfileState, string?>, Task<bool>> disconnect;
    private readonly Action leave;
    private CancellationTokenSource? cancel;
    private bool isBeta, waitsForApp, isLeaving;
    private long lastLook;

    /// <param name="sessions">What the service calls the connection of each profile. None when there is no answer.</param>
    /// <param name="disconnect">Ends those and no other. Without a name there is only a next try to call off. Returns whether it has.</param>
    /// <param name="leave">Ends the app.</param>
    public Updating(AppState app, Updates updates, Updater updater, SilentUpdate silent, IDesktop desktop, TimeProvider time, Func<Task<IReadOnlyDictionary<string, string>>> sessions,
        Func<IReadOnlyDictionary<ProfileState, string?>, Task<bool>> disconnect, Action leave) =>
        (this.app, this.updates, this.updater, this.silent, this.desktop, this.time, this.sessions, this.disconnect, this.leave, shown) =
            (app, updates, updater, silent, desktop, time, sessions, disconnect, leave, app.Settings);

    /// Something is just being typed or answered.
    private bool IsTyping => app.Dialog != null || app.Page is ReviewState;

    /// Several times a second.
    public void Tick()
    {
        // Not wanted any more.
        if (isBeta && !shown.GetsBetas) Cancel();
        if (isLeaving || shown.Step != UpdateStep.Installing || time.GetElapsedTime(lastLook) < Poll) return;
        lastLook = time.GetTimestamp();
        // Not sooner: the setup needs a minute or two, in which nothing would be left to say that it works, and it can still find something in the way.
        if (waitsForApp && !IsTyping && updater.Installer is { WaitsForApp: true, Last.ExitCode: null })
        {
            LeaveForSetup();
            return;
        }
        // An installer that got as far as closing the app also starts it again, so this one is still here because it ended before.
        if (updater.Installer.Last is { ExitCode: null }) return;
        (shown.Step, shown.Problem) = (UpdateStep.None, UpdateProblem.Failed);
    }

    /// Whoever has the window open sees another one in its place until the next app is there. Nobody misses a window that is closed.
    private async void LeaveForSetup()
    {
        isLeaving = true;
        if (desktop.IsWindowVisible) await desktop.ShowUpdate();
        if (updater.Installer.WaitsForApp && !IsTyping) leave();
        else
        {
            // The setup has given up meanwhile, and `Tick` says so. Or the user has opened a form, and it tries again after that.
            desktop.HideUpdate();
            isLeaving = false;
        }
    }

    public void Cancel() => cancel?.Cancel();

    /// `passtunnel update` has handed one to the service, which waits for this app to end.
    public void Follow()
    {
        if (shown.Step == UpdateStep.None) (shown.Step, shown.Problem, waitsForApp, lastLook) = (UpdateStep.Installing, null, true, 0);
    }

    public async void Start()
    {
        if (cancel != null || shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        shown.Problem = null;
        // What the user has clicked.
        var offer = shown.NewVersion;
        using var stop = cancel = new CancellationTokenSource();
        isBeta = false;
        try
        {
            // First of all, so that nobody waits for a download that is not wanted then.
            var agreed = await Connection();
            if (agreed != null && !await Ask(agreed.Profiles)) return;
            // The list can be a day old, and a release can have been taken back. Another one is shown now, and needs another click.
            if (await updates.Look() is not { } release || release.Version != offer) return;

            (shown.Downloaded, shown.Step) = (0, UpdateStep.Downloading);
            isBeta = release.Version.IsBeta;
            var progress = new Progress<double>(done => { if (cancel == stop && done - shown.Downloaded is >= 0.01 or < 0) shown.Downloaded = done; });
            await silent.Stop();
            var started = await updater.Install(release, ((IProgress<double>)progress).Report, MayStart, IsAgreed, async () => agreed is { HasNames: true } && await disconnect(agreed.Named), () => shown.Step = UpdateStep.Asking, stop.Token);
            waitsForApp = started == Started.ByService;
            // An installer without windows says nothing when it fails, and this app is gone by then.
            if (waitsForApp) silent.Started(release.Version, isByUser: true);
            (shown.Step, lastLook) = (started == Started.No ? UpdateStep.None : UpdateStep.Installing, time.GetTimestamp());

            async Task<Consent> MayStart()
            {
                // The installer closes the app, and with it what is just being typed.
                while (IsTyping) await Task.Delay(Moment, time, stop.Token);
                // Made while it downloaded.
                var now = await Connection();
                if (now != null && agreed?.Covers(now) != true && !await Ask(now.Profiles) || isBeta && !shown.GetsBetas) return Consent.No;
                agreed = now;
                shown.Step = UpdateStep.Starting;
                return now == null ? Consent.Yes : Consent.YesAndDisconnect;
            }

            async Task<bool> IsAgreed() => agreed is { IsOther: true } or { HasNames: true } && await Connection() is { } now && now.IsOther == agreed.IsOther && agreed.Covers(now);
        }
        catch (OperationCanceledException) { shown.Step = UpdateStep.None; }
        catch (UpdateFailed e) { (shown.Step, shown.Problem) = (UpdateStep.None, e.Problem); }
        finally { cancel = null; }
    }

    /// <param name="Profiles">None: it is of another user of this PC, of which nobody else learns more.</param>
    /// <param name="Sessions">What the service calls them, by profile. Without that nobody can agree to an end.</param>
    private sealed record Ending(IReadOnlyList<ProfileState> Profiles, IReadOnlyDictionary<string, string> Sessions)
    {
        public bool IsOther => Profiles.Count == 0;
        public bool HasNames => !IsOther && Sessions.Count > 0;
        public IReadOnlyDictionary<ProfileState, string?> Named => Profiles.ToDictionary(profile => profile, profile => Sessions.GetValueOrDefault(profile.Id));

        /// Whether a yes to this one is a yes to `now` as well. It is when some have ended since, and not when there is another one, also of the same profile.
        public bool Covers(Ending now) => IsOther == now.IsOther && !now.Profiles.Except(Profiles).Any()
            && now.Sessions.All(session => Profiles.Any(profile => profile.Id == session.Key) && Sessions.GetValueOrDefault(session.Key) == session.Value);
    }

    /// What the update would end, or null for nothing.
    private async Task<Ending?> Connection()
    {
        if (app.Connections.Count == 0) return updater.Installer.HasConnection ? new([], new Dictionary<string, string>()) : null;
        var now = await sessions();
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
