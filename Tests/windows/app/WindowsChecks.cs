using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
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
        ("a picture and a file are taken from the clipboard", CopiedPictures),
        ("the screen is read without the app's own window", Screens),
        ("whoever has the name of the pipe cannot act as the user", NoImpersonation),
        ("nothing is sent to a pipe of somebody else", OtherOwner),
        ("nothing is sent that nobody wants any more when the pipe is open", Unwanted),
        ("a service that is slow to answer is not waited for without end", SlowServer),
        ("a report of a crash leaves out the memory", NoHeap),
        ("the icon answers clicks and shows notifications", Tray),
        ("one app at a time, and the second shows the first", () => DiskChecks.All.Single(check => check.Item1.StartsWith("one app")).Item2()),
        ("a second start is never lost", () => DiskChecks.All.Single(check => check.Item1.StartsWith("a second start")).Item2()),
        ("the app starts when the name of its pipe is taken", () => DiskChecks.All.Single(check => check.Item1.Contains("the name of its pipe")).Item2()),
        ("a write that is cut off leaves a whole file", () => DiskChecks.All.Single(check => check.Item1.Contains("cut off")).Item2()),
        ("the entry to start with Windows is made and removed", Startup),
        ("the service is asked through its real pipe", Pipe),
        ("Windows says which way it takes to an address", Routes),
        ("the completion works in both PowerShells", Completes),
        ("an exported file is for this user alone, also in a folder of everybody", OnlyForThisUser)
    ];

    private static void Routes()
    {
        var computer = new Computer();
        var own = computer.RouteTo(IPAddress.Loopback) ?? throw new CheckFailed("no way to this PC");
        That(own.Addresses.Contains(IPAddress.Loopback) && own is { Gateway: null, IsTunnel: false }, $"to this PC: {own}");
        That(computer.RouteTo(IPAddress.IPv6Loopback)?.Addresses.Contains(IPAddress.IPv6Loopback) == true, "to this PC with IPv6");
        // As .NET has it, which asks Windows in another way.
        var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up).ToList();
        var outside = computer.RouteTo(IPAddress.Parse("192.0.2.1")) ?? throw new CheckFailed("no way out");
        var adapter = adapters.Single(adapter => adapter.Name == outside.Adapter);
        That(outside.PrefixLength == 0 && outside.Destination.Equals(IPAddress.Any) && adapter.GetIPProperties().GatewayAddresses.Any(gateway => gateway.Address.Equals(outside.Gateway)), $"out of this PC: {outside}");
        var address = adapter.GetIPProperties().UnicastAddresses.First(address => address.Address.AddressFamily == AddressFamily.InterNetwork).Address;
        That(outside.Addresses.Contains(address), "the addresses of the adapter");
        // There may be a way or none, and either is an answer.
        _ = computer.RouteTo(IPAddress.Parse("2001:db8::1"));
        That(computer.Resolve("localhost", default).GetAwaiter().GetResult().Any(IPAddress.IsLoopback), "its own name");
        That(computer.IsOnline == true, "it is not online");
    }

    private static void OnlyForThisUser()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-checks-");
        var path = Path.Combine(folder.FullName, "work.passtunnel");
        using var user = WindowsIdentity.GetCurrent();
        var (everyone, system) = (new SecurityIdentifier(WellKnownSidType.WorldSid, null), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        var shared = folder.GetAccessControl();
        shared.AddAccessRule(new(everyone, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(shared);
        IReadOnlyList<string> Who() => [.. new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => $"{rule.AccessControlType} {rule.IdentityReference}").Order(StringComparer.Ordinal)];
        File.WriteAllText(path, "before");
        That(Who().Contains($"Allow {everyone}"), "this check shows nothing: the folder gives its files no rights");
        foreach (var isNew in new[] { false, true })
        {
            if (isNew) File.Delete(path);
            PrivateFile.Write(path, "after"u8);
            Same("after", File.ReadAllText(path), $"new: {isNew}, content");
            Same(string.Join(", ", new[] { $"Allow {user.User}", $"Allow {system}" }.Order(StringComparer.Ordinal)), string.Join(", ", Who()), $"new: {isNew}, who has rights");
            var rights = new FileInfo(path).GetAccessControl();
            That(rights.AreAccessRulesProtected && user.User!.Equals(rights.GetOwner(typeof(SecurityIdentifier))), $"new: {isNew}, the folder can give it others, or it is of somebody else");
        }
        // Somebody has it open and does not share it. Then it stays as it is, and nothing is left beside it.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var isWritten = true;
            try { PrivateFile.Write(path, "never"u8); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { isWritten = false; }
            That(!isWritten, "it says nothing");
        }
        Same("after", File.ReadAllText(path), "content that could not be replaced");
        Same("work.passtunnel", string.Join(' ', folder.GetFiles().Select(file => file.Name)), "files");
        folder.Delete(recursive: true);
    }

    private static void Completes()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-checks-").FullName;
        That(Commands.Completion.PowerShell.All(char.IsAscii), "a letter that another code page would change");
        File.WriteAllText(Path.Combine(folder, "completion.ps1"), Commands.Completion.PowerShell);
        // Asked for the ids.
        File.WriteAllText(Path.Combine(folder, "passtunnel.cmd"), "@echo work\r\n@echo acme-office\r\n");
        File.WriteAllText(Path.Combine(folder, "ask.ps1"), """
            $env:PATH = "$PSScriptRoot;$env:PATH"
            Get-Content -Raw "$PSScriptRoot\completion.ps1" | Out-String | Invoke-Expression
            foreach ($line in 'passtunnel conn', 'passtunnel connect ', 'passtunnel up w', 'passtunnel connect work --ti', 'passtunnel rm work --y', 'passtunnel copy work ', 'passtunnel set work auto',
                'passtunnel completion ', 'passtunnel connect --timeout 5 a', 'passtunnel nonsense x') {
                "$line|" + (@([Management.Automation.CommandCompletion]::CompleteInput($line, $line.Length, $null).CompletionMatches | ForEach-Object CompletionText) -join ' ')
            }
            """);
        foreach (var shell in new[] { Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "pwsh.exe" })
        {
            using var asking = Process.Start(new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(folder, "ask.ps1")])
                { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder })!;
            var errors = asking.StandardError.ReadToEndAsync();
            var said = asking.StandardOutput.ReadToEnd().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Where(line => !line.StartsWith("passtunnel nonsense"));
            Same("""
                passtunnel conn|connect
                passtunnel connect |acme-office work
                passtunnel up w|work
                passtunnel connect work --ti|--timeout
                passtunnel rm work --y|--yes
                passtunnel copy work |code password username
                passtunnel set work auto|auto_reconnect=
                passtunnel completion |powershell
                passtunnel connect --timeout 5 a|acme-office
                """.ReplaceLineEndings("\n"), string.Join('\n', said), $"{Path.GetFileName(shell)} {errors.Result}");
        }
        Directory.Delete(folder, recursive: true);
    }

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
        foreach (var mark in WindowsClipboard.SecretMarks) That(IsMarked(mark), $"no {mark}");
        That(clipboard.Put("Profile: Work", isSecret: false) != null, "it was not copied");
        foreach (var mark in WindowsClipboard.SecretMarks) That(!IsMarked(mark), $"{mark} for what is no secret");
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
    internal static bool HasText => IsClipboardFormatAvailable(13);
    internal static bool IsMarked(string mark) => IsClipboardFormatAvailable(RegisterClipboardFormatW(mark));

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

    /// As other programs copy: several forms of one thing.
    private static void PutRaw(params (uint Format, byte[] Content)[] forms)
    {
        That(SpinWait.SpinUntil(() => OpenClipboard(0), 5000), "the clipboard is in use");
        try
        {
            EmptyClipboard();
            foreach (var (format, content) in forms)
            {
                var memory = GlobalAlloc(0x2, (nuint)content.Length);
                Marshal.Copy(content, 0, GlobalLock(memory), content.Length);
                GlobalUnlock(memory);
                That(SetClipboardData(format, memory) != 0, $"format {format} was not copied");
            }
        }
        finally { CloseClipboard(); }
    }

    private static void CopiedPictures()
    {
        const uint bitmap = 8, files = 15;
        var clipboard = new WindowsClipboard();
        var code = QrChecks.Draw(QrChecks.Link, 3);
        string? Read() => Task.Run(() => clipboard.Picture).Result is { Content: { } content } ? QrCode.Read(content) : null;

        PutRaw((RegisterClipboardFormatW("PNG"), QrChecks.Encode(code)));
        That(clipboard.HasPicture, "it does not see a PNG");
        Same(QrChecks.Link, Read(), "a PNG");
        PutRaw((bitmap, QrChecks.Bitmap(code, 40, 24)));
        Same(QrChecks.Link, Read(), "a bitmap");
        // As browsers copy. Windows makes the older form of it.
        var later = QrChecks.Bitmap(code, 124, 32, 3);
        "BGRs"u8.CopyTo(later.AsSpan(56));
        PutRaw((17, later));
        Same(QrChecks.Link, Read(), "a bitmap with a long header");
        // Without its color space, Windows does not make it.
        PutRaw((17, QrChecks.Bitmap(code, 124, 32, 3)));
        Same(QrChecks.Link, Read(), "a bitmap with a long header and no color space");
        PutRaw((bitmap, new byte[10]));
        Same(null, Read(), "what is no bitmap");

        var path = @"C:\Users\alice\Pictures\Şifre.png";
        var list = new byte[20];
        (list[0], list[16]) = (20, 1);
        PutRaw((files, [.. list, .. Encoding.Unicode.GetBytes(path + "\0" + @"C:\another.png" + "\0\0")]));
        Same(new CopiedPicture(path, null), clipboard.Picture, "files");
        That(clipboard.Put("482913", isSecret: true) is { } put && clipboard is { HasPicture: false, Picture: null } && clipboard.Clear(put), "a picture where there is only text");
    }

    private static void Screens()
    {
        const uint popup = 0x80000000, visible = 0x10000000, topmost = 0x8, toolWindow = 0x80;
        const int cloaked = 14, gdiObjects = 0;
        nint Window(int size) => CreateWindowExW(topmost | toolWindow, "STATIC", null, popup | visible, 40, 40, size, size, 0, 0, 0, 0);
        void Pump()
        {
            while (PeekMessageW(out var message, 0, 0, 0, 1)) DispatchMessageW(message);
        }
        IReadOnlyList<GrayPicture> Take(params nint[] own)
        {
            var pictures = ScreenPictures.Take(own, CancellationToken.None);
            while (!pictures.Wait(10)) Pump();
            return pictures.Result;
        }
        bool Finds(params nint[] own)
        {
            try { return QrCode.Read(Take(own)) == QrChecks.Link; }
            catch (PictureRefused) { return false; }
        }

        var code = QrChecks.Draw(QrChecks.Link, 4);
        var (behind, inFront) = (Window(code.Width), (nint)0);
        try
        {
            Pump();
            var bitmap = QrChecks.Bitmap(code, 40, 32);
            var context = GetDC(behind);
            SetDIBitsToDevice(context, 0, 0, (uint)code.Width, (uint)code.Height, 0, 0, 0, (uint)code.Height, bitmap[40..], bitmap[..40], 0);
            ReleaseDC(behind, context);
            foreach (var picture in Take()) Console.WriteLine($"      a screen of {picture.Width} x {picture.Height}");
            That(Finds(), "a code on the screen is not found");
            inFront = Window(code.Width);
            That(!Finds(), "it is found although a window covers it");
            That(Finds(inFront), "it is not found behind the app's own window");
            Same(0, DwmGetWindowAttribute(inFront, cloaked, out var isCloaked, sizeof(int)), "result");
            Same(0, isCloaked, "the own window afterwards");

            // Windows does not answer.
            using var answer = new ManualResetEventSlim();
            var late = new GrayPicture(1, 1);
            var hanging = ScreenPictures.Take([inFront], ScreenPictures.Cloak, _ => { answer.Wait(); return [late]; }, TimeProvider.System, CancellationToken.None);
            DwmGetWindowAttribute(inFront, cloaked, out isCloaked, sizeof(int));
            That(isCloaked != 0, "the own window is not cloaked");
            while (!hanging.IsCompleted) { Pump(); Thread.Sleep(10); }
            That(hanging.Exception?.InnerException is PictureRefused, "it has a picture");
            DwmGetWindowAttribute(inFront, cloaked, out isCloaked, sizeof(int));
            Same(0, isCloaked, "the own window while Windows does not answer");
            answer.Set();
            That(SpinWait.SpinUntil(() => { try { Take(); return true; } catch (AggregateException) { return false; } }, 5000), "no more pictures afterwards");

            var before = GetGuiResources(Process.GetCurrentProcess().Handle, gdiObjects);
            for (var i = 0; i < 3; i++) Take();
            Same(before, GetGuiResources(Process.GetCurrentProcess().Handle, gdiObjects), "objects of Windows in use");
        }
        finally
        {
            DestroyWindow(behind);
            if (inFront != 0) DestroyWindow(inFront);
        }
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
    private static (Exception? Error, int Received) Ask(SecurityIdentifier trusted, Func<bool>? isUnwanted = null)
    {
        var name = "PassTunnel.Checks." + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var received = 0;
        var reading = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            try
            {
                // Fails too if it has come and left before this line.
                await pipe.WaitForConnectionAsync();
                while (await pipe.ReadAsync(buffer) is > 0 and var count) received += count;
            }
            catch (IOException) { /* It has left. */ }
        });
        Exception? error = null;
        try
        {
            PipeClient.Send(new Request("connect", new byte[1000]), TokenImpersonationLevel.Identification, name, trusted, TimeSpan.FromSeconds(1), isUnwanted).GetAwaiter().GetResult();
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
        That(!PipeService.Explain(error!, () => true).MayHaveSent, "the code counts as sent");
    }

    private static void Unwanted()
    {
        var (error, received) = Ask(WindowsIdentity.GetCurrent().Owner!, () => true);
        That(error is RefusedException { Reply.Code: PipeClient.Unwanted }, $"{error}");
        Same(0, received, "bytes it got");
        That(!PipeService.Explain(error!, () => true).MayHaveSent, "the code counts as sent");
    }

    private static void SlowServer()
    {
        var clock = Stopwatch.StartNew();
        // Whoever owns what this process makes: the user, or the administrators as a group.
        var (error, received) = Ask(WindowsIdentity.GetCurrent().Owner!);
        That(error is OperationCanceledException && received > 1000, $"{received} bytes, {error}");
        That(clock.Elapsed.TotalSeconds < 5, "it waits longer than it should");
        That(PipeService.Explain(error!, () => true).MayHaveSent, "the code counts as not sent");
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

    [DllImport("kernel32")] private static extern int WerGetFlags(nint process, out uint flags);
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint length);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint exStyle, string className, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [DllImport("user32")] private static extern nint DispatchMessageW(in Message message);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("user32")] private static extern uint GetGuiResources(nint process, uint which);
    [DllImport("gdi32")]
    private static extern int SetDIBitsToDevice(
        nint context, int x, int y, uint width, uint height, int fromX, int fromY, uint firstRow, uint rows, byte[] pixels, byte[] header, uint usage);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Number;
        public nint Wide, Long;
        public uint Time;
        public int X, Y;
    }

    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string? className, string? name);
    [DllImport("user32")] private static extern nint SendMessageW(nint window, uint message, nint wide, nint @long);
}
