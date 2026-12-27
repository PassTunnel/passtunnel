using System.Runtime.InteropServices;
using Microsoft.Win32;
using Avalonia;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;

namespace PassTunnel.App;

internal static class Program
{
    /// Started by Windows: only the icon, no window.
    public const string InBackground = "--background";

    /// Started by PassTunnel.Setup after a silent update, with the other word: no window whatever happens.
    public const string AfterUpdate = "--after-update";

    /// <param name="hasIcon">Without the icon there would be no way to the window.</param>
    /// <param name="isAsked">The app was started again meanwhile, by the user.</param>
    internal static bool OpensWindow(IReadOnlyList<string> args, bool hasIcon, bool isAsked) =>
        isAsked || !args.Contains(AfterUpdate) && (!hasIcon || !args.Contains(InBackground));

    [STAThread]
    public static void Main(string[] args)
    {
        KeepMemoryOutOfReports();
        // Started as `passtunnel`: before anything that knows of a window, or of the app that may be running.
        if (CommandLine.IsMeant)
        {
            Environment.ExitCode = CommandLine.Start(args);
            return;
        }
        WindowsDesktop.LetOthersComeToFront();
        using var instance = SingleInstance.Start(DiskFiles.DefaultRoot, App.ShowFirst, App.LeaveForUpdate, args.Contains(InBackground), App.Hear);
        if (instance == null) return;
        // An update has closed the app and is exchanging its files. A program of this folder that runs is in the way (issue #462).
        if (UpdateInstaller.IsAtWork)
        {
            if (!args.Contains(InBackground) && !UpdateWindow.ComeToFront() && !UpdateWindow.OpenAlone(IsDark)) SayWithoutProgram(Texts.UpdateAtWork);
            return;
        }
        if (Load(isQuiet: args.Contains(AfterUpdate)) is not { } library) return;
        App.Library = library;
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz().StartWithClassicDesktopLifetime(args);
    }

    /// Windows keeps a report of a crash, and may send it.
    internal static void KeepMemoryOutOfReports()
    {
        const uint noHeap = 1;
        _ = WerSetFlags(noHeap);
    }

    /// Without Avalonia, which takes a second to start.
    private static bool IsDark => Preferences.Load(new DiskFiles(DiskFiles.DefaultRoot)).Theme switch
    {
        AppTheme.Dark => true,
        AppTheme.Light => false,
        _ => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0
    };

    /// Null when the installed files are not complete, which the user is told: nothing works without the library.
    private static Library? Load(bool isQuiet)
    {
        const uint isError = 0x10;
        try { return new Library(new PassTunnelCore(Path.Combine(AppContext.BaseDirectory, Library.FileName))); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
        {
            if (!isQuiet) MessageBoxW(0, string.Format(Texts.NotComplete, Library.FileName), "PassTunnel", isError);
            return null;
        }
    }

    /// Windows itself shows it, in this session and for a minute, so this program can end at once.
    private static void SayWithoutProgram(string text)
    {
        const uint isInformation = 0x40, currentSession = uint.MaxValue;
        const string title = "PassTunnel";
        _ = WTSSendMessageW(0, currentSession, title, title.Length * sizeof(char), text, text.Length * sizeof(char), isInformation, 60, out _, false);
    }

    [DllImport("wtsapi32", CharSet = CharSet.Unicode)]
    private static extern int WTSSendMessageW(nint server, uint session, string title, int titleBytes, string text, int textBytes, uint style, uint seconds, out uint answer, bool waits);

    [DllImport("kernel32")] private static extern int WerSetFlags(uint flags);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string title, uint kind);
}
