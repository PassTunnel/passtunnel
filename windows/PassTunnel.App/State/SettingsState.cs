namespace PassTunnel.App.State;

public enum AppTheme { System, Light, Dark }

public sealed class SettingsState(AppState app, IAppActions actions) : Observable
{
    private bool startWithWindows, waitForFreshCode = true, notifyOnDrop = true, isServiceRunning = true;
    private int clearCodeIndex = 1, themeIndex;

    public bool StartWithWindows { get => startWithWindows; set => Set(ref startWithWindows, value); }
    public bool WaitForFreshCode { get => waitForFreshCode; set => Set(ref waitForFreshCode, value); }
    public bool NotifyOnDrop { get => notifyOnDrop; set => Set(ref notifyOnDrop, value); }
    public bool IsServiceRunning { get => isServiceRunning; set => Set(ref isServiceRunning, value); }

    public IReadOnlyList<string> ClearCodeTimes { get; } = [Texts.After30, Texts.After60, Texts.After120];
    public int ClearCodeIndex { get => clearCodeIndex; set => Set(ref clearCodeIndex, value); }

    public IReadOnlyList<string> Themes { get; } = [Texts.ThemeSystem, Texts.ThemeLight, Texts.ThemeDark];
    public int ThemeIndex { get => themeIndex; set => Set(ref themeIndex, value); }
    public AppTheme Theme => (AppTheme)themeIndex;

    public bool IsServiceStopped => !isServiceRunning;
    public string ServiceText => isServiceRunning ? Texts.ServiceRunning : Texts.ServiceStopped;
    public string VersionText { get; init; } = string.Format(Texts.Version, typeof(SettingsState).Assembly.GetName().Version?.ToString(3));

    public Command Back => new(app.CloseSettings);
    public Command OpenLicenses => new(() => actions.OpenPage(AppPage.Licenses));
    public Command OpenPrivacy => new(() => actions.OpenPage(AppPage.Privacy));
    public Command OpenSource => new(() => actions.OpenPage(AppPage.SourceCode));
}
