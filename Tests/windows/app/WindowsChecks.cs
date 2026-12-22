using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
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
        ("a clipboard that another program has open is cleared later", ClipboardInUse),
        ("whoever has the name of the pipe cannot act as the user", NoImpersonation),
        ("nothing is sent to a pipe of somebody else", OtherOwner),
        ("a service that is slow to answer is not waited for without end", SlowServer),
        ("a report of a crash leaves out the memory", NoHeap),
        ("the icon answers clicks and shows notifications", Tray),
        ("one app at a time, and the second shows the first", () => DiskChecks.All.Single(check => check.Item1.StartsWith("one app")).Item2()),
        ("a second start is never lost", () => DiskChecks.All.Single(check => check.Item1.StartsWith("a second start")).Item2()),
        ("the app starts when the name of its pipe is taken", () => DiskChecks.All.Single(check => check.Item1.Contains("the name of its pipe")).Item2()),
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

    private static void Marks()
    {
        var clipboard = new WindowsClipboard();
        That(clipboard.Put("482913", isSecret: true) != null, "it was not copied");
        Same("482913", clipboard.Text, "text");
        foreach (var mark in WindowsClipboard.SecretMarks) That(IsClipboardFormatAvailable(RegisterClipboardFormatW(mark)), $"no {mark}");
        That(clipboard.Put("Profile: Work", isSecret: false) != null, "it was not copied");
        foreach (var mark in WindowsClipboard.SecretMarks) That(!IsClipboardFormatAvailable(RegisterClipboardFormatW(mark)), $"{mark} for what is no secret");
    }

    /// For `Clears`: another program that copies something.
    public static int Copy(string text)
    {
        Console.WriteLine(new WindowsClipboard().Put(text, isSecret: false) != null ? "copied" : "not copied");
        return 0;
    }

    /// For `ClipboardInUse`: another program that has the clipboard open until it hears something.
    public static int Hold()
    {
        var isOpen = SpinWait.SpinUntil(() => OpenClipboard(0), 5000);
        Console.WriteLine(isOpen ? "open" : "not open");
        Console.ReadLine();
        if (isOpen) CloseClipboard();
        return 0;
    }

    /// Asked without opening the clipboard, so that one that cannot be opened is not taken for an empty one.
    private static bool HasText => IsClipboardFormatAvailable(13);

    private static object PutCode(WindowsClipboard clipboard) => clipboard.Put("482913", isSecret: true) ?? throw new CheckFailed("the code was not copied");

    private static void Clears()
    {
        var clipboard = new WindowsClipboard();
        // On a thread that is over when the clipboard is used again. First, because Windows asks the thread that owns the clipboard, and this one
        // does not answer while it waits.
        var put = Task.Factory.StartNew(() => PutCode(clipboard), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).GetAwaiter().GetResult();
        Same("482913", clipboard.Text, "text");
        using var other = DiskChecks.Again("copy", "a letter");
        Same("copied", other.StandardOutput.ReadLine(), "the other program");
        other.WaitForExit();
        That(clipboard.Clear(put), "it does not know that the code is gone");
        Same("a letter", clipboard.Text, "what somebody else copied");

        put = PutCode(clipboard);
        That(clipboard.Clear(put) && !HasText, "the code is still there");
    }

    private static void ClipboardInUse()
    {
        var clipboard = new WindowsClipboard();
        var put = PutCode(clipboard);
        using var other = DiskChecks.Again("hold");
        Same("open", other.StandardOutput.ReadLine(), "the other program");
        var (cleared, copied) = (clipboard.Clear(put), clipboard.Put("739204", isSecret: true));
        other.StandardInput.WriteLine();
        other.WaitForExit();
        That(!cleared && copied == null, "it is said to have worked");
        Same("482913", clipboard.Text, "text");
        That(clipboard.Clear(put) && !HasText, "it is not cleared afterwards");
    }

    private static void NoImpersonation()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-checks-").FullName;
        try
        {
            // The first app of this user, but with a pipe that looks at who comes.
            using var file = new FileStream(Path.Combine(folder, "running"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            using var pipe = new NamedPipeServerStream(SingleInstance.PipeOf(folder), PipeDirection.In);
            var second = Task.Run(() => SingleInstance.Start(folder, () => { }));
            pipe.WaitForConnection();
            Same(1, pipe.ReadByte(), "what it says");
            var level = TokenImpersonationLevel.None;
            pipe.RunAsClient(() => level = WindowsIdentity.GetCurrent(TokenAccessLevels.Query).ImpersonationLevel);
            Same(TokenImpersonationLevel.Identification, level, "level");
            That(second.Result == null, "two at a time");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// A pipe that this user, and not Windows, has made. What comes in is counted.
    private static (Exception? Error, int Received) Ask(SecurityIdentifier trusted)
    {
        var name = "PassTunnel.Checks." + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var received = 0;
        var reading = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync();
            var buffer = new byte[4096];
            try { while (await pipe.ReadAsync(buffer) is > 0 and var count) received += count; }
            catch (IOException) { /* It has left. */ }
        });
        Exception? error = null;
        try
        {
            PipeClient.Send(new Request("connect", new byte[1000]), TokenImpersonationLevel.Identification, name, trusted, TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
        }
        catch (Exception e) { error = e; }
        That(reading.Wait(5000), "the connection stays open");
        return (error, received);
    }

    private static void OtherOwner()
    {
        var (error, received) = Ask(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        That(error is RefusedException { Reply.Code: "server_not_trusted" }, $"{error}");
        Same(0, received, "bytes it got");
        That(!PipeService.Explain(error!, () => true, () => false).MayHaveSent, "the code counts as sent");
    }

    private static void SlowServer()
    {
        var clock = Stopwatch.StartNew();
        // Whoever owns what this process makes: the user, or the administrators as a group.
        var (error, received) = Ask(WindowsIdentity.GetCurrent().Owner!);
        That(error is OperationCanceledException && received > 1000, $"{received} bytes, {error}");
        That(clock.Elapsed.TotalSeconds < 5, "it waits longer than it should");
        That(PipeService.Explain(error!, () => true, () => false).MayHaveSent, "the code counts as not sent");
    }

    private static void NoHeap()
    {
        const uint noHeap = 1;
        Program.KeepMemoryOutOfReports();
        Same(0, WerGetFlags(Process.GetCurrentProcess().Handle, out var flags), "result");
        That((flags & noHeap) != 0, "it is in there");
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
            var reply = new PipeService(ServiceManager.IsInstalled, ServiceGroup.HasUser).Send(new Request("status")).GetAwaiter().GetResult();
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

    [DllImport("kernel32")] private static extern int WerGetFlags(nint process, out uint flags);
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string? className, string? name);
    [DllImport("user32")] private static extern nint SendMessageW(nint window, uint message, nint wide, nint @long);
}
