using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// What is seen while an update exchanges the files of this app (windows/PassTunnel.UpdateWindow, issue #482). A program of its own, because this one has to end.
/// The last app opens it, the next one takes its place over and closes it.
internal static class UpdateWindow
{
    private const string File = "PassTunnel.Update.exe", Class = "PassTunnel.UpdateWindow";

    /// The setup waits a minute for the app. Windows can look at a new program for some seconds before it runs.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static nint Current => FindWindowW(Class, null);

    /// Puts it behind the window of the app and waits until it is drawn. An update goes on without it if that does not work.
    public static async Task Open(nint window, bool isDark)
    {
        try
        {
            // The files of the installed folder are about to be exchanged, and nothing may run from there.
            var copy = Path.Combine(DiskFiles.DefaultRoot, "update-window", File);
            using var program = await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                System.IO.File.Copy(Path.Combine(AppContext.BaseDirectory, File), copy, overwrite: true);
                return Process.Start(new ProcessStartInfo(copy, [$"{(long)window}", isDark ? "dark" : "light"])
                {
                    UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory
                });
            });
            if (program == null) return;
            AllowSetForegroundWindow((uint)program.Id);
            try
            {
                using var limit = new CancellationTokenSource(Patience);
                await program.StandardOutput.ReadLineAsync(limit.Token);
            }
            // It would come up when nobody waits for it any more.
            catch (OperationCanceledException) { program.Kill(); }
        }
        // There is no such file beside a build that is not installed.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) { }
    }

    public static void Close()
    {
        if (Current is not 0 and var window) PostMessageW(window, 0x10 /* WM_CLOSE */, 0, 0);
    }

    /// For an app that the user has opened meanwhile, which has to end.
    /// <returns>Whether there is one.</returns>
    public static bool ComeToFront()
    {
        const int restore = 9;
        if (Current is not (not 0 and var window)) return false;
        if (IsIconic(window)) ShowWindow(window, restore);
        SetForegroundWindow(window);
        return true;
    }

    /// Before the window of the new app is shown: puts it where the update was seen, and closes that one when this is drawn above it.
    public static void TakeOver(Window window)
    {
        if (Current is not (not 0 and var from)) return;
        var placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
        if (window.TryGetPlatformHandle()?.Handle is { } handle and not 0 && !IsIconic(from) && GetWindowRect(from, out var area) && GetWindowPlacement(from, ref placement))
        {
            const uint noOrder = 0x4, noActivate = 0x10;
            var isMaximized = IsZoomed(from);
            if (isMaximized) area = placement.Normal;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            void Put() => SetWindowPos(handle, 0, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top, noOrder | noActivate);
            Put();
            if (isMaximized) window.WindowState = WindowState.Maximized;
            // Avalonia can have a size of its own in mind when it shows the window.
            else window.Opened += (_, _) => Put();
        }
        window.Opened += (_, _) => window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => Close()));
        // Without a frame, for example because the screen is locked.
        DispatcherTimer.RunOnce(Close, TimeSpan.FromSeconds(5));
    }

    /// RECT
    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }

    /// WINDOWPLACEMENT
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public uint Length, Flags, Show;
        public int MinimizedX, MinimizedY, MaximizedX, MaximizedY;
        public Area Normal;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string name, string? title);
    [DllImport("user32")] private static extern bool PostMessageW(nint window, uint message, nint wide, nint @long);
    [DllImport("user32")] private static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int how);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern bool IsZoomed(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint window, ref Placement placement);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int left, int top, int width, int height, uint flags);
}
