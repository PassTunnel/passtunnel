using Avalonia;
using Avalonia.Controls;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActualTransparencyLevelProperty) Classes.Set("mica", ActualTransparencyLevel == WindowTransparencyLevel.Mica);
    }

    /// Closing the window leaves the app in the notification area, with its connection. Quit is in the flyout.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.CloseReason != WindowCloseReason.WindowClosing) return;
        e.Cancel = true;
        Hide();
        (DataContext as AppState)?.WindowClosed();
    }
}
