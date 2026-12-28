using PassTunnel.Setup.Checks;

// PassTunnel.Setup.Checks [WORD]     only the checks with this word in their name
var failed = 0;
foreach (var (name, check) in SetupChecks.All.Concat(FileChecks.All).Concat(UpdateChecks.All).Concat(WatchChecks.All).Where(check => args.Length == 0 || check.Item1.Contains(args[0])))
{
    try
    {
        check();
        Console.WriteLine($"PASS  {name}");
    }
    catch (Exception e)
    {
        failed++;
        Console.WriteLine($"FAIL  {name}: {(e is CheckFailed ? e.Message : e)}");
    }
}
Console.WriteLine(failed == 0 ? "every check passed" : $"{failed} failed");
return failed == 0 ? 0 : 1;

namespace PassTunnel.Setup.Checks
{
    internal sealed class CheckFailed(string text) : Exception(text);
}
