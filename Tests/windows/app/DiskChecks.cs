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
        ("whoever only reads keeps nobody from writing", ReadAndWrite),
        ("many at the same moment: each code is given out once, and nothing of the others is lost", SameMoment),
        ("whoever does not get the files says so", FilesKept),
        ("the waits for somebody who does not let go of the files do not add up", WaitsOnce),
        ("one app at a time, and the second shows the first", OneInstance),
        ("an app hears what the command line does", Hears),
        ("a second start is never lost, however many there are", ManyStarts),
        ("the app starts when somebody else has the name of its pipe", NameTaken),
        ("the app can start again after a crash", AfterCrash),
        ("the notification area gets the picture of its size", Pictures)
    ];

    private static string NewFolder() => Directory.CreateDirectory(Path.Combine(Folder, Guid.NewGuid().ToString("N"))).FullName;

    /// This program again, in a process of its own.
    internal static Process Again(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardInput = true };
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

    /// The command line reads the profiles while the app saves one.
    private static void ReadAndWrite()
    {
        var folder = NewFolder();
        var files = new DiskFiles(folder);
        files.Write(Name, new byte[Length]);
        using var stop = new CancellationTokenSource();
        var reading = Task.Run(() =>
        {
            var count = 0;
            for (var other = new DiskFiles(folder); !stop.IsCancellationRequested; count++, Thread.Sleep(1))
                That(other.Read(Name) is { Length: Length } content && content.All(letter => letter == content[0]), "half a file was read");
            return count;
        });
        for (var i = 1; i <= 100; i++) files.Write(Name, Enumerable.Repeat((byte)i, Length).ToArray());
        stop.Cancel();
        That(reading.GetAwaiter().GetResult() > 0, "nothing was read");
    }

    /// The app and commands, each with files of its own, as in processes of their own.
    private static void SameMoment()
    {
        const int others = 6, codes = 12;
        var folder = NewFolder();
        var time = new FakeTime(() => new Loop(), Start);
        // Of a profile that is gone there is no log.
        new DiskFiles(folder).Write("profiles/work.json", "{}"u8);
        var given = new int[codes];
        var problems = new List<Exception>();
        using var start = new Barrier(others);
        var threads = Enumerable.Range(0, others).Select(number => new Thread(() =>
        {
            try
            {
                var files = new DiskFiles(folder);
                var (used, log) = (new UsedCodes(files, new FakeProtector(), time), new ActivityLog(files, time));
                start.SignalAndWait();
                for (var i = 0; i < codes; i++)
                {
                    // An hour apart, as nobody has them so soon after each other.
                    if (used.Add("secret", new("123456", "654321", Start.ToUnixTimeSeconds() + i * 30, 30))) Interlocked.Increment(ref given[i]);
                    log.Add("work", Live.ActivityEvent.Reconnecting(number * codes + i, 1000));
                }
                new SessionRecord($"profile{number}", $"session{number}", Start).Save(files, isUp: true);
            }
            catch (Exception e) { lock (problems) problems.Add(e); }
        })).ToList();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        if (problems.Count > 0) throw problems[0];
        That(given.All(times => times == 1), $"each code went out so often: {string.Join(' ', given)}");
        var all = new DiskFiles(folder);
        Same(others * codes, new ActivityLog(all, time).Load("work").Select(what => what.Attempt).Distinct().Count(), "events in the log");
        Same(string.Join(' ', Enumerable.Range(0, others).Select(number => $"profile{number}")), string.Join(' ', SessionRecord.Load(all).Select(record => record.Profile).Order()), "records");
    }

    private static void FilesKept()
    {
        var folder = NewFolder();
        var used = new UsedCodes(new DiskFiles(folder), new FakeProtector(), new FakeTime(() => new Loop(), Start));
        using (new DiskFiles(folder).Alone())
        {
            try
            {
                used.Add("secret", new("123456", "654321", Start.ToUnixTimeSeconds(), 30));
                throw new CheckFailed("a code is given out that nobody could write down");
            }
            catch (IOException) { }
        }
        That(used.Add("secret", new("123456", "654321", Start.ToUnixTimeSeconds(), 30)), "it is kept for ever");
    }

    private static void WaitsOnce()
    {
        var folder = NewFolder();
        var files = new DiskFiles(folder, patience: TimeSpan.FromSeconds(1));
        long Wait()
        {
            var clock = Stopwatch.StartNew();
            try { files.Alone().Dispose(); }
            catch (IOException) { return clock.ElapsedMilliseconds; }
            return -1;
        }
        using (new DiskFiles(folder).Alone())
        {
            That(Wait() >= 900, "it does not wait for somebody who is just writing");
            // One connect takes them six times or more.
            var clock = Stopwatch.StartNew();
            for (var i = 0; i < 6; i++) That(Wait() is >= 0 and < 900, "each of them waits as long as the first");
            That(clock.ElapsedMilliseconds < 3000, $"six more take {clock.ElapsedMilliseconds} ms");
        }
        Same(-1L, Wait(), "when they are free again");
        using (new DiskFiles(folder).Alone()) That(Wait() >= 900, "it has not forgotten the one before");
    }

    private static void Hears()
    {
        var folder = NewFolder();
        var heard = new System.Collections.Concurrent.BlockingCollection<CommandNews>();
        That(!SingleInstance.IsRunning(folder), "one runs already");
        // Nobody is there, and nobody waits for that.
        var clock = Stopwatch.StartNew();
        SingleInstance.Tell(folder, new());
        That(clock.ElapsedMilliseconds < 1000, "it waits for an app that is not there");
        var shows = 0;
        using (SingleInstance.Start(folder, () => shows++, onCommand: heard.Add))
        {
            That(SingleInstance.IsRunning(folder), "it does not run");
            foreach (var news in new CommandNews[] { new(), new(IsEnd: true), new(IsEnd: true, "work"), new(IsEnd: true, "work", new string('a', 32)),
                new(IsEnd: true, "", string.Join(' ', Enumerable.Range(0, 9).Select(number => new string($"{number}"[0], 32))), Start), new() })
            {
                SingleInstance.Tell(folder, news);
                That(heard.TryTake(out var what, 5000), $"nothing was heard of {news}");
                Same(news, what, "what was heard");
            }
            Same(0, shows, "windows shown");
            // The look whether one runs has the file for a moment, and must not keep an app from starting.
            for (var i = 0; i < 50; i++) That(SingleInstance.IsRunning(folder), "it does not run");
        }
        That(!SingleInstance.IsRunning(folder), "it still runs");
        using var stop = new CancellationTokenSource();
        var looking = Task.Run(() => { while (!stop.IsCancellationRequested) { SingleInstance.IsRunning(folder); Thread.Sleep(5); } });
        for (var i = 0; i < 20; i++)
            using (var next = SingleInstance.Start(folder, () => { }))
                That(next != null, "a look has kept the app from starting");
        stop.Cancel();
        looking.Wait();
        foreach (var isInBackground in new[] { false, true })
        {
            var running = new FileStream(Path.Combine(folder, "running"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var later = Task.Delay(700).ContinueWith(_ => running.Dispose());
            using var next = SingleInstance.Start(folder, () => { }, isInBackground: isInBackground);
            That(next != null, "a look on a slow computer has kept the app from starting");
            later.Wait();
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
        // `passtunnel update` tells it to end, and does not show its window.
        var (own, shows, ends) = (NewFolder(), 0, 0);
        SingleInstance.LeaveForUpdate(own);
        using (SingleInstance.Start(own, () => Interlocked.Increment(ref shows), () => Interlocked.Increment(ref ends)))
        {
            SingleInstance.LeaveForUpdate(own);
            That(SpinWait.SpinUntil(() => ends == 1, 5000) && shows == 0, "it does not hear that it has to end");
            // One without a window, as after an update, shows none of the first one either.
            That(SingleInstance.Start(own, () => { }, isInBackground: true) == null, "two at a time");
            SingleInstance.LeaveForUpdate(own);
            That(SpinWait.SpinUntil(() => ends == 2, 5000) && shows == 0, "one in the background shows the window");
        }
        using var other = SingleInstance.Start(NewFolder(), () => { });
        using var another = SingleInstance.Start(NewFolder(), () => { });
        That(other != null && another != null, "another user cannot start it");
    }

    private static void ManyStarts()
    {
        var folder = NewFolder();
        var shown = 0;
        using var first = SingleInstance.Start(folder, () => Interlocked.Increment(ref shown));
        for (var i = 0; i < 40; i++) That(SingleInstance.Start(folder, () => { }) == null, "two at a time");
        That(SpinWait.SpinUntil(() => shown == 40, 5000), $"{shown} of 40 were heard");
    }

    /// For `NameTaken`.
    public static int TakeName(string folder)
    {
        using var pipe = new System.IO.Pipes.NamedPipeServerStream(SingleInstance.PipeOf(folder), System.IO.Pipes.PipeDirection.In, 1);
        Console.WriteLine("taken");
        Console.ReadLine();
        return 0;
    }

    private static void NameTaken()
    {
        var folder = NewFolder();
        using var other = Again("name", folder);
        Same("taken", other.StandardOutput.ReadLine(), "the name");
        using var shown = new ManualResetEventSlim();
        using var first = SingleInstance.Start(folder, shown.Set);
        That(first != null, "it does not start");
        var clock = Stopwatch.StartNew();
        That(SingleInstance.Start(folder, () => { }) == null, "two at a time");
        That(clock.Elapsed.TotalSeconds < 5, $"the second waits {clock.Elapsed.TotalSeconds:0} s");
        // Elsewhere .NET takes the name away from the other one.
        That(!OperatingSystem.IsWindows() || !shown.IsSet, "the other one was asked, and the first heard it");
        other.Kill();
        other.WaitForExit();
        for (var i = 0; i < 10 && !shown.IsSet; i++)
        {
            SingleInstance.Start(folder, () => { });
            shown.Wait(300);
        }
        That(shown.IsSet, "it does not take the name when it is free");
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
