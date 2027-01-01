using System.Diagnostics;
using PassTunnel.App.Checks;
using PassTunnel.App.Live;
using PassTunnel.App.Windows;
using PassTunnel.CoreInterface;

// PassTunnel.App.Checks LIBRARY [WORD]     what the app does, with everything around it made up
// PassTunnel.App.Checks windows [WORD]     the calls that only Windows has; changes the clipboard and an entry of this user's registry
// PassTunnel.App.Checks whole LIBRARY PROFILE connected|reconnected|moved|NoAccess|NotRunning     the app with the real service; the password on standard input
// PassTunnel.App.Checks whole LIBRARY FOLDER several|conflicts|full     the same with two connections; the profiles are in the folder
// PassTunnel.App.Checks whole LIBRARY FOLDER stored     only adds profiles, for the installed command; the password on standard input
// The others are for the checks themselves: they start this program again.
switch (args)
{
    case ["write", var folder]: return DiskChecks.WriteForever(folder);
    case ["instance", var folder]: return DiskChecks.Instance(folder);
    case ["name", var folder]: return DiskChecks.TakeName(folder);
    case ["copy", var text]: return WindowsChecks.Copy(text);
    case ["hold"]: return WindowsChecks.Hold();
    case ["ask", var file]: return ConsoleChecks.Ask(file);
    case ["read"]: return ConsoleChecks.Read();
    case ["leave", var file]: return ConsoleChecks.Leave(file);
    case ["stay", var file]: return ConsoleChecks.Stay(file);
    case ["copy-code", var code, var seconds]: return ConsoleChecks.CopyCode(code, seconds);
    case [ClipboardHelper.Argument, var pipe]: return ClipboardHelper.Run(pipe);
    case ["whole", var library, var profile, var expected]: return WholeWay.Run(library, profile, expected);
    case ["windows", .. var words]: return Run([.. WindowsChecks.All, .. WindowsHelloChecks.All, .. ConsoleChecks.All], words);
    case [var library, .. var words]:
        World.Library = new Library(new PassTunnelCore(Path.GetFullPath(library)));
        try { return Run([.. CommandChecks.All, .. ShellChecks.All, .. ShellConnectChecks.All, .. ShellProfileChecks.All, .. McpChecks.All, .. ReplacedChecks.All, .. TogetherChecks.All, .. ProfileChecks.All, .. ConnectChecks.All, .. ReconnectChecks.All, .. SeveralChecks.All, .. AskChecks.All, .. AccountChecks.All, .. HelloChecks.All, .. HelloAppChecks.All, .. HelloAppChecks.Meanwhile, .. AppChecks.All, .. UpdateChecks.All, .. UpdateCommandChecks.All, .. SilentUpdateChecks.All, .. QrChecks.All, .. DiskChecks.All], words); }
        finally { Directory.Delete(World.Folder, recursive: true); }
    default:
        Console.Error.WriteLine("PassTunnel.App.Checks LIBRARY|windows [WORD]");
        return 2;
}

static int Run(IReadOnlyList<(string Name, Action Check)> checks, string[] words)
{
    var limit = TimeSpan.FromSeconds(45);
    var failed = 0;
    var chosen = checks.Where(check => words.All(word => check.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
    foreach (var (name, check) in chosen)
    {
        var clock = Stopwatch.StartNew();
        Exception? error = null;
        // On a thread of its own: one that never ends is named, left behind, and ends with the program.
        var thread = new Thread(() => { try { check(); } catch (Exception e) { error = e; } }) { IsBackground = true };
        thread.Start();
        if (!thread.Join(limit)) error = new CheckFailed($"it was not over after {limit.TotalSeconds} s");
        if (Interlocked.Exchange(ref FakeService.NamelessEnds, 0) > 0) error ??= new CheckFailed("a disconnect did not say which connection it means");
        if (Interlocked.Exchange(ref FakeFiles.Unguarded, 0) > 0) error ??= new CheckFailed("a file that both programs change was changed without holding the files");
        if (error == null) Console.WriteLine($"ok    {name} ({clock.ElapsedMilliseconds} ms)");
        else
        {
            failed++;
            Console.WriteLine($"FAIL  {name}: {(error is CheckFailed ? error.Message : error)}");
        }
    }
    Console.WriteLine($"{chosen.Count - failed} of {chosen.Count} checks passed");
    return failed == 0 && chosen.Count > 0 ? 0 : 1;
}
