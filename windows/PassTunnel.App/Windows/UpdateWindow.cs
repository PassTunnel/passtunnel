using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Threading;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// What is seen while an update exchanges the files of this app (windows/PassTunnel.UpdateWindow, issue #482). A program of its own, because this one has to end.
/// The last app opens it, or one that is opened by hand meanwhile and has to end too (issue #484). The next one takes its place over and closes it.
internal static class UpdateWindow
{
    private const string File = "PassTunnel.Update.exe", Class = "PassTunnel.UpdateWindow";

    /// For all of it, the copy too: the setup waits a minute for the app, and Windows can look at a new program for some seconds before it runs.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// Nothing may run from the installed folder while its files are exchanged, nor be read there.
    private static readonly string Copy = Path.Combine(DiskFiles.DefaultRoot, "update-window", File);

    private static nint Current => FindWindowW(Class, null);

    public static bool IsThere => Current != 0;

    /// Before an update is handed over: from then on the files can be exchanged. An update goes on without it if that does not work.
    public static void Prepare()
    {
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Copy)!);
                System.IO.File.Copy(Path.Combine(AppContext.BaseDirectory, File), Copy, overwrite: true);
            }
            // There is no such file beside a build that is not installed. And one that runs stays as it is.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }).Wait(TimeSpan.FromSeconds(10));
    }

    /// For an app that the user has opened while an update is at work. In the middle of the screen, and it opens the app at the end if nobody else does.
    /// This program is in the way of the setup, so it does not wait long.
    /// <returns>Whether it was started.</returns>
    public static bool OpenAlone(bool isDark)
    {
        var start = Task.Run(() =>
        {
            try
            {
                using var program = Process.Start(new ProcessStartInfo(Copy, ["0", isDark ? "dark" : "light"]) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory });
                if (program != null) AllowSetForegroundWindow((uint)program.Id);
                return program != null;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { return false; }
        });
        return start.Wait(TimeSpan.FromSeconds(5)) && start.Result;
    }

    /// Puts it behind the window of the app and waits until it is drawn. An update goes on without it if that does not work.
    public static async Task Open(nint window, bool isDark)
    {
        using var limit = new CancellationTokenSource(Patience);
        try { await Task.Run(() => Start(window, isDark, limit.Token)).WaitAsync(limit.Token); }
        catch (OperationCanceledException) { }
    }

    private static async Task Start(nint window, bool isDark, CancellationToken limit)
    {
        try
        {
            Prepare();
            if (limit.IsCancellationRequested) return;
            using var program = Process.Start(new ProcessStartInfo(Copy, [$"{(long)window}", isDark ? "dark" : "light"])
            {
                UseShellExecute = false, RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory
            });
            if (program == null) return;
            AllowSetForegroundWindow((uint)program.Id);
            try { await program.StandardOutput.ReadLineAsync(limit); }
            // It would come up when nobody waits for it any more.
            catch (OperationCanceledException) { program.Kill(); }
        }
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
        // Without waiting for that program: this one is in the way of the setup as long as it runs.
        if (IsIconic(window)) ShowWindowAsync(window, restore);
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
            if (isMaximized) area = OnScreen(placement.Normal, from);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            void Put() => SetWindowPos(handle, 0, area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top, noOrder | noActivate);
            Put();
            if (isMaximized) window.WindowState = WindowState.Maximized;
            // Avalonia can have a size of its own in mind when it shows the window.
            else Once(Put);
        }
        Once(() => window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => Close())));
        // Without a frame, for example because the screen is locked.
        DispatcherTimer.RunOnce(Close, TimeSpan.FromSeconds(5));

        // It opens again each time after it was closed to the notification area, and then where the user has left it.
        void Once(Action action)
        {
            window.Opened += Opened;

            void Opened(object? sender, EventArgs e)
            {
                window.Opened -= Opened;
                action();
            }
        }
    }

    /// Windows counts the place of a window that is not maximized from the corner that the taskbar leaves free.
    private static Area OnScreen(Area area, nint window)
    {
        const uint nearest = 2;
        var screen = new ScreenOf { Size = (uint)Marshal.SizeOf<ScreenOf>() };
        if (!GetMonitorInfoW(MonitorFromWindow(window, nearest), ref screen)) return area;
        var (right, down) = (screen.Free.Left - screen.All.Left, screen.Free.Top - screen.All.Top);
        return new() { Left = area.Left + right, Top = area.Top + down, Right = area.Right + right, Bottom = area.Bottom + down };
    }

    /// RECT
    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }

    /// MONITORINFO
    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenOf
    {
        public uint Size;
        public Area All, Free;
        public uint Flags;
    }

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
    [DllImport("user32")] private static extern bool ShowWindowAsync(nint window, int how);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window, uint otherwise);
    [DllImport("user32")] private static extern bool GetMonitorInfoW(nint screen, ref ScreenOf about);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern bool IsZoomed(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint window, ref Placement placement);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint after, int left, int top, int width, int height, uint flags);
}
