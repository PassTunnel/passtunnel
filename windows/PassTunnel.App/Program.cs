using System.Runtime.InteropServices;
using Avalonia;
using PassTunnel.App.Live;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;

namespace PassTunnel.App;

internal static class Program
{
    /// Started by Windows: only the icon, no window.
    public const string InBackground = "--background";

    [STAThread]
    public static void Main(string[] args)
    {
        KeepMemoryOutOfReports();
        // The console host is in bin. Do not start the desktop or signal an existing window.
        if (string.Equals(Path.GetFileName(Path.GetDirectoryName(Environment.ProcessPath)), "bin", StringComparison.OrdinalIgnoreCase))
        {
            Environment.ExitCode = CommandLine.Start(args);
            return;
        }
        WindowsDesktop.LetOthersComeToFront();
        using var instance = SingleInstance.Start(DiskFiles.DefaultRoot, App.ShowFirst);
        if (instance == null) return;
        if (Load() is not { } library) return;
        App.Library = library;
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz().StartWithClassicDesktopLifetime(args);
    }

    /// Windows keeps a report of a crash, and may send it.
    internal static void KeepMemoryOutOfReports()
    {
        const uint noHeap = 1;
        _ = WerSetFlags(noHeap);
    }

    /// Null when the installed files are not complete, which the user is told: nothing works without the library.
    private static Library? Load()
    {
        const uint isError = 0x10;
        try { return new Library(new PassTunnelCore(Path.Combine(AppContext.BaseDirectory, Library.FileName))); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
        {
            MessageBoxW(0, string.Format(Texts.NotComplete, Library.FileName), "PassTunnel", isError);
            return null;
        }
    }

    [DllImport("kernel32")] private static extern int WerSetFlags(uint flags);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string title, uint kind);
}
