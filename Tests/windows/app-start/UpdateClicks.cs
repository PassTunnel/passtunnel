using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using PassTunnel.App.Live;

namespace PassTunnel.App.Start;

/// `PassTunnel.App.Start update PATH-OF-PassTunnel.exe FOLDER VERSION none|betas|install|old|refused`, with an installed app that looks for its updates on
/// a server of the proof. Opens the settings and has it look, then:
/// `none`: VERSION must not be offered.
/// `betas`: turns on the betas first, and goes on as `install`.
/// `install`: clicks "Update", waits until the app has closed, and until that version has opened by itself with the profile.
/// `PassTunnel.Update` must be seen in between, in the place of the window, and be gone afterwards.
/// `old`: the same with an app from before 1.9.2-beta.6, which has no such program. The window of the installer is there instead.
/// `refused`: clicks "Update". The app must say that this is not the update, still run and offer the page.
/// Adds a profile if there is none.
/// `PassTunnel.App.Start update FOLDER message [NAME]`: waits for what an update's installer says when it has failed, and clicks "OK". The picture is `update-NAME.png`.
internal static class UpdateClicks
{
    public static int Run(string[] args)
    {
        if (args is [var pictures, "message", .. { Length: < 2 } name]) return Message(pictures, name is [var one] ? one : "failed");
        if (args is not [var app, var folder, var version, "none" or "betas" or "install" or "old" or "refused"])
        {
            Console.Error.WriteLine("update PATH-OF-PassTunnel.exe FOLDER VERSION none|betas|install|old|refused");
            return 2;
        }
        Directory.CreateDirectory(folder);
        if (!Directory.Exists(Path.Combine(DiskFiles.DefaultRoot, "profiles")))
        {
            // In a program of its own: it loads a library of the installed files, which the installer would find in use.
            using var store = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["store", app, folder]) { UseShellExecute = false })!;
            store.WaitForExit();
        }
        try
        {
            Go(app, folder, version, args[3]);
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or ElementNotAvailableException)
        {
            Console.WriteLine($"FAILED: {e.Message}");
            return 1;
        }
    }

    private static void Go(string app, string folder, string version, string what)
    {
        using var process = Process.Start(new ProcessStartInfo(app) { UseShellExecute = false })!;
        var window = Window(process);
        var page = AutomationElement.FromHandle(window);
        Click(page, Texts.Settings);
        // Once a day it downloads what it has found, while the page is read.
        string[] offers = [.. new[] { Texts.UpdateAvailable, Texts.UpdateDownloading, Texts.UpdateReady }.Select(text => string.Format(text, version))];
        if (what == "betas")
        {
            var betas = Wait(page, ControlType.Button, Texts.GetBetas, "the switch");
            ((TogglePattern)betas.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
            Thread.Sleep(1000);
        }
        // Unless it has seen it before, or the switch made it look.
        if (Find(page, ControlType.Button, Texts.UpdateInstall) == null) Click(page, Texts.CheckNow);
        if (what == "none")
        {
            Wait(page, ControlType.Text, Texts.UpdateNone, "the answer that there is nothing");
            Save("nothing-new");
            process.Kill();
            process.WaitForExit();
            Console.WriteLine($"{version} is not offered");
            return;
        }
        for (var i = 0; i < 240 && !WhatItSays(page).Intersect(offers).Any(); i++) Thread.Sleep(250);
        if (!WhatItSays(page).Intersect(offers).Any()) throw new InvalidOperationException($"{version} is not offered, but: {string.Join(" | ", WhatItSays(page))}");
        Save($"{what}-offer");
        Click(page, Texts.UpdateInstall);
        if (what == "refused")
        {
            Wait(page, ControlType.Text, Texts.UpdateNotGenuine, "the refusal");
            _ = Find(page, ControlType.Button, Texts.OpenDownload) ?? throw new InvalidOperationException("the page is not offered");
            Save("refused");
            if (process.HasExited) throw new InvalidOperationException("the app has ended");
            process.Kill();
            process.WaitForExit();
            Console.WriteLine("the app says that this is not the update");
            return;
        }

        using var self = Process.GetCurrentProcess();
        var here = self.SessionId;
        var clock = Stopwatch.StartNew();
        // Moved, so that the middle of the screen is not taken for its place.
        MoveWindow(window, 30, 20, 900, 640, true);
        Thread.Sleep(500);
        GetWindowRect(window, out var place);
        if (!process.WaitForExit(TimeSpan.FromMinutes(4)))
        {
            Save($"{what}-stuck");
            throw new InvalidOperationException("the app was not closed for the update, and says: " + string.Join(" | ", WhatItSays(page)));
        }
        Console.WriteLine($"the app was closed after {clock.Elapsed.TotalSeconds:0} s");
        var between = what == "old" ? 0 : FindWindowW(BetweenClass, null);
        if (what != "old")
        {
            if (between == 0 || !IsWindowVisible(between)) throw new InvalidOperationException("nothing is in the place of the window");
            GetWindowRect(between, out var there);
            if (there != place) throw new InvalidOperationException($"the window of the update is at {there}, and the app was at {place}");
            var says = WhatItSays(AutomationElement.FromHandle(between)).ToList();
            if (!says.Contains($"Installing version {version}")) throw new InvalidOperationException($"the window of the update says: {string.Join(" | ", says)}");
            Screen.Save(between, Path.Combine(folder, $"update-{what}-between.png"));
        }
        Process? next = null;
        while (next == null && clock.Elapsed < TimeSpan.FromMinutes(6))
        {
            Thread.Sleep(500);
            next = Process.GetProcessesByName("PassTunnel").FirstOrDefault(one => one.Id != process.Id && one.SessionId == here);
        }
        if (next == null) throw new InvalidOperationException("the app was not opened again");
        window = Window(next);
        if (what != "old")
        {
            for (var i = 0; i < 40 && IsWindow(between); i++) Thread.Sleep(250);
            if (IsWindow(between)) throw new InvalidOperationException("the window of the update stays");
            GetWindowRect(window, out var there);
            if (there != place) throw new InvalidOperationException($"the new app is at {there}, and the last one was at {place}");
            Console.WriteLine($"the window of the update was at {place}, and the new app is there now");
        }
        page = AutomationElement.FromHandle(window);
        Click(page, Texts.Settings);
        Wait(page, ControlType.Text, string.Format(Texts.Version, version), "its version");
        Save($"{what}-done");
        var profile = page.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>();
        if (!profile.Any(entry => entry.Current.Name.StartsWith(Example.Name))) throw new InvalidOperationException("the profile is gone");
        Console.WriteLine($"{version} was opened again after {clock.Elapsed.TotalSeconds:0} s, with the profile");

        void Save(string name)
        {
            // The updates are at the end of the page.
            foreach (var part in page.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true)).Cast<AutomationElement>())
            {
                var scroll = (ScrollPattern)part.GetCurrentPattern(ScrollPattern.Pattern);
                if (scroll.Current.VerticallyScrollable) scroll.SetScrollPercent(ScrollPattern.NoScroll, 100);
            }
            Screen.Save(window, Path.Combine(folder, $"update-{name}.png"));
        }
    }

    /// `PassTunnel.App.Start between PROGRAM FILE`: opens the window of an update when none is at work and no app runs, so it offers to open the app. Does that.
    public static int Between(string program, string file)
    {
        try
        {
            // No window has this number, so it is one that an app has left behind.
            using var process = Drawn(program, "1");
            var window = FindWindowW(BetweenClass, null);
            var page = AutomationElement.FromHandle(window);
            Wait(page, ControlType.Button, "Open PassTunnel", "the button");
            Screen.Save(window, file);
            Click(page, "Open PassTunnel");
            // By itself it would close 30 seconds after the app runs.
            if (!process.WaitForExit(TimeSpan.FromSeconds(25))) throw new InvalidOperationException("the app does not close the window of the update");
            SeesApp();
            Console.WriteLine("the window of the update offered to open the app, and closed when it was there");
            return 0;
        }
        catch (Exception e) when (e is InvalidOperationException or ElementNotAvailableException)
        {
            Console.WriteLine($"FAILED: {e.Message}");
            return 1;
        }
    }

    /// `PassTunnel.App.Start alone PROGRAM`: the same window as an app opens it that is started during an update. It opens the app by itself.
    public static int Alone(string program)
    {
        try
        {
            using var process = Drawn(program, "0");
            // It waits 12 seconds for the setup to do it. By itself it would close 30 seconds after the app runs.
            if (!process.WaitForExit(TimeSpan.FromSeconds(38))) throw new InvalidOperationException("the window of the update stays");
            SeesApp();
            Console.WriteLine("the window of the update opened the app by itself, and closed when it was there");
            return 0;
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine($"FAILED: {e.Message}");
            return 1;
        }
    }

    private static Process Drawn(string program, string number)
    {
        var process = Process.Start(new ProcessStartInfo(program, [number, "dark"]) { UseShellExecute = false, RedirectStandardOutput = true })!;
        if (process.StandardOutput.ReadLine() != "drawn") throw new InvalidOperationException("the window of the update was not drawn");
        return process;
    }

    private static void SeesApp()
    {
        using var self = Process.GetCurrentProcess();
        using var app = Process.GetProcessesByName("PassTunnel").FirstOrDefault(one => one.SessionId == self.SessionId) ?? throw new InvalidOperationException("the app does not run");
        if (!IsWindowVisible(Window(app))) throw new InvalidOperationException("the app shows no window");
    }

    private const string BetweenClass = "PassTunnel.UpdateWindow";

    private record struct Area(int Left, int Top, int Right, int Bottom);

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern nint FindWindowW(string name, string? title);
    [DllImport("user32")] private static extern bool IsWindow(nint window);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool GetWindowRect(nint window, out Area area);
    [DllImport("user32")] private static extern bool MoveWindow(nint window, int left, int top, int width, int height, bool paints);

    private static int Message(string folder, string name)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromMinutes(5); Thread.Sleep(500))
        {
            // The name of the copy that PassTunnel.Setup starts.
            foreach (var installer in Process.GetProcessesByName("installer"))
            {
                foreach (var window in AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, installer.Id)).Cast<AutomationElement>())
                {
                    if (Find(window, ControlType.Button, "OK") is not { } ok) continue;
                    Directory.CreateDirectory(folder);
                    Screen.Save(window.Current.NativeWindowHandle, Path.Combine(folder, $"update-{name}.png"));
                    Console.WriteLine($"the installer says: {string.Join(" | ", WhatItSays(window))}");
                    ((InvokePattern)ok.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    return 0;
                }
            }
        }
        Console.WriteLine("FAILED: the installer said nothing");
        return 1;
    }

    internal static nint Window(Process process)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (process.WaitForExit(200)) throw new InvalidOperationException($"the app ended with 0x{process.ExitCode:X8}");
            process.Refresh();
            if (process.MainWindowHandle == 0) continue;
            Thread.Sleep(2000);
            return process.MainWindowHandle;
        }
        throw new InvalidOperationException("no window after 60 s");
    }

    private static AutomationElement? Find(AutomationElement page, ControlType type, string name) => page.FindFirst(TreeScope.Descendants,
        new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, type), new PropertyCondition(AutomationElement.NameProperty, name)));

    internal static AutomationElement Wait(AutomationElement page, ControlType type, string name, string what)
    {
        for (var i = 0; i < 240; i++)
        {
            if (Find(page, type, name) is { } found) return found;
            Thread.Sleep(250);
        }
        throw new InvalidOperationException($"{what} did not come (\"{name}\"), but: {string.Join(" | ", WhatItSays(page))}");
    }

    internal static void Click(AutomationElement page, string name)
    {
        var button = Wait(page, ControlType.Button, name, "a button");
        for (var i = 0; i < 40 && !button.Current.IsEnabled; i++) Thread.Sleep(250);
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        Thread.Sleep(500);
    }

    private static IEnumerable<string> WhatItSays(AutomationElement page) =>
        page.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>().Select(text => text.Current.Name);
}
