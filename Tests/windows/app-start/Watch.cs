using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace PassTunnel.App.Start;

/// What a user gets to see: every window that becomes visible on this desktop while it runs, and every question of Windows for an administrator.
/// Windows tells it of each window that is shown, and it looks by itself about 60 times a second.
/// What is there at the start does not count, until it is hidden and shown again.
internal sealed class Watch
{
    /// <param name="IsWindows">The taskbar, the start menu and the like, which come and go by themselves.</param>
    /// <param name="Text">Only of a notification, which belongs to Windows whoever has sent it.</param>
    internal sealed record Seen(string At, string Program, string Title, string Class, string Size, bool IsWindows, string? Text = null);

    private static readonly string[] OfWindows =
    [
        "explorer", "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "ShellExperienceHost", "ShellHost", "TextInputHost", "sihost", "ctfmon", "dwm", "LogonUI", "LockApp",
        "rdpclip", "ApplicationFrameHost", "SystemSettings", "WindowsInternal.ComposableShell.Experiences.TextInput.InputApp"
    ];

    private readonly Lock gate = new();
    private readonly List<Seen> seen = [];
    private HashSet<nint> visible = [];
    private volatile bool isOver;
    private readonly Thread looks, listens;
    private uint listener;

    public Watch()
    {
        visible = [.. Visible()];
        looks = new(Look) { IsBackground = true };
        listens = new(Listen) { IsBackground = true };
        listens.Start();
        looks.Start();
    }

    public List<Seen> Stop()
    {
        isOver = true;
        PostThreadMessageW(listener, 0x12 /* WM_QUIT */, 0, 0);
        if (!looks.Join(10_000) || !listens.Join(10_000)) throw new InvalidOperationException("the watch does not end");
        return seen;
    }

    /// The visible windows of a program now.
    public static List<string> Of(string program) => [.. Visible().Where(window => ProgramOf(window) == program).Select(TitleOf)];

    private void Look()
    {
        var questions = new HashSet<int>();
        for (var i = 0; !isOver; i++, Thread.Sleep(15))
        {
            lock (gate)
            {
                // Inside: otherwise `Listen` can note a window in between that is not among these, and the next look would note it again.
                var now = Visible().ToHashSet();
                foreach (var window in now.Except(visible)) Note(window);
                visible = now;
            }
            if (i % 8 != 0) continue;
            // It has a desktop of its own, where no program sees its window.
            foreach (var question in Process.GetProcessesByName("consent"))
                using (question)
                    if (questions.Add(question.Id)) lock (gate) seen.Add(new(Now, "consent", "the question for an administrator", "", "", false));
        }
    }

    private void Listen()
    {
        const uint shown = 0x8002, outOfContext = 0;
        listener = GetCurrentThreadId();
        Told told = (_, _, window, what, child, _, _) =>
        {
            if (what != 0 || child != 0 || window == 0 || !IsSeen(window) || GetAncestor(window, 2) != window) return;
            lock (gate) if (visible.Add(window)) Note(window);
        };
        var hook = SetWinEventHook(shown, shown, 0, told, 0, 0, outOfContext);
        while (GetMessageW(out _, 0, 0, 0) > 0) { }
        UnhookWinEvent(hook);
        GC.KeepAlive(told);
    }

    private void Note(nint window)
    {
        var program = ProgramOf(window);
        var isWindows = OfWindows.Contains(program, StringComparer.OrdinalIgnoreCase);
        var name = new StringBuilder(256);
        _ = GetClassNameW(window, name, name.Capacity);
        GetWindowRect(window, out var area);
        seen.Add(new(Now, program, TitleOf(window), name.ToString(), $"{area.Right - area.Left}x{area.Bottom - area.Top}", isWindows, program == "ShellExperienceHost" ? TextOf(window) : null));
    }

    private static string? TextOf(nint window)
    {
        try
        {
            return string.Join(" | ", AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                .Cast<AutomationElement>().Select(text => text.Current.Name));
        }
        catch (Exception e) when (e is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static string Now => DateTime.UtcNow.ToString("HH:mm:ss.fff");

    private static IEnumerable<nint> Visible()
    {
        var found = new List<nint>();
        EnumWindows((window, _) =>
        {
            if (IsSeen(window)) found.Add(window);
            return true;
        }, 0);
        return found;
    }

    /// A window can be "visible" and yet have no size, or be held back by Windows, as those of apps that sleep.
    private static bool IsSeen(nint window) => IsWindowVisible(window) && GetWindowRect(window, out var area) && area.Right > area.Left && area.Bottom > area.Top
        && (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out var cloaked, sizeof(int)) != 0 || cloaked == 0);

    private static string ProgramOf(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return $"process {id}, which has ended"; }
    }

    private static string TitleOf(nint window)
    {
        var title = new StringBuilder(256);
        // Not GetWindowText of a control, so a program that hangs does not hold this up.
        _ = GetWindowTextW(window, title, title.Capacity);
        return title.ToString();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Area { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Number;
        public nint Wide, Long;
        public uint Time;
        public int X, Y;
    }

    private delegate bool Each(nint window, nint data);
    private delegate void Told(nint hook, uint what, nint window, int item, int child, uint thread, uint time);

    [DllImport("user32")] private static extern bool EnumWindows(Each each, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, uint which);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, StringBuilder text, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder text, int length);
    [DllImport("user32")] private static extern nint SetWinEventHook(uint from, uint to, nint module, Told told, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] private static extern int GetMessageW(out Message message, nint window, uint from, uint to);
    [DllImport("user32")] private static extern bool PostThreadMessageW(uint thread, uint message, nint wide, nint @long);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint window, int what, out int value, int size);
}
