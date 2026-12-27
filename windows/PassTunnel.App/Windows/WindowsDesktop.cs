using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Styling;
using PassTunnel.App.Live;
using PassTunnel.App.State;

namespace PassTunnel.App.Windows;

internal sealed class WindowsDesktop(Window window, Window flyout, Action exit) : IDesktop
{
    /// Set as soon as there is a state to show in it.
    public TrayIcon? Tray { get; set; }

    /// What the last notification was about.
    public ProfileState? Notified { get; private set; }

    public bool IsWindowVisible => window is { IsVisible: true, WindowState: not WindowState.Minimized };

    public bool IsWindowOpen => window.IsVisible || flyout.IsVisible;

    public void ShowWindow()
    {
        flyout.Hide();
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public Task ShowUpdate() => UpdateWindow.Open(window.TryGetPlatformHandle()?.Handle ?? 0, window.ActualThemeVariant == ThemeVariant.Dark);
    public void HideUpdate() => UpdateWindow.Close();

    public void Exit() => exit();

    public void Notify(Notice notice)
    {
        Notified = notice.Profile;
        Tray?.Notify(notice.Title, notice.Text);
    }

    public void Open(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { /* No program for it, or the user said no. */ }
    }

    public Task<IReadOnlyList<GrayPicture>> TakeScreens(CancellationToken stop) =>
        ScreenPictures.Take([.. new[] { window, flyout }.Select(one => one.TryGetPlatformHandle()?.Handle ?? 0).Where(handle => handle != 0)], stop);

    public bool StartsWithWindows { get => StartupEntry.IsOn; set => StartupEntry.IsOn = value; }

    /// Lets the app that is already running come to the front, which Windows allows only the program the user has just started.
    public static void LetOthersComeToFront() => AllowSetForegroundWindow(uint.MaxValue);

    [DllImport("user32")]
    private static extern bool AllowSetForegroundWindow(uint process);
}
