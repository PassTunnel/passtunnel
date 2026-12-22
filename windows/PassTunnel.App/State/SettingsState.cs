namespace PassTunnel.App.State;

public enum AppTheme { System, Light, Dark }

/// Whether this user can connect with the Windows service.
/// `NeedsSignIn`: the user is in the group, but Windows looks at that only when somebody signs in.
public enum ServiceState { Ready, NotRunning, NotInstalled, NoAccess, NeedsSignIn }

/// What the last question whether there is a newer version came to.
public enum UpdateState { Unknown, Checking, UpToDate, Available, Failed }

public sealed class SettingsState(AppState app, IAppActions actions) : Observable
{
    private bool startWithWindows, waitForFreshCode = true, notifyOnDrop = true, checkForUpdates = true;
    private ServiceState service;
    private int clearCodeIndex = 1, themeIndex;
    private UpdateState update;
    private Version? newVersion;
    private DateTimeOffset? lastUpdateCheck;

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
        ServiceState.NeedsSignIn => Texts.ServiceNeedsSignIn,
        _ => Texts.ServiceNoAccess
    };
    public Command OpenSetup => new(() => app.ShowSetup(service));
    public Version AppVersion { get; } = Version.Parse(typeof(SettingsState).Assembly.GetName().Version!.ToString(3));
    public string VersionText { get; init; } = string.Format(Texts.Version, typeof(SettingsState).Assembly.GetName().Version?.ToString(3));

    public bool CheckForUpdates { get => checkForUpdates; set => Set(ref checkForUpdates, value); }
    public UpdateState Update { get => update; set => Set(ref update, value); }

    /// One that can be installed and is newer than this. It stays while the app asks again.
    public Version? NewVersion { get => newVersion; set => Set(ref newVersion, value); }
    public bool HasNewVersion => newVersion != null;
    public DateTimeOffset? LastUpdateCheck { get => lastUpdateCheck; set => Set(ref lastUpdateCheck, value); }
    public string LastUpdateCheckText => string.Format(Texts.LastChecked, lastUpdateCheck?.ToString("g") ?? Texts.Never);
    public string NewVersionText => string.Format(Texts.UpdateAvailable, newVersion);
    public string UpdateText => update switch
    {
        UpdateState.Checking => Texts.UpdateChecking,
        UpdateState.Failed => Texts.UpdateFailed,
        _ when HasNewVersion => NewVersionText,
        UpdateState.UpToDate => Texts.UpdateNone,
        _ => Texts.Updates
    };
    public bool CanCheckForUpdates => update != UpdateState.Checking;
    public Command CheckNow => new(actions.CheckForUpdates);
    public Command OpenDownload => new(() => actions.OpenPage(AppPage.NewVersion));

    public Command Back => new(app.CloseSettings);
    public Command OpenLicenses => new(() => actions.OpenPage(AppPage.Licenses));
    public Command OpenPrivacy => new(() => actions.OpenPage(AppPage.Privacy));
    public Command OpenSource => new(() => actions.OpenPage(AppPage.SourceCode));
}
