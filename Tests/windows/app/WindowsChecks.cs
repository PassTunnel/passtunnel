using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The thin calls to Windows. For a machine that nobody works at: they use its clipboard and its notification area.
internal static class WindowsChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("DPAPI gives back what it encrypted, for the same purpose only", Encrypts),
        ("a copied code stays out of the history and the cloud", Marks),
        ("the clipboard is only cleared while it has the code", Clears),
        ("the icon answers clicks and shows notifications", Tray),
        ("one app at a time, and the second shows the first", () => DiskChecks.All.Single(check => check.Item1.StartsWith("one app")).Item2()),
        ("a write that is cut off leaves a whole file", () => DiskChecks.All.Single(check => check.Item1.Contains("cut off")).Item2()),
        ("the entry to start with Windows is made and removed", Startup),
        ("the service is asked through its real pipe", Pipe)
    ];

    private static void Encrypts()
    {
        var dpapi = new Dpapi();
        foreach (var secret in new[] { "", "a", Password, new string('k', 200_000) })
        {
            var data = dpapi.Protect(Encoding.UTF8.GetBytes(secret), "password");
            That(secret.Length < 5 || !Encoding.Latin1.GetString(data).Contains(secret), "it is not encrypted");
            Same(secret, Encoding.UTF8.GetString(dpapi.Unprotect(data, "password")), "the same again");
            Refuses(() => dpapi.Unprotect(data, "configuration"), "for another purpose");
            data[^10] ^= 1;
            Refuses(() => dpapi.Unprotect(data, "password"), "when it was changed");
        }
        Refuses(() => dpapi.Unprotect([1, 2, 3], "password"), "for anything");
    }

    private static void Refuses(Action action, string when)
    {
        try { action(); }
        catch (CryptographicException) { return; }
        throw new CheckFailed($"it decrypts {when}");
    }

    private static readonly string[] SecretMarks =
        ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    private static void Marks()
    {
        var clipboard = new WindowsClipboard();
        That(clipboard.Put("482913", isSecret: true) != null, "it was not copied");
        Same("482913", clipboard.Text, "text");
        foreach (var mark in SecretMarks) That(IsClipboardFormatAvailable(RegisterClipboardFormatW(mark)), $"no {mark}");
        That(clipboard.Put("Profile: Work", isSecret: false) != null, "it was not copied");
        foreach (var mark in SecretMarks) That(!IsClipboardFormatAvailable(RegisterClipboardFormatW(mark)), $"{mark} for what is no secret");
    }

    private static void Clears()
    {
        var clipboard = new WindowsClipboard();
        var put = clipboard.Put("482913", isSecret: true)!;
        clipboard.Clear(put);
        Same(null, clipboard.Text, "text after clearing");
        put = clipboard.Put("482913", isSecret: true)!;
        clipboard.Put("a letter", isSecret: false);
        clipboard.Clear(put);
        Same("a letter", clipboard.Text, "what somebody else copied");
        That(clipboard.Text != null, "it was cleared");
    }

    private static void Tray()
    {
        const uint message = 0x8001;
        const nint click = 0x10400, noticeClick = 0x10405;
        static byte[] Icon(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".ico"));
        using var icon = new Windows.TrayIcon(Icon("NotConnected"), "PassTunnel");
        var (clicks, notices) = (0, 0);
        icon.Clicked += () => clicks++;
        icon.NoticeClicked += () => notices++;
        var window = FindWindowW("PassTunnel.Tray", null);
        That(window != 0, "it has no window");
        SendMessageW(window, message, 0, click);
        SendMessageW(window, message, 0, noticeClick);
        Same((1, 1), (clicks, notices), "clicks");
        if (FindWindowW("Shell_TrayWnd", null) == 0)
        {
            Console.WriteLine("      this machine has no taskbar: the icon itself was not checked");
            return;
        }
        That(icon.IsThere, "Windows did not take the icon");
        icon.Change(Icon("PassTunnel"), "PassTunnel: connected to Work");
        That(icon.Notify("Work was disconnected", new string('x', 400)), "Windows did not take the notification");
        SendMessageW(window, RegisterWindowMessageW("TaskbarCreated"), 0, 0);
    }

    private static void Startup()
    {
        var before = StartupEntry.IsOn;
        StartupEntry.IsOn = true;
        That(StartupEntry.IsOn, "there is no entry");
        StartupEntry.IsOn = before;
        Same(before, StartupEntry.IsOn, "entry as before");
    }

    private static void Pipe()
    {
        var isInstalled = ServiceManager.IsInstalled();
        try
        {
            var reply = new PipeService(ServiceManager.IsInstalled).Send(new Request("status")).GetAwaiter().GetResult();
            That(isInstalled, "a service that is not installed answers");
            Console.WriteLine($"      the service answers {reply.Code}");
        }
        catch (ServiceFailure failure)
        {
            Console.WriteLine($"      the service: {failure.State}");
            That(failure.State != null && !failure.MayHaveSent, $"{failure.Message}");
            That(isInstalled || failure.State == ServiceState.NotInstalled, "it is not installed, and the app says something else");
        }
    }

    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string? className, string? name);
    [DllImport("user32")] private static extern nint SendMessageW(nint window, uint message, nint wide, nint @long);
}
