using System.Diagnostics;
using PassTunnel.App.Live;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Real files and processes.
internal static class DiskChecks
{
    private const string Name = "profiles/work.json";
    private const int Length = 300_000;

    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a write that fails leaves the old file", FailedWrite),
        ("a write that is cut off leaves a whole file", CutOff),
        ("one app at a time, and the second shows the first", OneInstance),
        ("the app can start again after a crash", AfterCrash),
        ("the notification area gets the picture of its size", Pictures)
    ];

    private static string NewFolder() => Directory.CreateDirectory(Path.Combine(Folder, Guid.NewGuid().ToString("N"))).FullName;

    /// This program again, in a process of its own.
    private static Process Again(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(DiskChecks).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private static void FailedWrite()
    {
        var folder = NewFolder();
        var files = new DiskFiles(folder);
        Same(0, files.List("profiles").Count, "files at first");
        That(files.Read(Name) == null, "there is one already");
        files.Write(Name, "old"u8);
        // The unfinished file cannot be written where a folder is.
        var unfinished = Path.Combine(folder, "profiles", "work.json.tmp");
        Directory.CreateDirectory(unfinished);
        try
        {
            files.Write(Name, "new"u8);
            throw new CheckFailed("the failure is not said");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        That(files.Read(Name)!.AsSpan().SequenceEqual("old"u8), "the old file is gone");
        Directory.Delete(unfinished);
        File.WriteAllText(unfinished, "cut o");
        Same(Name, files.List("profiles").Single(), "files, without one that is not finished");
        files.Write(Name, "new"u8);
        That(files.Read(Name)!.AsSpan().SequenceEqual("new"u8) && !File.Exists(unfinished), "the new file is not there");
        files.Delete(Name);
        files.Delete(Name);
        That(files.Read(Name) == null, "it is not deleted");
    }

    /// For `CutOff`: whole files, each of one letter.
    public static int WriteForever(string folder)
    {
        var files = new DiskFiles(folder);
        for (var i = 0; ; i++)
        {
            files.Write(Name, Enumerable.Repeat((byte)('a' + i % 26), Length).ToArray());
            if (i == 0) Console.WriteLine("writing");
        }
    }

    private static void CutOff()
    {
        var folder = NewFolder();
        var random = new Random(396);
        for (var i = 0; i < 12; i++)
        {
            using var process = Again("write", folder);
            process.StandardOutput.ReadLine();
            Thread.Sleep(random.Next(5, 60));
            process.Kill();
            process.WaitForExit();
            var content = new DiskFiles(folder).Read(Name)!;
            That(content.Length == Length && content.All(letter => letter == content[0]), $"half a file after {i + 1} tries");
        }
    }

    /// For the two below: an app that waits until it is started again, or that finds another.
    public static int Instance(string folder)
    {
        using var shown = new ManualResetEventSlim();
        using var instance = SingleInstance.Start(folder, shown.Set);
        Console.WriteLine(instance == null ? "second" : "first");
        if (instance != null) Console.WriteLine(shown.Wait(TimeSpan.FromSeconds(20)) ? "shown" : "never shown");
        return 0;
    }

    private static void OneInstance()
    {
        var folder = NewFolder();
        using var first = Again("instance", folder);
        Same("first", first.StandardOutput.ReadLine(), "the first");
        using var second = Again("instance", folder);
        Same("second", second.StandardOutput.ReadLine(), "the second");
        Same("shown", first.StandardOutput.ReadLine(), "the first after the second");
        second.WaitForExit();
        first.WaitForExit();
        using var other = SingleInstance.Start(NewFolder(), () => { });
        using var another = SingleInstance.Start(NewFolder(), () => { });
        That(other != null && another != null, "another user cannot start it");
    }

    private static void AfterCrash()
    {
        var folder = NewFolder();
        using var first = Again("instance", folder);
        Same("first", first.StandardOutput.ReadLine(), "the first");
        first.Kill();
        first.WaitForExit();
        using var next = SingleInstance.Start(folder, () => { });
        That(next != null, "the next one does not start");
    }

    private static void Pictures()
    {
        foreach (var name in new[] { "PassTunnel.ico", "NotConnected.ico" })
        {
            var content = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
            foreach (var width in new[] { 16, 20, 24, 32, 40, 48, 512 })
            {
                var entry = Windows.TrayIcon.PictureFor(content, width);
                var found = content[entry] is 0 ? 256 : content[entry];
                That(found >= width || width == 512, $"{name}: {found} for {width}");
                That(BitConverter.ToInt32(content, entry + 12) + BitConverter.ToInt32(content, entry + 8) <= content.Length, $"{name}: outside of the file");
            }
        }
    }
}
