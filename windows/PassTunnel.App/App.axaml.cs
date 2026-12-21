using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using PassTunnel.App.Example;
using PassTunnel.App.State;
using PassTunnel.App.Views;

namespace PassTunnel.App;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) Start(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    /// Example data until the app talks to the service.
    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var state = ExampleData.App(DateTimeOffset.Now);
        var window = new MainWindow { DataContext = state };
        var flyout = new FlyoutWindow { DataContext = state };
        desktop.MainWindow = window;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var tray = new TrayIcon { ToolTipText = state.TrayTip, Icon = TrayImage(state), IsVisible = true };
        tray.Clicked += (_, _) => flyout.Toggle();
        TrayIcon.SetIcons(this, [tray]);
        var tip = state.TrayTip;
        state.PropertyChanged += (_, _) =>
        {
            if (state.TrayTip == tip) return;
            (tip, tray.ToolTipText, tray.Icon) = (state.TrayTip, state.TrayTip, TrayImage(state));
        };

        state.Settings.PropertyChanged += (_, _) => RequestedThemeVariant = state.Settings.Theme switch
        {
            AppTheme.Light => ThemeVariant.Light,
            AppTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        var actions = (ExampleActions)state.Actions;
        actions.WindowWanted = () =>
        {
            flyout.Hide();
            window.Show();
            window.Activate();
        };
        actions.QuitWanted = () => desktop.Shutdown();

        var clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        clock.Tick += (_, _) => ExampleData.Tick(state, DateTimeOffset.Now);
        clock.Start();
    }

    private static WindowIcon TrayImage(AppState state) =>
        new(AssetLoader.Open(new Uri($"avares://PassTunnel/Assets/{(state.Active?.IsUp == true ? "PassTunnel" : "NotConnected")}.ico")));
}
