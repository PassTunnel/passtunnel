using System.Diagnostics;
using Microsoft.Win32;
using PassTunnel.App.Start;

// PassTunnel.App.Start PATH-OF-PassTunnel.exe FOLDER
// Starts the app twice, with the light and the dark apps of Windows, for a few seconds each, and puts a picture of its window
// into the folder, also maximized. Fails if the app ends by itself, shows no window, logs an error or has a wrong title bar. A desktop that allows no picture is no failure.
if (args.Length != 2)
{
    Console.Error.WriteLine("Which app, and which folder do the pictures go to?");
    return 2;
}
const string themeKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", themeName = "AppsUseLightTheme";
var (app, folder) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]));
Directory.CreateDirectory(folder);
var before = Registry.GetValue(themeKey, themeName, null);
var isFine = true;
try
{
    foreach (var theme in new[] { "light", "dark" })
    {
        Registry.SetValue(themeKey, themeName, theme == "light" ? 1 : 0, RegistryValueKind.DWord);
        isFine &= Check(theme);
    }
}
finally
{
    if (before != null) Registry.SetValue(themeKey, themeName, before, RegistryValueKind.DWord);
}
return isFine ? 0 : 1;

bool Check(string theme)
{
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
