using System.Diagnostics;
using System.Windows.Automation;
using Microsoft.Win32;
using PassTunnel.App;
using PassTunnel.App.Live;
using PassTunnel.App.Start;

// PassTunnel.App.Start update ...
// Clicks through an update: `UpdateClicks`.
// PassTunnel.App.Start between PROGRAM FILE
// The window that stays during an update, when nothing opens the app: `UpdateClicks.Between`.
// PassTunnel.App.Start seat|ask|window ...
// For updates that install themselves: `Seat`, `Ask`, `WindowClicks`.
// PassTunnel.App.Start console ...
// Runs a command at a terminal: `Terminal`.
// PassTunnel.App.Start store PATH-OF-PassTunnel.exe FOLDER
// Adds a profile for this user. The folder is for what is written meanwhile.
//
// PassTunnel.App.Start PATH-OF-PassTunnel.exe FOLDER
// Starts the app four times, with PassTunnelAppCore.dll beside it: for a user who has nothing yet, then with a stored profile, each with the
// light and the dark apps of Windows. Puts pictures of its window into the folder. Fails if the app ends by itself, shows no window or not what
// it should, logs an error or has a wrong title bar. A desktop that allows no picture is no failure.
// The profile goes where the app of this user keeps its own, so this does not run for somebody who uses the app.
if (args is ["between", var program, var file]) return UpdateClicks.Between(program, file);
if (args is ["alone", var alone]) return UpdateClicks.Alone(alone);
if (args is ["update", ..]) return UpdateClicks.Run(args[1..]);
if (args is ["seat", var seat]) return Seat.Run(seat);
if (args is ["ask", ..]) return Ask.Run(args[1..]);
if (args is ["window", ..]) return WindowClicks.Run(args[1..]);
if (args is ["console", ..]) return Terminal.Run(args[1..]);
if (args is ["store", var installed, var temporary])
{
    Example.Store(installed, temporary);
    return 0;
}
if (args.Length != 2)
{
    Console.Error.WriteLine("Which app, and which folder do the pictures go to?");
    return 2;
}
const string themeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", themeName = "AppsUseLightTheme";
var (app, folder) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]));
Directory.CreateDirectory(folder);
var data = DiskFiles.DefaultRoot;
if (Directory.Exists(data))
{
    Console.Error.WriteLine($"This user has the app already: {data}");
    return 2;
}
var before = Registry.GetValue(themeKey, themeName, null);
var isFine = true;
try
{
    foreach (var what in new[] { "empty", "profile" })
    {
        if (what == "profile") Example.Store(app, folder);
        foreach (var theme in new[] { "light", "dark" })
        {
            Registry.SetValue(themeKey, themeName, theme == "light" ? 1 : 0, RegistryValueKind.DWord);
            isFine &= Check(what, theme);
        }
    }
}
finally
{
    if (Directory.Exists(data)) Directory.Delete(data, recursive: true);
    if (before != null) Registry.SetValue(themeKey, themeName, before, RegistryValueKind.DWord);
}
return isFine ? 0 : 1;

// The page behind the entry of the sidebar, because the first one can be about the service, which a runner does not have.
void Open(string what, AutomationElement window)
{
    var isProfile = what == "profile";
    var entries = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, isProfile ? ControlType.ListItem : ControlType.Button)).Cast<AutomationElement>().ToList();
    var name = isProfile ? Example.Name : Texts.AddVpn;
    if (entries.FirstOrDefault(entry => entry.Current.Name.StartsWith(name)) is not { } found) throw new InvalidOperationException($"no \"{name}\" in the sidebar");
    if (isProfile) ((SelectionItemPattern)found.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    else ((InvokePattern)found.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    Thread.Sleep(1000);
    // Something that only that page has.
    var expected = isProfile ? "vpn.example.com:1194" : Texts.DropFile;
    var texts = window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>().Select(text => text.Current.Name).ToList();
    if (!texts.Any(text => text.Contains(expected))) throw new InvalidOperationException($"no \"{expected}\" on the page, but: {string.Join(" | ", texts)}");
}

bool Check(string what, string mode)
{
    var theme = $"{what}-{mode}";
    var log = Path.Combine(folder, $"app-{theme}.log");
    File.WriteAllText(log, "");
    var start = new ProcessStartInfo(app) { UseShellExecute = false, RedirectStandardError = true };
    start.Environment["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location;
    start.Environment[StartupHook.LogVariable] = log;
    using var process = Process.Start(start)!;
    var errors = process.StandardError.ReadToEndAsync();
    var problems = new List<string>();
    try
    {
        var window = WaitForWindow(process);
        if (window != 0)
        {
            // Time for the window to appear, and for the clock of the app to run.
            process.WaitForExit(TimeSpan.FromSeconds(5));
            if (!process.HasExited)
            {
                Screen.Save(window, Path.Combine(folder, $"window-{theme}.png"));
                problems.AddRange(TitleBar.Check(window));
                try
                {
                    Open(what, AutomationElement.FromHandle(window));
                    Screen.Save(window, Path.Combine(folder, $"window-{theme}-opened.png"));
                }
                catch (Exception e) when (e is InvalidOperationException or ElementNotAvailableException) { problems.Add(e.Message); }
                Screen.Maximize(window);
                Screen.Save(window, Path.Combine(folder, $"window-{theme}-maximized.png"));
                problems.AddRange(TitleBar.Check(window).Select(problem => $"maximized: {problem}"));
            }
        }
        else if (!process.HasExited && Environment.UserInteractive) problems.Add("no window after 30 s");
        else if (!process.HasExited) Console.WriteLine($"{theme}: this session has no desktop, so there is no window to look at");
        if (process.WaitForExit(TimeSpan.FromSeconds(2))) problems.Add($"ended by itself with 0x{process.ExitCode:X8}");
    }
    finally
    {
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
    }
    if (errors.Result.Trim() is { Length: > 0 } text) problems.Add($"wrote to standard error:\n{text}");
    foreach (var line in File.ReadLines(log).Distinct())
    {
        Console.WriteLine($"{theme}: {line}");
        if (line.StartsWith("Error") || line.StartsWith("Fatal")) problems.Add($"logged: {line}");
    }
    foreach (var problem in problems) Console.WriteLine($"{theme}: FAILED: {problem}");
    if (problems.Count == 0) Console.WriteLine($"{theme}: the app ran and logged no error");
    return problems.Count == 0;
}

static nint WaitForWindow(Process process)
{
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed < TimeSpan.FromSeconds(30) && !process.WaitForExit(200))
    {
        process.Refresh();
        if (process.MainWindowHandle != 0) return process.MainWindowHandle;
    }
    return 0;
}
