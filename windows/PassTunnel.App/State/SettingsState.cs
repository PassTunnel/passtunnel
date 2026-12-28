using System.Reflection;
using PassTunnel.Shared;

namespace PassTunnel.App.State;

public enum AppTheme { System, Light, Dark }

/// Whether this user can connect with the Windows service. `Limited`: it runs, but can only tell now who was a member at the sign-in, and this user was not.
public enum ServiceState { Ready, NotRunning, NotInstalled, NoAccess, Limited }

/// What the last question whether there is a newer version came to.
public enum UpdateState { Unknown, Checking, UpToDate, Available, Failed }

/// Where the installing of an update is.
/// `Waiting`: it is there, and the user has a form open that would be lost. `Starting`: the service checks it. `Installing`: the installer runs, and this app will close.
public enum UpdateStep { None, Downloading, Waiting, Starting, Installing }

/// Why an update was not installed. Nothing has changed then.
public enum UpdateProblem
{
    /// Also when it stopped in the middle.
    NoAnswer,

    /// The signature or the file is not right.
    NotGenuine,
    NoRoom,

    /// Somebody else has signed in to this desktop.
    NoDesktop,

    /// Only the service can install it. It is not there or does not answer, or this user may not ask it.
    NoService, NoAccess,

    /// Another user of this PC is connected, or has the app open. Nobody ends that for them.
    OtherUser,

    /// This user is, with something that the app was not told to end.
    Connected,

    /// The service takes no more tries for an hour.
    Later,

    /// `passtunnel update` is at work, or another installer.
    Busy,

    /// Not the installed app, or a build or a release without a signature for updates.
    NotFromHere,
    Failed
}

public sealed class SettingsState(AppState app, IAppActions actions) : Observable
{
    private bool startWithWindows, waitForFreshCode = true, notifyOnDrop = true, checkForUpdates = true, installsAutomatically = true, cannotUpdateItself, isFetching, isReady, getsBetas, installsUpdates;
    private ServiceState service;
    private int clearCodeIndex = 1, themeIndex;
    private UpdateState update;
    private ReleaseVersion? newVersion;
    private UpdateStep step;
    private UpdateProblem? problem;
    private double downloaded;
    private DateTimeOffset? lastUpdateCheck;
    private (ReleaseVersion Version, DateTimeOffset At)? lastUpdated;

    public bool StartWithWindows { get => startWithWindows; set => Set(ref startWithWindows, value); }
    public bool WaitForFreshCode { get => waitForFreshCode; set => Set(ref waitForFreshCode, value); }
    public bool NotifyOnDrop { get => notifyOnDrop; set => Set(ref notifyOnDrop, value); }
    public ServiceState Service { get => service; set => Set(ref service, value); }

    public IReadOnlyList<string> ClearCodeTimes { get; } = [Texts.After30, Texts.After60, Texts.After120];
    public int ClearCodeIndex { get => clearCodeIndex; set => Set(ref clearCodeIndex, value); }

    public IReadOnlyList<string> Themes { get; } = [Texts.ThemeSystem, Texts.ThemeLight, Texts.ThemeDark];
    public int ThemeIndex { get => themeIndex; set => Set(ref themeIndex, value); }
    public AppTheme Theme => (AppTheme)themeIndex;

    public bool IsServiceRunning => service == ServiceState.Ready;
    public bool IsServiceStopped => !IsServiceRunning;
    public string ServiceText => service switch
    {
        ServiceState.Ready => Texts.ServiceRunning,
        ServiceState.NotRunning => Texts.ServiceStopped,
        ServiceState.NotInstalled => Texts.ServiceMissing,
        ServiceState.Limited => Texts.ServiceLimited,
        _ => Texts.ServiceNoAccess
    };
    public Command OpenSetup => new(() => app.ShowSetup(service));

    /// The build adds the commit after a "+".
    public static ReleaseVersion AppVersion { get; } = ReleaseVersion.Parse(
        typeof(SettingsState).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0])!;
    public string VersionText { get; init; } = string.Format(Texts.Version, AppVersion);

    public bool CheckForUpdates { get => checkForUpdates; set => Set(ref checkForUpdates, value); }

    /// Counts only with `CheckForUpdates`.
    public bool InstallsAutomatically { get => installsAutomatically; set => Set(ref installsAutomatically, value); }

    /// It has tried several times.
    public bool CannotUpdateItself { get => cannotUpdateItself; set => Set(ref cannotUpdateItself, value); }
    public bool ShowsCannotUpdate => cannotUpdateItself && !HasProblem && checkForUpdates && installsAutomatically && step == UpdateStep.None;

    /// Null: never, or by an older version, which did not note it.
    public (ReleaseVersion Version, DateTimeOffset At)? LastUpdated { get => lastUpdated; set => Set(ref lastUpdated, value); }
    public bool WasUpdated => lastUpdated != null;
    public string? LastUpdatedText => lastUpdated is { } last ? string.Format(Texts.LastUpdated, last.Version, last.At.ToString("g")) : null;

    /// Off for whoever has a stable version, unless the user turns it on.
    public bool GetsBetas { get => getsBetas; set => Set(ref getsBetas, value); }
    public UpdateState Update { get => update; set => Set(ref update, value); }

    /// One that can be installed and is newer than this. It stays while the app asks again.
    public ReleaseVersion? NewVersion { get => newVersion; set => Set(ref newVersion, value); }
    public bool HasNewVersion => newVersion != null;
    public DateTimeOffset? LastUpdateCheck { get => lastUpdateCheck; set => Set(ref lastUpdateCheck, value); }
    public string LastUpdateCheckText => string.Format(Texts.LastChecked, lastUpdateCheck?.ToString("g") ?? Texts.Never);
    public string NewVersionText => string.Format(Texts.UpdateAvailable, newVersion);

    /// The new version is being downloaded without a click, or lies there and only has to be installed.
    public bool IsFetching { get => isFetching; set => Set(ref isFetching, value); }
    public bool IsReady { get => isReady; set => Set(ref isReady, value); }
    private string OfferText => isFetching ? string.Format(Texts.UpdateDownloading, newVersion) : isReady ? string.Format(Texts.UpdateReady, newVersion) : NewVersionText;
    public UpdateStep Step { get => step; set => Set(ref step, value); }

    /// Of the last try, also when the app was closed for it. It goes with the next one, with the next question to GitHub, and when the user has read it.
    public UpdateProblem? Problem { get => problem; set => Set(ref problem, value); }
    public Command HideProblem => new(() => Problem = null);

    /// From 0 to 1.
    public double Downloaded { get => downloaded; set => Set(ref downloaded, value); }
    public bool IsDownloading => step == UpdateStep.Downloading;
    public string UpdateText => step switch
    {
        UpdateStep.Downloading => string.Format(Texts.UpdateDownloading, newVersion),
        UpdateStep.Waiting => string.Format(Texts.UpdateWaiting, newVersion),
        UpdateStep.Starting => string.Format(Texts.UpdateStarting, newVersion),
        UpdateStep.Installing => Texts.UpdateInstalling,
        _ => update switch
        {
            UpdateState.Checking => Texts.UpdateChecking,
            UpdateState.Failed => Texts.UpdateFailed,
            _ when HasNewVersion => OfferText,
            UpdateState.UpToDate => Texts.UpdateNone,
            _ => Texts.Updates
        }
    };
    public bool HasProblem => problem != null;
    public string? ProblemText => problem switch
    {
        null => null,
        UpdateProblem.NoAnswer => Texts.UpdateCut,
        UpdateProblem.NotGenuine => Texts.UpdateNotGenuine,
        UpdateProblem.NoRoom => Texts.UpdateNoRoom,
        UpdateProblem.NoDesktop => Texts.UpdateNoDesktop,
        UpdateProblem.NoService => Texts.UpdateNoService,
        UpdateProblem.NoAccess => Texts.UpdateNoAccess,
        UpdateProblem.OtherUser => Texts.UpdateOtherUser,
        UpdateProblem.Connected => Texts.UpdateConnected,
        UpdateProblem.Later => Texts.UpdateLater,
        UpdateProblem.Busy => Texts.UpdateBusy,
        UpdateProblem.NotFromHere => Texts.UpdateNotFromHere,
        _ => Texts.UpdateNotInstalled
    };

    /// Whether this app can install the new version. If not, there is still the page.
    public bool InstallsUpdates { get => installsUpdates; set => Set(ref installsUpdates, value); }
    public bool ShowsInstall => InstallsUpdates && HasNewVersion && !CanCancel;
    public bool ShowsCheck => !ShowsInstall && !CanCancel;

    /// Until the service is asked.
    public bool CanCancel => step is UpdateStep.Downloading or UpdateStep.Waiting;

    /// What the main window says beside every page, and the flyout in one line.
    public bool ShowsUpdate => HasNewVersion || step != UpdateStep.None || HasProblem;
    public bool ShowsUpdateLine => HasNewVersion || step != UpdateStep.None;

    /// Without what only the page of the settings asks about: that GitHub did not answer today changes nothing about a version that is known.
    public string UpdateLine => step == UpdateStep.None && update == UpdateState.Failed ? OfferText : UpdateText;
    public bool ShowsProgress => IsDownloading || step == UpdateStep.None && isFetching;

    /// Nobody knows how long it takes.
    public bool ShowsWork => step is UpdateStep.Starting or UpdateStep.Installing;
    public bool OffersInstall => ShowsInstall && step == UpdateStep.None;
    public bool OffersPage => HasNewVersion && !InstallsUpdates && step == UpdateStep.None;

    public bool CanCheckForUpdates => update != UpdateState.Checking && step == UpdateStep.None;
    public Command CheckNow => new(actions.CheckForUpdates);
    public Command Install => new(actions.InstallUpdate);
    public Command CancelInstall => new(actions.CancelUpdate);
    public Command OpenDownload => new(() => actions.OpenPage(AppPage.NewVersion));

    public Command Open => app.OpenSettings;
    public Command Back => new(app.CloseSettings);
    public Command OpenLicenses => new(() => actions.OpenPage(AppPage.Licenses));
    public Command OpenPrivacy => new(() => actions.OpenPage(AppPage.Privacy));
    public Command OpenSource => new(() => actions.OpenPage(AppPage.SourceCode));
}
