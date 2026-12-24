using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PassTunnel.App.Start;

// PassTunnel.Installer.Windows install INSTALLER FOLDER [OPTION TEXT]     with an option for the installer, whose first page then has to show the text
// PassTunnel.Installer.Windows retry INSTALLER FOLDER FILE     a program has files open: says no to another try, and in a second run writes FILE, which ends that
// program, and says yes
// PassTunnel.Installer.Windows uninstall UNINSTALLER FOLDER [--forget]
// Clicks what a person would click. Puts pictures of the windows into the folder. Fails if a page does not come, or a message appears, and then ends
// whatever it has started: an installer that is left waits for ever, and keeps the output of this program open for whoever reads it.
// PassTunnel.Installer.Windows shell FILE
// Is the desktop's process until the file is there, as Explorer is for the person who has signed in.
if (args is ["shell", var end]) return Shell.Run(end);
if (args is not ([("install" or "uninstall"), _, _] or ["install", _, _, _, _] or ["retry", _, _, _] or ["uninstall", _, _, "--forget"]))
{
    Console.Error.WriteLine("Which installer or uninstaller, and which folder do the pictures go to?");
    return 2;
}
var (program, folder) = (Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
Directory.CreateDirectory(folder);
// Whatever the installer starts is in it too, also when the first one has ended, as with the uninstaller.
var started = new Started();
using var process = Process.Start(new ProcessStartInfo(program) { UseShellExecute = false, Arguments = args is ["install", _, _, var option, _] ? option : "" })!;
var last = new Page(0, []);
try
{
    if (args[0] == "retry")
    {
        Press(WaitFor("Install PassTunnel", 60));
        var message = WaitForMessage(Page.Cancel);
        Save(message, "6-in-use");
        message.Press(Page.Cancel);
        var over = WaitForEnd();
        Save(over, "7-not-installed");
        over.Press(Page.Cancel);
        if (!process.WaitForExit(30000)) throw new InvalidOperationException("the window does not close");
        using var second = Process.Start(new ProcessStartInfo(program) { UseShellExecute = false })!;
        Press(WaitFor("Install PassTunnel", 60));
        message = WaitForMessage(Page.Retry);
        File.WriteAllText(args[3], "");
        message.Press(Page.Retry);
        // Not the message that is just closing.
        for (var clock = Stopwatch.StartNew(); Page.Find() is { IsInstaller: false } && clock.Elapsed.TotalSeconds < 10; Thread.Sleep(100)) { }
        Press(WaitFor("Start PassTunnel", 100));
    }
    else if (args[0] == "install")
    {
        var page = WaitFor("Install PassTunnel", 60);
        if (args.Length == 5 && !page.Has(args[4])) throw new InvalidOperationException($"the first page does not show {args[4]}");
        Save(page, "1-welcome");
        Press(page);
        Thread.Sleep(1500);
        // Can be over already.
        if (Page.Find() is { } now && !now.Has("is installed")) Save(now, "2-installing");
        page = WaitFor("Start PassTunnel", 100);
        Save(page, "3-finished");
        // Whoever was added can connect at once.
        if (page.Has("sign out")) throw new InvalidOperationException("the last page asks for a sign-out");
        Press(page);
    }
    else
    {
        const string box = "Also delete my profiles and passwords";
        var page = WaitFor(box, 60);
        if (page.IsTicked(box)) throw new InvalidOperationException("the profiles would go without a tick by the person");
        Console.WriteLine($"\"{box}\" is off at first");
        Save(page, "4-remove");
        if (args.Length == 4)
        {
            page.Tick(box);
            if (!page.IsTicked(box)) throw new InvalidOperationException("the box does not take a tick");
            Save(page, "4-remove-with-profiles");
        }
        Press(page);
        page = WaitFor("PassTunnel is removed", 100);
        Save(page, "5-removed");
        Press(page);
    }
    for (var clock = Stopwatch.StartNew(); Page.Find() is { } left; Thread.Sleep(200))
    {
        last = left;
        if (!left.IsInstaller) throw new InvalidOperationException("a message appeared");
        if (clock.Elapsed.TotalSeconds > 60) throw new InvalidOperationException("the window does not close");
    }
    return 0;
}
catch (Exception e) when (e is InvalidOperationException or Win32Exception)
{
    Console.WriteLine($"FAILED: {e.Message}; the window says: {string.Join(" | ", last.Texts)}");
    if (last.Window != 0) Save(last, "failed");
    started.End();
    return 1;
}

void Save(Page page, string name) => Screen.Save(page.Window, Path.Combine(folder, $"{name}.png"));

// Once. Says what Windows had in front, and fails at once if the installer did not take it, instead of waiting for the next page.
void Press(Page page)
{
    var before = page.Input;
    page.Press(Page.Next);
    var clock = Stopwatch.StartNew();
    while (Page.Find() is { } now && now.Window == page.Window && now.CanPress(Page.Next) && now.Texts.SequenceEqual(page.Texts))
    {
        last = now;
        // The last page starts the app before it goes.
        if (clock.Elapsed.TotalSeconds > 30) throw new InvalidOperationException($"the page did not take the press; before: {before}; now: {now.Input}");
        Thread.Sleep(50);
    }
    Console.WriteLine($"pressed, and taken after {clock.ElapsedMilliseconds} ms; before: {before}");
}

// A page that has this text and can be left.
Page WaitFor(string text, int seconds)
{
    for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < seconds; Thread.Sleep(200))
    {
        if (Page.Find() is not { } page) continue;
        last = page;
        if (!page.IsInstaller) throw new InvalidOperationException("a message appeared");
        if (page.Has(text) && page.CanPress(Page.Next)) return page;
    }
    throw new InvalidOperationException($"no page with \"{text}\"");
}

// The one that names a program, with this button.
Page WaitForMessage(int button)
{
    for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 100; Thread.Sleep(200))
    {
        if (Page.Find() is not { } page) continue;
        last = page;
        if (page.IsInstaller) continue;
        if (page.Has("(process ") && page.CanPress(button)) return page;
        throw new InvalidOperationException("it is another message");
    }
    throw new InvalidOperationException("no message");
}

// The window after a refusal, which can only be closed.
Page WaitForEnd()
{
    for (var clock = Stopwatch.StartNew(); clock.Elapsed.TotalSeconds < 30; Thread.Sleep(200))
    {
        if (Page.Find() is not { IsInstaller: true } page) continue;
        last = page;
        if (page.Has("was not installed") && page.TextOfButton(Page.Cancel) == "Close" && page.CanPress(Page.Cancel)) return page;
    }
    throw new InvalidOperationException("the window does not say that it is over");
}

/// What a window of NSIS shows at a moment.
internal sealed partial class Page(nint window, IReadOnlyList<string> texts)
{
    /// The numbers of NSIS for its buttons and the line at the bottom.
    public const int Next = 1, Cancel = 2;
    /// The one of a message.
    public const int Retry = 4;
    private const int Branding = 1028;
    private const uint AbortIfHung = 2;
    private const uint GetText = 0xD, GetCheck = 0xF0, SetCheck = 0xF1, Command = 0x111;

    public nint Window => window;
    public IReadOnlyList<string> Texts => texts;

    /// Not a message box, which is a dialog of Windows too.
    public bool IsInstaller => GetDlgItem(window, Branding) != 0;
    public bool Has(string text) => texts.Any(shown => shown.Contains(text, StringComparison.OrdinalIgnoreCase));
    public string TextOfButton(int button) => TextOf(GetDlgItem(window, button));
    public bool CanPress(int button) => GetDlgItem(window, button) is var found and not 0 && IsWindowVisible(found) && IsWindowEnabled(found);

    /// Tells the window what its button tells it after a click. Not BM_CLICK, with which the button plays the mouse: Windows documents that this can
    /// fail while another window is the active one, and the button then has the focus but was not pressed. Does not wait for what follows.
    public void Press(int button)
    {
        if (!PostMessageW(window, Command, button, GetDlgItem(window, button))) throw new Win32Exception();
    }

    /// As a click on a box does it, for the same reason.
    public void Tick(string text)
    {
        var box = Find(text);
        if (SendMessageTimeoutW(box, SetCheck, 1, null, AbortIfHung, 2000, out _) == 0) throw new InvalidOperationException($"\"{text}\" does not answer");
        if (!PostMessageW(GetParent(box), Command, GetDlgCtrlID(box), box)) throw new Win32Exception();
        Thread.Sleep(500);
    }

    /// Which window has the keyboard of the desktop, and which one it would be in the installer.
    public string Input
    {
        get
        {
            var front = GetForegroundWindow();
            _ = GetWindowThreadProcessId(front, out var owner);
            var state = new ThreadState { Size = Marshal.SizeOf<ThreadState>() };
            var isKnown = GetGUIThreadInfo(GetWindowThreadProcessId(window, out _), ref state);
            return $"in front {(front == window ? "the installer" : front == 0 ? "nothing" : $"{NameOf(owner)} ({ClassOf(front)})")}, " +
                (isKnown ? $"active in the installer {(state.Active == window ? "this window" : state.Active == 0 ? "nothing" : ClassOf(state.Active))}, " +
                    $"focus {(state.Focus == 0 ? "nothing" : $"\"{TextOf(state.Focus)}\"")}, mouse held by {(state.Capture == 0 ? "nothing" : $"\"{TextOf(state.Capture)}\"")}" : "the installer's state is unknown");
        }
    }

    private static string NameOf(uint id)
    {
        try
        {
            using var process = Process.GetProcessById((int)id);
            return $"{process.ProcessName} {id}";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return $"process {id}"; }
    }

    public bool IsTicked(string text)
    {
        if (SendMessageTimeoutW(Find(text), GetCheck, 0, null, AbortIfHung, 2000, out var state) == 0) throw new InvalidOperationException($"\"{text}\" does not answer");
        return state != 0;
    }

    private nint Find(string text)
    {
        var found = Children(window).FirstOrDefault(child => TextOf(child) == text);
        return found != 0 ? found : throw new InvalidOperationException($"no \"{text}\"");
    }

    /// The window in front, or null. The uninstaller is another process than the one that was started.
    public static Page? Find()
    {
        nint found = 0;
        // From the front to the back.
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || ClassOf(window) != "#32770" || !TextOf(window).StartsWith("PassTunnel")) return true;
            found = window;
            return false;
        }, 0);
        return found == 0 ? null : new Page(found, [.. Children(found).Where(IsWindowVisible).Select(TextOf).Where(text => text != "")]);
    }

    private static List<nint> Children(nint window)
    {
        var children = new List<nint>();
        EnumChildWindows(window, (child, _) =>
        {
            children.Add(child);
            return true;
        }, 0);
        return children;
    }

    private static string ClassOf(nint window)
    {
        var name = new char[64];
        return new string(name, 0, GetClassNameW(window, name, name.Length));
    }

    /// Without the marks for the keyboard. Asks the control itself, because Windows does not tell the texts in another program.
    private static string TextOf(nint window)
    {
        var text = new char[4096];
        return SendMessageTimeoutW(window, GetText, text.Length, text, AbortIfHung, 2000, out var length) == 0 ? "" : new string(text, 0, (int)length).Replace("&", "");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadState { public int Size; public uint Flags; public nint Active, Focus, Capture, Menu, Moved, Caret; public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint thread, ref ThreadState state);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint window);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(nint window);

    private delegate bool Each(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(Each each, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint window, Each each, nint parameter);

    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int item);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint window, [Out] char[] name, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nint size, [Out] char[]? text, uint flags, uint milliseconds, out nint result);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint first, nint second);
}

/// This program and all that come from it: Windows puts what a process in a job starts into the same job.
internal sealed class Started
{
    private const int ProcessIds = 3;
    private const int Most = 256;
    private readonly nint job = CreateJobObjectW(0, null);

    public Started()
    {
        if (job == 0 || !AssignProcessToJobObject(job, GetCurrentProcess())) throw new Win32Exception();
    }

    /// Ends all but this program.
    public void End()
    {
        for (var clock = Stopwatch.StartNew(); Others() is { Count: > 0 } others && clock.Elapsed.TotalSeconds < 15; Thread.Sleep(200))
        {
            foreach (var id in others)
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    var name = process.ProcessName;
                    process.Kill();
                    Console.WriteLine($"ended {name} {id}");
                }
                // It has ended by itself, or is about to.
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
            }
        }
        if (Others() is { Count: > 0 } left) Console.WriteLine($"still there: {string.Join(", ", left)}");
    }

    private List<int> Others()
    {
        // Two numbers of 32 bits, and then a list of the size of a pointer each.
        var list = new nint[1 + Most];
        if (!QueryInformationJobObject(job, ProcessIds, list, list.Length * nint.Size, 0)) throw new Win32Exception();
        var count = (int)(list[0] >> 32);
        return [.. list.Skip(1).Take(count).Select(id => (int)id).Where(id => id != Environment.ProcessId)];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(nint job, int what, [Out] nint[] list, int size, nint needed);
}

/// What Windows knows as the desktop, `GetShellWindow`, belongs to the process that has set it, whichever that is.
internal static partial class Shell
{
    public static int Run(string end)
    {
        var window = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, 0, 0, 0, 0);
        // Explorer may still be ending.
        for (var clock = Stopwatch.StartNew(); !SetShellWindow(window); Thread.Sleep(200))
        {
            if (clock.Elapsed.TotalSeconds < 20) continue;
            Console.WriteLine($"the desktop belongs to another process, error {Marshal.GetLastPInvokeError()}");
            return 1;
        }
        Console.WriteLine("the desktop is mine");
        while (!File.Exists(end))
        {
            while (PeekMessageW(out var message, 0, 0, 0, 1)) DispatchMessageW(in message);
            Thread.Sleep(100);
        }
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Number; public nint First, Second; public uint Time; public int X, Y; public uint Private; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extended, string kind, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetShellWindow(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out Message message, nint window, uint first, uint last, uint removes);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(in Message message);
}
