using System.Diagnostics;
using System.Runtime.InteropServices;
using PassTunnel.App.Start;

// PassTunnel.Installer.Windows install INSTALLER FOLDER [OPTION TEXT]     with an option for the installer, whose first page then has to show the text
// PassTunnel.Installer.Windows uninstall UNINSTALLER FOLDER [--forget]
// Clicks what a person would click. Puts pictures of the windows into the folder. Fails if a page does not come, or a message appears.
// PassTunnel.Installer.Windows shell FILE
// Is the desktop's process until the file is there, as Explorer is for the person who has signed in.
if (args is ["shell", var end]) return Shell.Run(end);
if (args is not ([("install" or "uninstall"), _, _] or ["install", _, _, _, _] or ["uninstall", _, _, "--forget"]))
{
    Console.Error.WriteLine("Which installer or uninstaller, and which folder do the pictures go to?");
    return 2;
}
var (program, folder) = (Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
Directory.CreateDirectory(folder);
using var process = Process.Start(new ProcessStartInfo(program) { UseShellExecute = false, Arguments = args is ["install", _, _, var option, _] ? option : "" })!;
var last = new Page(0, []);
try
{
    if (args[0] == "install")
    {
        var page = WaitFor("Install PassTunnel", 60);
        if (args.Length == 5 && !page.Has(args[4])) throw new InvalidOperationException($"the first page does not show {args[4]}");
        Save(page, "1-welcome");
        page.Press(Page.Next);
        Thread.Sleep(1500);
        // Can be over already.
        if (Page.Find() is { } now && !now.Has("is installed")) Save(now, "2-installing");
        page = WaitFor("Start PassTunnel", 240);
        Save(page, page.Has("sign out of Windows") ? "3-finished-sign-out" : "3-finished");
        page.Press(Page.Next);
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
            page.Press(box);
            if (!page.IsTicked(box)) throw new InvalidOperationException("the box does not take a tick");
            Save(page, "4-remove-with-profiles");
        }
        page.Press(Page.Next);
        page = WaitFor("PassTunnel is removed", 240);
        Save(page, "5-removed");
        page.Press(Page.Next);
    }
    for (var clock = Stopwatch.StartNew(); Page.Find() is { } left; Thread.Sleep(200))
    {
        last = left;
        if (!left.IsInstaller) throw new InvalidOperationException("a message appeared");
        if (clock.Elapsed.TotalSeconds > 60) throw new InvalidOperationException("the window does not close");
    }
    return 0;
}
catch (InvalidOperationException e)
{
    Console.WriteLine($"FAILED: {e.Message}; the window says: {string.Join(" | ", last.Texts)}");
    if (last.Window != 0) Save(last, "failed");
    return 1;
}

void Save(Page page, string name) => Screen.Save(page.Window, Path.Combine(folder, $"{name}.png"));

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

/// What a window of NSIS shows at a moment.
internal sealed partial class Page(nint window, IReadOnlyList<string> texts)
{
    /// The numbers of NSIS for its buttons and the line at the bottom.
    public const int Next = 1;
    private const int Branding = 1028;
    private const uint AbortIfHung = 2;
    private const uint GetText = 0xD, GetCheck = 0xF0, Click = 0xF5;

    public nint Window => window;
    public IReadOnlyList<string> Texts => texts;

    /// Not a message box, which is a dialog of Windows too.
    public bool IsInstaller => GetDlgItem(window, Branding) != 0;
    public bool Has(string text) => texts.Any(shown => shown.Contains(text, StringComparison.OrdinalIgnoreCase));
    public bool CanPress(int button) => GetDlgItem(window, button) is var found and not 0 && IsWindowVisible(found) && IsWindowEnabled(found);

    /// Does not wait until the program has done what follows.
    public void Press(int button) => PostMessageW(GetDlgItem(window, button), Click, 0, 0);

    public void Press(string text)
    {
        PostMessageW(Find(text), Click, 0, 0);
        Thread.Sleep(500);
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window, uint message, nint first, nint second);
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
