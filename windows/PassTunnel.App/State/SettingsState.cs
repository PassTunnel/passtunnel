namespace PassTunnel.App.State;

public enum AppTheme { System, Light, Dark }

/// Whether this user can connect with the Windows service.
public enum ServiceState { Ready, NotRunning, NotInstalled, NoAccess }

public sealed class SettingsState(AppState app, IAppActions actions) : Observable
{
    private bool startWithWindows, waitForFreshCode = true, notifyOnDrop = true;
    private ServiceState service;
    private int clearCodeIndex = 1, themeIndex;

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
        _ => Texts.ServiceNoAccess
    };
    public Command OpenSetup => new(() => app.ShowSetup(service));
    public string VersionText { get; init; } = string.Format(Texts.Version, typeof(SettingsState).Assembly.GetName().Version?.ToString(3));

    public Command Back => new(app.CloseSettings);
    public Command OpenLicenses => new(() => actions.OpenPage(AppPage.Licenses));
    public Command OpenPrivacy => new(() => actions.OpenPage(AppPage.Privacy));
    public Command OpenSource => new(() => actions.OpenPage(AppPage.SourceCode));
}
