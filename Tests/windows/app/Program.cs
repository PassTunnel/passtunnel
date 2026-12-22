using System.Diagnostics;
using PassTunnel.App.Checks;
using PassTunnel.App.Live;
using PassTunnel.CoreInterface;

// PassTunnel.App.Checks LIBRARY [WORD]     what the app does, with everything around it made up
// PassTunnel.App.Checks windows [WORD]     the calls that only Windows has; changes the clipboard and an entry of this user's registry
// PassTunnel.App.Checks whole LIBRARY PROFILE connected|NoAccess|NotRunning     the app with the real service; the password on standard input
// Three more are for the checks themselves: they start this program again.
switch (args)
{
    case ["write", var folder]: return DiskChecks.WriteForever(folder);
    case ["instance", var folder]: return DiskChecks.Instance(folder);
    case ["name", var folder]: return DiskChecks.TakeName(folder);
    case ["whole", var library, var profile, var expected]: return WholeWay.Run(library, profile, expected);
    case ["windows", .. var words]: return Run(WindowsChecks.All, words);
    case [var library, .. var words]:
        World.Library = new Library(new PassTunnelCore(Path.GetFullPath(library)));
        try { return Run([.. ProfileChecks.All, .. ConnectChecks.All, .. AppChecks.All, .. UpdateChecks.All, .. DiskChecks.All], words); }
        finally { Directory.Delete(World.Folder, recursive: true); }
    default:
        Console.Error.WriteLine("PassTunnel.App.Checks LIBRARY|windows [WORD]");
        return 2;
}

static int Run(IReadOnlyList<(string Name, Action Check)> checks, string[] words)
{
    var failed = 0;
    var chosen = checks.Where(check => words.All(word => check.Name.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();
    foreach (var (name, check) in chosen)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            check();
            Console.WriteLine($"ok    {name} ({clock.ElapsedMilliseconds} ms)");
        }
        catch (Exception e)
        {
            failed++;
            Console.WriteLine($"FAIL  {name}: {(e is CheckFailed ? e.Message : e)}");
        }
    }
    Console.WriteLine($"{chosen.Count - failed} of {chosen.Count} checks passed");
    return failed == 0 && chosen.Count > 0 ? 0 : 1;
}
