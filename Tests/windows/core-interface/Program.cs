using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace PassTunnel.CoreInterface;

sealed class CheckFailed(string message, Exception? inner = null) : Exception(message, inner);

static class Check
{
    public static void That(bool ok, string what)
    {
        if (!ok) throw new CheckFailed(what);
    }

    public static void Equal<T>(T expected, T actual, string what) =>
        That(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected {expected}, got {actual}");

    /// <summary>
    /// Deletes a folder after a check. Only reports what goes wrong: an exception here would hide the one of a failed check.
    /// Junctions go first, because .NET takes them for mounted volumes when it deletes what is in a folder.
    /// </summary>
    public static void Delete(string folder, params string[] junctions)
    {
        try
        {
            foreach (var junction in junctions.Where(Directory.Exists)) Directory.Delete(junction);
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"  not deleted: {folder}: {e.Message}");
        }
    }
}

static class Program
{
    /// <summary>The name of every hostile case before it runs, for a crash.</summary>
    public static StreamWriter? Log { get; private set; }

    /// <summary>
    /// <c>check FIXTURES LIBRARY LOG</c> runs everything one of the two libraries is there for; <c>load LIBRARY</c>
    /// only loads it, uses it once and lists the DLLs of the process.
    /// </summary>
    static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["check", var fixtures, var library, var log]:
                    Log = new StreamWriter(log) { AutoFlush = true };
                    // Less than the 1 MB a thread usually has on Windows.
                    Run(() => Everything(fixtures, new PassTunnelCore(library)), 512 << 10);
                    break;
                case ["load", var library]:
                    Load(library);
                    break;
                default:
                    Console.Error.WriteLine("usage: check FIXTURES LIBRARY LOG | load LIBRARY");
                    return 2;
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAILED: {(e is CheckFailed ? e.Message : e)}");
            return 1;
        }
    }

    static void Run(Action body, int stack)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); } catch (Exception e) { failure = e; }
        }, stack);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Throw(failure);  // keeps its stack
    }

    static void Everything(string fixtures, PassTunnelCore library)
    {
        var all = FixtureChecks.Load(fixtures);
        var cases = all.Where(c => c.ForService == library.IsForService).ToList();
        Step("threads", () => HostileChecks.Threads(library, cases));
        Step("golden cases", () =>
        {
            var ran = FixtureChecks.Run(library, cases);
            Check.Equal(cases.Count, ran, "cases");
            Console.WriteLine($"  {ran} cases passed; the other {all.Count - ran} of {all.Count} are for the other library");
        });
        Step("hostile input", () =>
        {
            if (library.IsForService) HostileChecks.Service(library, cases, 20000);
            else HostileChecks.App(library, cases, 40000);
        });
        Step("memory", () => HostileChecks.Memory(library));
    }

    static void Step(string name, Action body)
    {
        Console.WriteLine(name);
        var clock = Stopwatch.StartNew();
        body();
        Console.WriteLine($"  passed in {clock.Elapsed.TotalSeconds:0.0} s");
    }

    static void Load(string path)
    {
        var clock = Stopwatch.StartNew();
        var library = new PassTunnelCore(path);
        if (library.IsForService)
        {
            library.Sanitize("client\nremote vpn.example.com\n"u8);
        }
        else
        {
            library.Call("totp/code", """{"secret_hex":"00","digits":6,"period":30,"algorithm":"sha1","time":0}"""u8);
            library.Call("slugs/make", """{"profile_name":"Şirket"}"""u8);
        }
        Console.Error.WriteLine($"{Path.GetFileName(path)}: loaded and used in {clock.ElapsedMilliseconds} ms");
        foreach (ProcessModule module in Process.GetCurrentProcess().Modules) Console.WriteLine(module.FileName);
    }
}
