using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PassTunnel.Shared;
using static PassTunnel.UpdateWindow.Native;

namespace PassTunnel.UpdateWindow;

/// `PassTunnel.Update.exe WINDOW light|dark`, started by the app (`Windows/UpdateWindow.cs` there) when the setup of an update waits for it to end. Opens a
/// window right behind that one, in the same place and size, and says on its output when it is drawn. Then the app ends, and this is what is left.
/// The new app takes the place over and closes this one. `WINDOW` is a number. It is 0 when the user has opened the app during an update: then this is in the
/// middle of the screen, as the app would be, and opens it at the end if nobody else does.
internal static unsafe class Program
{
    /// How the app finds it.
    private const string Class = "PassTunnel.UpdateWindow", AppClass = "PassTunnel.Tray", Name = "PassTunnel";
    private const string Drawn = "drawn";
    private const nint Animation = 1, Look = 2;
    private const int OpenButton = 100;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static Watch watch = new(opensApp: false);
    private static nint window, app, title, text, button, titleFont, textFont, background, icon;
    private static bool isDark, isHighContrast, moves, appWasInFront, isDrawn;
    private static int dpi = 96, iconSize;
    private static Stage stage;
    private static uint ink, ink2, paper, track;

    private static int Main(string[] args)
    {
        if (args is not [var number, "light" or "dark"] || !long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var handle)) return 2;
        // Two can be started at the same moment, before either has a window.
        using var only = new Mutex(false, @"Local\PassTunnel.UpdateWindow", out var isFirst);
        if (!isFirst || FindWindowW(Class, null) != 0)
        {
            Console.WriteLine(Drawn);
            return 0;
        }
        (app, isDark) = ((nint)handle, args[1] == "dark");
        watch = new(opensApp: app == 0);
        ChooseColors();
        int animates;
        moves = !SystemParametersInfoW(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, &animates, 0) || animates != 0;

        var module = GetModuleHandleW(null);
        // The number that the compiler gives the icon of a program.
        const int programIcon = 32512;
        fixed (char* name = Class)
        {
            var kind = new WindowClass
            {
                Size = (uint)sizeof(WindowClass), Style = 3 /* redraws when the size changes */, Procedure = &Receive, Module = module, Name = name,
                Icon = LoadIconW(module, programIcon), Cursor = LoadCursorW(0, 32512 /* the arrow */)
            };
            if (RegisterClassExW(ref kind) == 0) return 1;
        }
        var (area, isMaximized) = Place();
        const uint overlapped = 0x00CF0000, clipsChildren = 0x02000000, maximized = 0x01000000;
        window = CreateWindowExW(0, Class, Name, overlapped | clipsChildren | (isMaximized ? maximized : 0), area.Left, area.Top, area.Width, area.Height, 0, 0, module, 0);
        if (window == 0) return 1;
        var dark = isDark ? 1 : 0;
        // Windows 10 before 2004 does not know it, and keeps a light title bar.
        _ = DwmSetWindowAttribute(window, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));

        const uint child = 0x50000000, centered = 0x1, tabStop = 0x00010000, hidden = 0x40000000 | tabStop;
        title = CreateWindowExW(0, "STATIC", "", child | centered, 0, 0, 0, 0, window, 0, module, 0);
        text = CreateWindowExW(0, "STATIC", "", child | centered, 0, 0, 0, 0, window, 0, module, 0);
        button = CreateWindowExW(0, "BUTTON", "&Open PassTunnel", hidden, 0, 0, 0, 0, window, OpenButton, module, 0);
        if (isDark && !isHighContrast) _ = SetWindowTheme(button, "DarkMode_Explorer", null);
        Show(Stage.Installing);
        Scale();

        // Behind the app, so that nothing changes until that one has ended, and nobody loses the keyboard who works in another program.
        const uint noSize = 0x1, noMove = 0x2, noActivate = 0x10, shows = 0x40;
        SetWindowPos(window, IsWindow(app) ? app : 0, 0, 0, 0, 0, noSize | noMove | shows | (IsWindow(app) ? noActivate : 0));
        Native.UpdateWindow(window);
        SetTimer(window, Animation, 30, 0);
        SetTimer(window, Look, 500, 0);

        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            if (IsDialogMessageW(window, ref message)) continue;
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        return 0;
    }

    private static void ChooseColors()
    {
        var contrast = new HighContrast { Size = (uint)sizeof(HighContrast) };
        isHighContrast = SystemParametersInfoW(0x42 /* SPI_GETHIGHCONTRAST */, contrast.Size, &contrast, 0) && (contrast.Flags & 1) != 0;
        // Those of the app (Theme/Palette.axaml), as 0xBBGGRR.
        (paper, ink, ink2, track) = isHighContrast ? (GetSysColor(5), GetSysColor(8), GetSysColor(8), GetSysColor(5))
            : isDark ? (0x1C1B1Bu, 0xF7F5F5u, 0xA8A1A1u, 0x3E3A3Au) : (0xF3F3F3u, 0x0C0B0Bu, 0x625C5Cu, 0xDEDADAu);
        background = CreateSolidBrush(paper);
    }

    /// Where the app's window is.
    private static (Area Area, bool IsMaximized) Place()
    {
        if (app != 0 && IsWindow(app))
        {
            var placement = new Placement { Length = (uint)sizeof(Placement) };
            if (IsZoomed(app) && GetWindowPlacement(app, ref placement)) return (OnScreen(placement.Normal), true);
            if (GetWindowRect(app, out var area) && area is { Width: > 0, Height: > 0 }) return (area, false);
        }
        // As large as a new window of the app (MainWindow.axaml), which takes this place.
        var scale = GetDpiForSystem();
        var (width, height) = (Math.Min((int)(1080 * scale / 96), GetSystemMetrics(0)), Math.Min((int)(720 * scale / 96), GetSystemMetrics(1) * 9 / 10));
        var (left, top) = ((GetSystemMetrics(0) - width) / 2, (GetSystemMetrics(1) - height) / 2);
        return (new() { Left = left, Top = top, Right = left + width, Bottom = top + height }, false);
    }

    /// Windows counts the place of a window that is not maximized from the corner that the taskbar leaves free.
    private static Area OnScreen(Area area)
    {
        const uint nearest = 2;
        var screen = new ScreenOf { Size = (uint)sizeof(ScreenOf) };
        if (!GetMonitorInfoW(MonitorFromWindow(app, nearest), ref screen)) return area;
        var (right, down) = (screen.Free.Left - screen.All.Left, screen.Free.Top - screen.All.Top);
        return new() { Left = area.Left + right, Top = area.Top + down, Right = area.Right + right, Bottom = area.Bottom + down };
    }

    [UnmanagedCallersOnly]
    private static nint Receive(nint hwnd, uint message, nint wide, nint @long)
    {
        switch (message)
        {
            case 0x02: // WM_DESTROY
                PostQuitMessage(0);
                return 0;
            case 0x05: // WM_SIZE
                Arrange();
                return 0;
            case 0x0F: // WM_PAINT
                Paint(hwnd);
                return 0;
            case 0x14: // WM_ERASEBKGND: it is painted at once with the rest.
                return 1;
            case 0x24: // WM_GETMINMAXINFO
                // Not smaller than the window of the app can be (MainWindow.axaml, and its frame), which takes this place.
                ((MinMax*)@long)->MinTrack = new() { X = 660 * dpi / 96, Y = 500 * dpi / 96 };
                return 0;
            case 0x111 when (wide & 0xFFFF) is OpenButton or 1: // WM_COMMAND, also Enter
                if (IsOver) OpenApp();
                return 0;
            case 0x113: // WM_TIMER
                if (wide == Look) Next();
                else Move();
                return 0;
            case 0x138: // WM_CTLCOLORSTATIC
                SetTextColor(wide, @long == title ? ink : ink2);
                SetBkColor(wide, paper);
                return background;
            case 0x135: // WM_CTLCOLORBTN
                return background;
            case 0x2E0: // WM_DPICHANGED
                var area = (Area*)@long;
                SetWindowPos(hwnd, 0, area->Left, area->Top, area->Width, area->Height, 0x4 | 0x10);
                Scale();
                return 0;
            default:
                return DefWindowProcW(hwnd, message, wide, @long);
        }
    }

    /// What the setup has written down.
    private static string? Last
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(InstalledVersion.Key);
                return key?.GetValue(UpdateResult.Last) as string;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    /// Nothing goes on any more, and the user can open the app.
    private static bool IsOver => stage is Stage.Installed or Stage.NotInstalled or Stage.CutOff;

    /// By the name alone: they run as administrator or as Windows itself, and nobody else learns more of them.
    private static bool SetupRuns
    {
        get
        {
            var all = Process.GetProcessesByName("PassTunnel.Setup").Concat(Process.GetProcessesByName("installer")).ToList();
            foreach (var one in all) one.Dispose();
            return all.Count > 0;
        }
    }

    private static void Next()
    {
        var now = watch.Look(Last, FindWindowW(AppClass, null) != 0, SetupRuns, Clock.Elapsed);
        if (now == Stage.Over) DestroyWindow(window);
        else if (now == Stage.OpensApp) OpenApp();
        else if (now != stage) Show(now);
    }

    private static void Show(Stage next)
    {
        stage = next;
        var version = Watch.VersionOf(Last);
        var (head, body) = next switch
        {
            Stage.Installing => (version == null ? "Installing the update" : $"Installing version {version}", "PassTunnel opens again by itself. This takes a minute or two."),
            Stage.Opening => ("Opening PassTunnel", "This takes a moment."),
            Stage.Installed => (version == null ? "The update is installed" : $"Version {version} is installed", "PassTunnel did not open by itself."),
            Stage.NotInstalled => ("The update was not installed", "The version you have still works."),
            _ => ("The update was interrupted", "PassTunnel did not open by itself.")
        };
        SetWindowTextW(title, head);
        SetWindowTextW(text, body);
        // What the taskbar and a screen reader say.
        SetWindowTextW(window, $"{Name}: {head}");
        ShowWindow(button, IsOver ? 5 : 0);
        if (IsOver && GetForegroundWindow() == window) SetFocus(button);
        Arrange();
        InvalidateRect(window, 0, false);
    }

    private static void OpenApp()
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PassTunnel");
            Process.Start(new ProcessStartInfo(Path.Combine(folder, "PassTunnel.exe")) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory })?.Dispose();
            AllowSetForegroundWindow(uint.MaxValue);
            Show(Stage.Opening);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // It stays, and has the button now or 40 seconds later.
            SetWindowTextW(text, "PassTunnel could not be opened.");
        }
    }

    // ---------------------------------------------------------------- what it looks like

    private static int Scaled(int size) => size * dpi / 96;

    /// For the screen it is on.
    private static void Scale()
    {
        dpi = (int)GetDpiForWindow(window);
        foreach (var font in new[] { titleFont, textFont }) if (font != 0) DeleteObject(font);
        titleFont = CreateFontW(-Scaled(20), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5 /* smooth */, 0, "Segoe UI");
        textFont = CreateFontW(-Scaled(14), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        const uint setFont = 0x30;
        SendMessageW(title, setFont, titleFont, 1);
        SendMessageW(text, setFont, textFont, 1);
        SendMessageW(button, setFont, textFont, 1);
        if (icon != 0) DestroyIcon(icon);
        iconSize = Scaled(64);
        icon = LoadImageW(GetModuleHandleW(null), 32512, 1 /* an icon */, iconSize, iconSize, 0);
        Arrange();
        InvalidateRect(window, 0, false);
    }

    /// From top to bottom, in the middle: the icon 64, the title 28, the text 20, and the bar 4 or the button 32.
    private static int Top()
    {
        GetClientRect(window, out var area);
        return Math.Max(Scaled(16), (area.Height - Scaled(64 + 20 + 28 + 6 + 20 + 28 + 32)) / 2);
    }

    private static void Arrange()
    {
        if (button == 0) return;
        GetClientRect(window, out var area);
        var top = Top();
        Put(title, Scaled(16), top + Scaled(84), area.Width - Scaled(32), Scaled(28));
        Put(text, Scaled(16), top + Scaled(118), area.Width - Scaled(32), Scaled(20));
        Put(button, (area.Width - Scaled(160)) / 2, top + Scaled(166), Scaled(160), Scaled(32));

        static void Put(nint one, int left, int top, int width, int height) => SetWindowPos(one, 0, left, top, width, height, 0x4 | 0x10);
    }

    private static Area Bar()
    {
        GetClientRect(window, out var area);
        var (width, top) = (Math.Min(Scaled(280), area.Width - Scaled(32)), Top() + Scaled(166));
        return new() { Left = (area.Width - width) / 2, Top = top, Right = (area.Width + width) / 2, Bottom = top + Scaled(4) };
    }

    private static void Move()
    {
        if (IsWindow(app)) appWasInFront = GetForegroundWindow() == app;
        else if (appWasInFront)
        {
            appWasInFront = false;
            SetForegroundWindow(window);
        }
        // The new app takes the front from this one. Not all the time, because Windows then lets any other program do it too.
        if (stage == Stage.Opening && GetForegroundWindow() == window) AllowSetForegroundWindow(uint.MaxValue);
        if (!moves || stage is not (Stage.Installing or Stage.Opening)) return;
        var bar = Bar();
        InvalidateRect(window, (nint)(&bar), false);
    }

    private static void Paint(nint hwnd)
    {
        var screen = BeginPaint(hwnd, out var paint);
        GetClientRect(hwnd, out var area);
        // First beside the screen, so that nothing flickers.
        var memory = CreateCompatibleDC(screen);
        var picture = CreateCompatibleBitmap(screen, Math.Max(1, area.Width), Math.Max(1, area.Height));
        var before = SelectObject(memory, picture);
        FillRect(memory, ref area, background);
        if (icon != 0) DrawIconEx(memory, (area.Width - iconSize) / 2, Top(), icon, iconSize, iconSize, 0, 0, 3);
        if (stage is Stage.Installing or Stage.Opening)
        {
            // How long it takes nobody knows, so it only says that something goes on.
            var bar = Bar();
            Fill(memory, bar, track);
            var length = bar.Width * 2 / 5;
            var way = moves ? Clock.Elapsed.TotalSeconds % 1.8 / 1.8 : 0.5;
            // Slow at both ends.
            var from = bar.Left - length + (int)((bar.Width + length) * (way * way * (3 - 2 * way)));
            Fill(memory, bar with { Left = Math.Max(bar.Left, from), Right = Math.Min(bar.Right, from + length) }, ink);
        }
        BitBlt(screen, 0, 0, area.Width, area.Height, memory, 0, 0, 0x00CC0020);
        SelectObject(memory, before);
        DeleteObject(picture);
        DeleteDC(memory);
        EndPaint(hwnd, ref paint);
        if (isDrawn) return;
        isDrawn = true;
        GdiFlush();
        // Whoever has started it may have stopped waiting.
        try { Console.WriteLine(Drawn); }
        catch (IOException) { }
    }

    private static void Fill(nint target, Area area, uint color)
    {
        if (area.Width <= 0) return;
        var brush = CreateSolidBrush(color);
        FillRect(target, ref area, brush);
        DeleteObject(brush);
    }
}
