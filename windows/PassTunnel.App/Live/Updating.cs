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
    private CancellationTokenSource? cancel;
    private long lastLook;

    public Updating(AppState app, Updates updates, Updater updater, IDesktop desktop, TimeProvider time)
    {
        (this.app, this.updates, this.updater, this.desktop, this.time, shown) = (app, updates, updater, desktop, time, app.Settings);
        shown.InstallsUpdates = updater.CanInstall;
        updater.Clear();
    }

    /// Several times a second.
    public void Tick()
    {
        if (shown.Step != UpdateStep.Installing || time.GetElapsedTime(lastLook) < Poll) return;
        lastLook = time.GetTimestamp();
        // An installer that got as far as closing the app also starts it again, so this one is still here because it ended before.
        if (updater.Installer.Last is { ExitCode: null }) return;
        (shown.Step, shown.Problem) = (UpdateStep.None, UpdateProblem.Failed);
    }

    public void Cancel() => cancel?.Cancel();

    public async void Start()
    {
        if (shown.Step != UpdateStep.None || shown.Update == UpdateState.Checking) return;
        shown.Problem = null;
        // First of all, so that nobody waits for a download that is not wanted then.
        ProfileState? agreed = null;
        if (app.Active is { } profile)
        {
            if (!await Ask(profile)) return;
            agreed = profile;
        }
        // The list can be a day old, and a release can have been taken back.
        if (await updates.Look() is not { } release) return;

        (shown.Downloaded, shown.Step) = (0, UpdateStep.Downloading);
        using var stop = cancel = new CancellationTokenSource();
        var progress = new Progress<double>(done => { if (cancel == stop && done - shown.Downloaded is >= 0.01 or < 0) shown.Downloaded = done; });
        try
        {
            var isStarted = await updater.Install(release, ((IProgress<double>)progress).Report, MayStart, stop.Token);
            (shown.Step, lastLook) = (isStarted ? UpdateStep.Installing : UpdateStep.None, time.GetTimestamp());
        }
        catch (OperationCanceledException) { shown.Step = UpdateStep.None; }
        catch (UpdateFailed e) { (shown.Step, shown.Problem) = (UpdateStep.None, e.Problem); }
        finally { cancel = null; }

        async Task<bool> MayStart()
        {
            // The installer closes the app, and with it what is just being typed.
            while (app.Dialog != null || app.Page is ReviewState) await Task.Delay(Moment, time, stop.Token);
            // Made while it downloaded.
            if (app.Active is { } now && now != agreed && !await Ask(now)) return false;
            shown.Step = UpdateStep.Asking;
            return true;
        }
    }

    private Task<bool> Ask(ProfileState profile)
    {
        var question = new UpdateQuestion(profile, app);
        desktop.ShowWindow();
        app.Dialog = question;
        return question.Answer;
    }
}
