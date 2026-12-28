using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Views;
using PassTunnel.App.Windows;
using TrayIcon = PassTunnel.App.Windows.TrayIcon;

namespace PassTunnel.App;

public sealed class App : Application
{
    /// Set before the app starts.
    internal static Library? Library { get; set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) Start(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow();
        var flyout = new FlyoutWindow();
        var windows = new WindowsDesktop(window, flyout, () => desktop.Shutdown());
        var state = LiveActions.Start(new Surroundings(
            new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), Library!, new PipeService(ServiceManager.IsInstalled), windows, new WindowsClipboard(), TimeProvider.System,
            UpdateInstaller.OfThisBuild, new WindowsNetwork()));
        var actions = (LiveActions)state.Actions;
        window.DataContext = flyout.DataContext = state;

        var tray = windows.Tray = new TrayIcon(TrayImage(state), state.TrayTip);
        tray.Clicked += flyout.Toggle;
        tray.NoticeClicked += () =>
        {
            if (windows.Notified is { } profile && state.Profiles.Contains(profile)) state.Selected = profile;
            windows.ShowWindow();
        };
        var tip = state.TrayTip;
        state.PropertyChanged += (_, _) =>
        {
            if (state.TrayTip == tip) return;
            tip = state.TrayTip;
            tray.Change(TrayImage(state), tip);
        };
        desktop.Exit += (_, _) => tray.Dispose();
        desktop.ShutdownRequested += (_, _) => actions.WindowsEnds();
        tray.FallsAsleep += actions.FallsAsleep;
        tray.WokeUp += actions.WokeUp;

        void ShowAgain()
        {
            windows.ShowWindow();
            // It can be the one who has asked for this. If the app is about to end for the setup, it is all that is left to see in a moment.
            if (!actions.IsLeavingForUpdate) UpdateWindow.Close();
        }
        void ShowTheme() => RequestedThemeVariant = state.Settings.Theme switch
        {
            AppTheme.Light => ThemeVariant.Light,
            AppTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ShowTheme();
        state.Settings.PropertyChanged += (_, _) => ShowTheme();

        var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        clock.Tick += (_, _) => actions.Tick();
        clock.Start();
        window.Activated += (_, _) => actions.CheckService();
        actions.CheckService();

        (showWindow, leaveForUpdate, hear) = (ShowAgain, actions.LeaveForUpdate, actions.Hear);
        // Whoever looks at the window of the update wants to see the app, also after an update that began by itself.
        if (Program.OpensWindow(desktop.Args ?? [], tray.IsThere, wantsWindow || UpdateWindow.IsThere))
        {
            UpdateWindow.TakeOver(window);
            windows.ShowWindow();
            return;
        }
        if (!tray.IsThere)
        {
            // After an update the taskbar can be busy. Until the icon is there, a start by the user shows the window.
            var again = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            again.Tick += (_, _) => { if (tray.TryShow()) again.Stop(); };
            again.Start();
        }
    }

    private static volatile Action? showWindow, leaveForUpdate;
    private static volatile Action<CommandNews>? hear;
    private static volatile bool wantsWindow;

    /// The app was started again. Called on any thread, and perhaps before this one is ready: the dispatcher must not be touched then,
    /// because it would belong to that thread.
    public static void ShowFirst()
    {
        wantsWindow = true;
        if (showWindow is { } show) Dispatcher.UIThread.Post(show);
    }

    /// Called on any thread too. One that is not ready yet is not told: the installer gives up, and it is tried again.
    public static void LeaveForUpdate()
    {
        if (leaveForUpdate is { } leave) Dispatcher.UIThread.Post(leave);
    }

    /// Called on any thread too. One that is not ready yet asks the service anyway, as soon as it is.
    public static void Hear(CommandNews news)
    {
        if (hear is { } tell) Dispatcher.UIThread.Post(() => tell(news));
    }

    private static byte[] TrayImage(AppState state)
    {
        using var file = AssetLoader.Open(new Uri($"avares://PassTunnel/Assets/{(state.IsAnyUp ? "PassTunnel" : "NotConnected")}.ico"));
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }
}
