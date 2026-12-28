using System.Diagnostics;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.Shared;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Updates that nobody has clicked: when they are downloaded, when they begin, and what the user sees of it.
internal static class SilentUpdateChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("silent update: it goes from the daily look to the service without a word", Whole),
        ("silent update: the signed file is read once a day, as without it", ReadsOnce),
        ("silent update: it waits for a good moment, and for two minutes of it", Waits),
        ("silent update: the download stays over a restart, and is not made again", Stays),
        ("silent update: what the user has looked for is installed too, without waiting for the next daily look", AfterCheck),
        ("silent update: what a look has found is still known after a restart", KnownAfterRestart),
        ("silent update: what is not wanted any more is deleted", NotWanted),
        ("silent update: a file that was changed on the disk goes nowhere", Changed),
        ("silent update: a file that somebody has deleted is downloaded again", Gone),
        ("silent update: another genuine version that takes its place at the last moment goes nowhere", OtherChoice),
        ("silent update: the user hears nothing of it, whatever the service says", NeverAsks),
        ("silent update: a bad moment is no failure, and is tried again after ten minutes", BadMoments),
        ("silent update: an app that has closed for nothing waits longer each time", LeftForNothing),
        ("silent update: the app stays when it is turned off or taken back while the service has it", TurnedOffLate),
        ("silent update: what is written about the tries can be anything", OddTries),
        ("silent update: what was taken back is gone after a restart too", TakenBackBefore),
        ("silent update: an app that comes back after it opens no window", NoWindow),
        ("silent update: failures are tried again after 1, 6 and 24 hours, and said after three", Spacing),
        ("silent update: how it ended is known after a restart", AfterRestart),
        ("silent update: the app stays when the user is back", StaysOpen),
        ("silent update: the app stays until the setup waits for nothing else, and what is in its way is not tried for ever", StaysUntilAsked),
        ("silent update: an app that was started meanwhile does not leave", OtherApp),
        ("silent update: a click has the last word", ClickWins),
        ("silent update: a click uses the download that is under way, and does not begin it again", ClickJoins),
        ("silent update: a download that the user has cancelled does not go on by itself", CancelHolds),
        ("silent update: a click on one that the service has already takes it over, and the window comes back", ClickTakesOver),
        ("silent update: the window says that it downloads, and that it is ready", Seen),
        ("silent update: the settings say when it was updated last", LastUpdated),
        ("silent update: a download without an answer is tried again after an hour", NoAnswer)
    ];

    /// The window is closed, and GitHub has something new.
    private static World Closed(params string[] codes)
    {
        var world = UpdateChecks.Offer();
        world.Desktop.IsWindowVisible = false;
        Answers(world, codes.Length == 0 ? ["update_started"] : codes);
        return world;
    }

    private static void Answers(World world, params string[] codes)
    {
        world.Installer.Replies.Clear();
        foreach (var code in codes) world.Installer.Replies.Enqueue(code.Split(' ') is [var name, var detail] ? new(name, detail) : new(code));
    }

    private static void Restart(World world)
    {
        world.Restart();
        world.Desktop.IsWindowVisible = false;
    }

    /// The hash is worked out on another thread, while the folder is held. The clock of the world stands still for it, however slow this computer is, but not for ever:
    /// a check can also hold a download itself.
    internal static void Pass(World world, double seconds)
    {
        var patience = TimeSpan.FromSeconds(2);
        for (var i = 0; i < seconds; i += 5)
        {
            world.Pass(5);
            Wait();
        }
        Thread.Sleep(30);
        world.Loop.Settle();
        Wait();

        void Wait()
        {
            for (var clock = Stopwatch.StartNew(); world.UpdateFolder.IsHeld && patience > TimeSpan.Zero; world.Loop.Settle())
            {
                Thread.Sleep(1);
                if (clock.Elapsed > patience) patience = TimeSpan.Zero;
            }
        }
    }

    private static string Downloads(World world) => string.Join(' ', world.Releases.Downloaded);
    private static int Tried(World world) => world.Installer.Handed.Count;

    private static void Whole()
    {
        var world = Closed();
        Pass(world, 90);
        Same(("6 5", 0), (Downloads(world), Tried(world)), "after the look");
        Same((UpdateStep.None, UpdateState.Available), (world.App.Settings.Step, world.App.Settings.Update), "what the settings say");
        Pass(world, 150);
        Same((1, true), (Tried(world), world.Desktop.HasExited), "after two quiet minutes");
        var (statement, installer, inBackground) = world.Installer.Handed[0];
        That(statement.SequenceEqual(world.Releases.Assets[6]) && installer.SequenceEqual(UpdateChecks.Installer) && inBackground, "what the service got");
        Same((0, 0, false, false), (world.Desktop.Notices.Count, world.Desktop.UpdatesShown, world.Desktop.IsWindowVisible, world.App.HasDialog), "what the user sees");
        // The new version is there.
        (world.Installer.Last, world.Installer.Updated, world.Own) = (new(Newer, 0, Start), new(Newer, 0, Start), Newer);
        Restart(world);
        Pass(world, 600);
        Same((1, 0, false, false), (Tried(world), world.UpdateFolder.Files.Count, world.App.Settings.HasNewVersion, world.App.Settings.HasProblem), "afterwards");
    }

    private static void ReadsOnce()
    {
        // Nobody closes the window, so it stays downloaded.
        var world = UpdateChecks.Offer();
        for (var day = 0; day < 3; day++)
        {
            world.Time.Set(Start.AddSeconds(day * (UpdateChecks.Day + 200)));
            Pass(world, 120);
        }
        Same("6 5 6 6", Downloads(world), "downloads on three days");
        Same(0, Tried(world), "tries");
    }

    private static void Waits()
    {
        foreach (var (what, begin, end) in new (string, Action<World>, Action<World>)[]
        {
            ("the window is open", w => w.Desktop.IsWindowVisible = true, w => w.Desktop.IsWindowVisible = false),
            ("the window is minimized", w => w.Desktop.IsMinimized = true, w => w.Desktop.IsMinimized = false),
            ("a dialog is open", w => w.App.StartAccount(), w => w.App.Dialog = null),
            ("a profile is being added", w => w.Review(), w => w.App.StartAdd()),
            ("somebody else is connected", w => w.Installer.HasConnection = true, w => w.Installer.HasConnection = false),
            ("somebody else has the app open", w => w.Installer.IsOpenElsewhere = true, w => w.Installer.IsOpenElsewhere = false),
            ("this user is connected", w => w.Connect(w.App.Profiles.FirstOrDefault() ?? w.Add()), w => w.Disconnect(w.Find("Work"))),
            ("an installer runs", w => w.Installer.Last = new(new(1, 9, 0), null, Start), w => w.Installer.Last = null)
        })
        {
            var world = Closed();
            begin(world);
            Pass(world, 900);
            Same((0, false), (Tried(world), world.Desktop.HasExited), what);
            end(world);
            Pass(world, 60);
            // An installer that runs is only seen when it is tried, every ten minutes.
            if (what != "an installer runs") Same(0, Tried(world), $"{what}, a minute after its end");
            Pass(world, 660);
            Same(1, Tried(world), $"{what}, later");
        }
        // Each time somebody looks at the window, the two minutes begin again.
        var often = Closed();
        Pass(often, 90);
        for (var i = 0; i < 10; i++)
        {
            often.Desktop.IsWindowVisible = true;
            Pass(often, 10);
            often.Desktop.IsWindowVisible = false;
            Pass(often, 100);
        }
        Same(0, Tried(often), "with a look at the window every 100 seconds");
        // A drop that is made up for: there is no connection, but the user wants one.
        var lost = Closed();
        var profile = lost.Add();
        lost.Desktop.IsWindowVisible = false;
        profile.Connection = new Connection.Reconnecting(null);
        Pass(lost, 600);
        Same(0, Tried(lost), "while the app waits to reconnect");
    }

    private static void Stays()
    {
        var world = UpdateChecks.Offer();
        Answers(world, "update_started");
        Pass(world, 90);
        Same("6 5", Downloads(world), "downloads");
        for (var i = 0; i < 3; i++) Restart(world);
        Pass(world, 60);
        Same(0, Tried(world), "a minute after the start");
        Pass(world, 90);
        Same((1, "6 5", 1), (Tried(world), Downloads(world), world.Releases.Asked), "after the restarts");
    }

    private static void AfterCheck()
    {
        // The daily look is then a day away.
        var world = Closed();
        world.Desktop.IsWindowVisible = true;
        world.App.Settings.CheckNow.Execute(null);
        Pass(world, 900);
        Same(("", 0, 1), (Downloads(world), Tried(world), world.Releases.Asked), "while the window is open");
        world.Desktop.IsWindowVisible = false;
        Pass(world, 90);
        Same("6 5", Downloads(world), "after it was closed");
        Pass(world, 150);
        Same((1, "6 5", 1, true), (Tried(world), Downloads(world), world.Releases.Asked, world.Desktop.HasExited), "after two quiet minutes");

        // A click whose setup gave up, because the app was opened again. As it was on a real PC.
        world = Closed();
        world.Desktop.IsWindowVisible = true;
        world.App.Settings.CheckNow.Execute(null);
        world.Loop.Settle();
        UpdateChecks.Click(world);
        Pass(world, 5);
        Same((1, UpdateStep.Installing), (Tried(world), world.App.Settings.Step), "the click");
        world.Installer.Last = new(Newer, UpdateResult.AppOpen, world.Time.GetUtcNow());
        Restart(world);
        Answers(world, "update_started");
        Pass(world, 8 * 60);
        Same(1, Tried(world), "in the pause after it");
        Pass(world, 6 * 60);
        Same((2, true, true), (Tried(world), world.Installer.Handed[^1].InBackground, world.Desktop.HasExited), "after the pause");

        // Not when it is turned off, nor when this copy cannot install it.
        foreach (var isOff in new[] { true, false })
        {
            world = Closed();
            if (isOff) world.App.Settings.InstallsAutomatically = false;
            else world.Releases.Answer = world.Releases.Answer!.Replace(".update", ".other");
            world.App.Settings.CheckNow.Execute(null);
            Pass(world, 900);
            Same(("", 0, UpdateState.Available), (Downloads(world), Tried(world), world.App.Settings.Update), isOff ? "turned off" : "without a signature");
        }
    }

    private static void KnownAfterRestart()
    {
        // The PC is turned off before the download is done. The small file is not read again, because it is counted.
        foreach (var isDaily in new[] { true, false })
        {
            var world = Closed();
            world.Releases.Assets.Remove(5);
            if (!isDaily) world.App.Settings.CheckNow.Execute(null);
            Pass(world, 90);
            Same("6 5", Downloads(world), "before");
            world.Releases.Assets[5] = UpdateChecks.Installer;
            Restart(world);
            Pass(world, 50);
            Same("6 5", Downloads(world), "right after the start, when there may be no network yet");
            Pass(world, 190);
            Same(("6 5 5", 1, 1), (Downloads(world), Tried(world), world.Releases.Asked), isDaily ? "after a daily look" : "after one of the user");
        }
        // Whoever changes the file gets nothing installed that is not ours.
        foreach (var (what, from, to) in new[] { ("no numbers", "\"Installer\":5", "\"Installer\":-5"), ("another file", "\"Statement\":6", "\"Statement\":5"), ("another version", "v9.8.7", "v9.8.8") })
        {
            var world = Closed();
            world.Desktop.IsWindowVisible = true;
            world.App.Settings.CheckNow.Execute(null);
            world.Loop.Settle();
            var text = Encoding.UTF8.GetString(world.Files.Read("updates.json")!);
            That(text.Contains(from), $"{what}: {text}");
            world.Files.Write("updates.json", Encoding.UTF8.GetBytes(text.Replace(from, to)));
            Restart(world);
            Pass(world, 900);
            Same((0, 1), (Tried(world), world.Releases.Asked), what);
        }
    }

    private static void TakenBack(World world, string answer)
    {
        foreach (var one in new[] { answer, null })
        {
            world.Releases.Answer = one;
            world.App.Settings.CheckNow.Execute(null);
            world.Loop.Settle();
        }
        Same(UpdateState.Failed, world.App.Settings.Update, "the second look");
    }

    private static void NotWanted()
    {
        foreach (var (what, change) in new (string, Action<World>)[]
        {
            ("turned off", w => w.App.Settings.InstallsAutomatically = false), ("looking turned off", w => w.App.Settings.CheckForUpdates = false),
            ("taken back", w => { w.Releases.Answer = "[]"; w.App.Settings.CheckNow.Execute(null); }),
            ("without its signature", w => { w.Releases.Answer = w.Releases.Answer!.Replace(".update", ".other"); w.App.Settings.CheckNow.Execute(null); }),
            ("taken back, and then no answer", w => TakenBack(w, "[]")),
            ("without its signature, and then no answer", w => TakenBack(w, w.Releases.Answer!.Replace(".update", ".other")))
        })
        {
            foreach (var isLate in new[] { false, true })
            {
                var world = Closed();
                if (!isLate) world.Releases.Holds = new();
                Pass(world, 90);
                change(world);
                Pass(world, 600);
                Same((0, 0, false), (Tried(world), world.UpdateFolder.Files.Count, world.UpdateFolder.IsHeld), $"{what}, {(isLate ? "after" : "during")} the download");
                Restart(world);
                Pass(world, 600);
                Same(0, Tried(world), $"{what}, after a restart");
            }
        }
        var beta = UpdateChecks.OfferBeta();
        beta.Desktop.IsWindowVisible = false;
        beta.App.Settings.GetsBetas = true;
        Pass(beta, 90);
        Same(2, beta.UpdateFolder.Files.Count, "a beta that is wanted");
        beta.App.Settings.GetsBetas = false;
        Pass(beta, 5);
        Same((0, 0), (beta.UpdateFolder.Files.Count, Tried(beta)), "a beta that is not wanted any more");
        // A newer one takes its place.
        var next = Closed();
        next.Desktop.IsWindowVisible = true;
        Pass(next, 90);
        next.Releases.Answer = UpdateChecks.Answer("v9.8.8");
        next.Releases.Assets[6] = UpdateChecks.Signed("9.8.8", UpdateChecks.Installer);
        next.Time.Set(Start.AddSeconds(UpdateChecks.Day + 200));
        Pass(next, 90);
        next.Desktop.IsWindowVisible = false;
        Pass(next, 200);
        That(Tried(next) == 1 && next.Installer.Handed[0].Statement.SequenceEqual(next.Releases.Assets[6]), "the newer one is not the one that is installed");
    }

    private static void Changed()
    {
        foreach (var name in new[] { UpdateFolder.Installer, UpdateFolder.Statement })
        {
            var world = Closed();
            Pass(world, 90);
            // A signature can end in an A already.
            var file = world.UpdateFolder.Files[name];
            world.UpdateFolder.Files[name] = [.. file[..^2], (byte)(file[^2] == 'A' ? 'B' : 'A'), 10];
            if (name == UpdateFolder.Installer)
            {
                Pass(world, 200);
                Same((0, 0), (Tried(world), world.UpdateFolder.Files.Count), name);
                continue;
            }
            // A start does not take it for an update, and it is downloaded anew.
            Restart(world);
            Same(0, world.UpdateFolder.Files.Count, $"{name}: after the start");
            Pass(world, 200);
            Same((1, "6 5 5"), (Tried(world), Downloads(world)), name);
            That(world.Installer.Handed[0].Statement.SequenceEqual(world.Releases.Assets[6]), $"{name}: what the service got");
        }
    }

    private static void Gone()
    {
        foreach (var name in new[] { UpdateFolder.Installer, UpdateFolder.Statement })
        {
            var world = Closed();
            Pass(world, 90);
            world.UpdateFolder.Files.Remove(name);
            Pass(world, 200);
            Same((0, "6 5"), (Tried(world), Downloads(world)), name);
            Pass(world, 70 * 60);
            Same((1, "6 5 5"), (Tried(world), Downloads(world)), $"{name}: later");
        }
    }

    private static void OtherChoice()
    {
        var world = Closed();
        Pass(world, 90);
        // After the installer was looked at.
        world.UpdateFolder.OnRead = name =>
        {
            if (name == UpdateFolder.Installer) world.UpdateFolder.Files[UpdateFolder.Statement] = UpdateChecks.Signed("9.8.8", UpdateChecks.Installer);
        };
        Pass(world, 200);
        Same((0, false, 0), (Tried(world), world.Desktop.HasExited, world.UpdateFolder.Files.Count), "what the service got");
    }

    private static void NeverAsks()
    {
        foreach (var code in new[] { "in_use", "app_open", "update_later", "update_failed 1", "not_a_member", "bad_request", "update_not_genuine", "update_not_newer", "restricted_client", "anything" })
        {
            var world = Closed(code);
            Pass(world, 300);
            Same((1, false, 0), (Tried(world), world.Desktop.HasExited, world.Desktop.Notices.Count), code);
            That(!world.App.Settings.HasProblem && !world.App.Settings.ShowsCannotUpdate, $"{code}: the user hears of it");
        }
        var none = Closed();
        none.Installer.Replies.Clear();
        none.Installer.Replies.Enqueue(null);
        Pass(none, 300);
        Same((0, false), (Tried(none), none.Desktop.HasExited), "without a service");
    }

    private static void BadMoments()
    {
        foreach (var code in new[] { "in_use", "already_connected", "app_open", "update_later", "update_in_progress", "service_stopping", "updating", "update_failed 27", "update_failed 28", "update_failed 25" })
        {
            var world = Closed(code);
            Pass(world, 240);
            Same(1, Tried(world), code);
            Pass(world, 300);
            Same(1, Tried(world), $"{code}, soon after");
            Pass(world, 60 * 60);
            That(Tried(world) is >= 5 and <= 6, $"{code}: {Tried(world)} tries in an hour");
            That(!world.App.Settings.ShowsCannotUpdate, $"{code}: counted as a failure");
        }
    }

    private static void LeftForNothing()
    {
        foreach (var code in new[] { 25, 27, 28, 30 })
        {
            var world = Closed();
            Pass(world, 240);
            var tries = 1;
            // A real failure has its own pauses, and closes the app as well.
            foreach (var minutes in code == 30 ? [60, 6 * 60, 24 * 60] : new[] { 10, 60, 6 * 60 })
            {
                Same((tries, true), (Tried(world), world.Desktop.HasExited), $"{code}: before {minutes} minutes");
                world.Installer.Last = new(Newer, code, Start);
                Restart(world);
                Pass(world, 200);
                world.Time.Set(world.Time.GetUtcNow().AddMinutes(minutes - 6));
                Pass(world, 90);
                Same(tries, Tried(world), $"{code}: too early for {minutes} minutes");
                Pass(world, 400);
                tries++;
            }
            Same(code == 30, world.App.Settings.ShowsCannotUpdate, $"{code}: counted as a failure");
            // The fourth time is the last one.
            world.Installer.Last = new(Newer, code, Start);
            Restart(world);
            world.Time.Set(world.Time.GetUtcNow().AddDays(9));
            Pass(world, 400);
            Same((4, false, true), (Tried(world), world.Desktop.HasExited, world.App.Settings.ShowsCannotUpdate), $"{code}: nine days later");
            // A click starts anew.
            Answers(world, "update_started");
            world.App.Settings.Install.Execute(null);
            Pass(world, 20);
            Same((5, false), (Tried(world), world.App.Settings.ShowsCannotUpdate), $"{code}: after a click");
        }
    }

    private static void TurnedOffLate()
    {
        foreach (var (what, change) in new (string, Action<World>)[]
        {
            ("turned off", w => w.App.Settings.InstallsAutomatically = false), ("looking turned off", w => w.App.Settings.CheckForUpdates = false),
            ("taken back", w => { w.Releases.Answer = "[]"; w.App.Settings.CheckNow.Execute(null); }),
            ("without its signature", w => { w.Releases.Answer = w.Releases.Answer!.Replace(".update", ".other"); w.App.Settings.CheckNow.Execute(null); }),
            ("taken back, and then no answer", w => TakenBack(w, "[]")),
            ("without its signature, and then no answer", w => TakenBack(w, w.Releases.Answer!.Replace(".update", ".other")))
        })
        {
            var world = Closed();
            world.Installer.Works = new();
            Pass(world, 240);
            change(world);
            world.Installer.Works.SetResult();
            Pass(world, 60);
            Same((1, false), (Tried(world), world.Desktop.HasExited), what);
            // The setup has waited for nothing.
            world.Installer.Last = new(Newer, 28, Start);
            Pass(world, 1200);
            Same((1, false, 0), (Tried(world), world.Desktop.HasExited, world.UpdateFolder.Files.Count), $"{what}, afterwards");
        }
        var beta = UpdateChecks.OfferBeta();
        Answers(beta, "update_started");
        beta.Desktop.IsWindowVisible = false;
        beta.App.Settings.GetsBetas = true;
        beta.Installer.Works = new();
        Pass(beta, 300);
        Same(1, Tried(beta), "a beta that is wanted");
        beta.App.Settings.GetsBetas = false;
        beta.Installer.Works.SetResult();
        Pass(beta, 60);
        That(!beta.Desktop.HasExited, "it leaves for a beta that is not wanted any more");
    }

    private static void OddTries()
    {
        foreach (var text in new[]
        {
            "null", "{}", """{"IsRunning":true}""", """{"Version":null,"IsRunning":true}""", """{"Version":"x","IsRunning":true}""", """{"Version":"9.8.7","Failures":-7,"Leaves":-7}""",
            """{"Version":"9.8.7","Failures":2147483647,"Leaves":3}""", "{"
        })
        {
            var world = Closed("update_failed 30", "update_started");
            world.Files.Write("attempts.json", System.Text.Encoding.UTF8.GetBytes(text));
            Restart(world);
            Pass(world, 240);
            Same(1, Tried(world), text);
            world.Time.Set(world.Time.GetUtcNow().AddHours(25));
            Pass(world, 400);
            Same((2, true), (Tried(world), world.Desktop.HasExited), $"{text}, after a failure");
        }
    }

    private static void TakenBackBefore()
    {
        var world = UpdateChecks.Offer();
        Answers(world, "update_started");
        Pass(world, 90);
        var files = world.UpdateFolder.Files.ToList();
        world.Releases.Answer = "[]";
        world.App.Settings.CheckNow.Execute(null);
        world.Loop.Settle();
        // The app ended before it could delete it.
        Restart(world);
        foreach (var (name, content) in files) world.UpdateFolder.Files[name] = content;
        Restart(world);
        Pass(world, 400);
        Same((0, 0), (Tried(world), world.UpdateFolder.Files.Count), "tries and files");
    }

    private static void NoWindow()
    {
        string[] after = ["--after-update", "--background"], windows = ["--background"];
        Same((false, false, true), (Program.OpensWindow(after, true, false), Program.OpensWindow(after, false, false), Program.OpensWindow(after, false, true)), "after an update");
        Same((false, true, true), (Program.OpensWindow(windows, true, false), Program.OpensWindow(windows, false, false), Program.OpensWindow([], true, false)), "otherwise");
    }

    private static void Spacing()
    {
        var world = Closed("update_failed 30");
        // No other look comes in between: the clock is set, and the look counts as made.
        Pass(world, 240);
        Same(1, Tried(world), "the first");
        foreach (var (hours, tries, isSaid) in new[] { (0.9, 1, false), (0.2, 2, false), (5.8, 2, false), (0.4, 3, true), (23.5, 3, true), (0.8, 4, true) })
        {
            world.Time.Set(world.Time.GetUtcNow().AddHours(hours));
            Restart(world);
            Pass(world, 200);
            Same((tries, isSaid), (Tried(world), world.App.Settings.ShowsCannotUpdate), $"{hours} hours later");
        }
        That(world.Desktop.Notices.Count == 0 && !world.App.Settings.HasProblem, "it is said loudly");
        // The clock was wrong and is set back.
        world.Time.Set(Start.AddYears(-1));
        Restart(world);
        Pass(world, 200);
        Same(5, Tried(world), "after the clock was set back");
        // Another version begins anew.
        world.Releases.Answer = UpdateChecks.Answer("v9.8.8");
        world.Releases.Assets[6] = UpdateChecks.Signed("9.8.8", UpdateChecks.Installer);
        world.Time.Set(world.Time.GetUtcNow().AddDays(2));
        Pass(world, 400);
        Same((6, false), (Tried(world), world.App.Settings.ShowsCannotUpdate), "another version");
    }

    private static void AfterRestart()
    {
        foreach (var (code, pause) in new[] { (27, 10), (28, 10), (25, 10), (30, 60), (1, 60) })
        {
            var world = Closed();
            Pass(world, 240);
            That(world.Desktop.HasExited, "the app stays");
            world.Installer.Last = new(Newer, code, Start);
            Restart(world);
            That(!world.App.Settings.HasProblem, "a silent one is said");
            Pass(world, (pause - 2) * 60);
            Same(1, Tried(world), $"after {code}, too early");
            Pass(world, 6 * 60);
            Same(2, Tried(world), $"after {code}");
        }
    }

    private static void StaysOpen()
    {
        var world = Closed();
        world.Installer.Works = new();
        Pass(world, 240);
        Same(1, Tried(world), "tries");
        // While the service takes it.
        world.Desktop.IsWindowVisible = true;
        world.Installer.Works.SetResult();
        Pass(world, 30);
        That(!world.Desktop.HasExited, "the window is closed that the user has just opened");
        world.Installer.Last = new(Newer, 28, Start);
        world.Desktop.IsWindowVisible = false;
        Pass(world, 30);
        That(!world.Desktop.HasExited && !world.App.Settings.HasProblem, "it leaves although the setup has given up");
        world.Installer.Works = null;
        Pass(world, 720);
        Same((2, true), (Tried(world), world.Desktop.HasExited), "later");
    }

    private static void StaysUntilAsked()
    {
        foreach (var code in new[] { 25, 27, 30, 28 })
        {
            var world = Closed();
            world.Installer.WaitsForApp = false;
            Pass(world, 400);
            Same((1, false), (Tried(world), world.Desktop.HasExited), $"{code}: while the setup is at work");
            var tries = 1;
            // The setup has worked for nothing, although nobody has missed the app. With 28 the user had the window open, and that says nothing about the next time.
            foreach (var minutes in code switch { 28 => [10, 10, 10, 10, 10], 30 => new[] { 60, 6 * 60, 24 * 60 }, _ => [10, 60, 6 * 60] })
            {
                world.Installer.Last = new(Newer, code, Start);
                Pass(world, 10);
                world.Time.Set(world.Time.GetUtcNow().AddMinutes(minutes - 4));
                Pass(world, 200);
                Same(tries, Tried(world), $"{code}: too early for {minutes} minutes");
                Pass(world, 400);
                Same((++tries, false), (Tried(world), world.Desktop.HasExited), $"{code}: after {minutes} minutes");
            }
            world.Installer.Last = new(Newer, code, Start);
            Pass(world, 10);
            Same(code != 28, world.App.Settings.ShowsCannotUpdate, $"{code}: whether it has given up");
        }
        var good = Closed();
        good.Installer.WaitsForApp = false;
        Pass(good, 400);
        good.Installer.WaitsForApp = true;
        Pass(good, 10);
        That(good.Desktop.HasExited, "the setup waits for it");
    }

    private static void OtherApp()
    {
        var world = Closed();
        Pass(world, 240);
        // The user has started it again, and the setup still waits.
        Restart(world);
        Pass(world, 60);
        That(!world.Desktop.HasExited, "it leaves, and nobody opens it again");
    }

    private static void ClickWins()
    {
        // What is there already is used.
        var world = UpdateChecks.Offer();
        world.Installer.WaitsForApp = false;
        Pass(world, 90);
        var steps = new List<UpdateStep>();
        world.App.Settings.PropertyChanged += (_, _) => { if (steps.LastOrDefault() != world.App.Settings.Step) steps.Add(world.App.Settings.Step); };
        world.App.Settings.Install.Execute(null);
        Pass(world, 5);
        Same((1, "6 5", false), (Tried(world), Downloads(world), world.Installer.Handed[0].InBackground), "a click after the download");
        Same("Starting Installing", string.Join(' ', steps), "what it says meanwhile");
        // The window stays until there is nothing else to wait for, and then another one is in its place.
        Pass(world, 120);
        Same((false, true, 0), (world.Desktop.HasExited, world.Desktop.IsWindowVisible, world.Desktop.UpdatesShown), "while the setup is at work");
        world.Installer.WaitsForApp = true;
        Pass(world, 5);
        Same((true, true), (world.Desktop.HasExited, world.Desktop.ShowsUpdate), "when it waits for the app");
        // And stays when the user says no to the connection.
        world = UpdateChecks.Offer();
        Pass(world, 90);
        Answers(world, "update_later");
        world.App.Settings.Install.Execute(null);
        Pass(world, 5);
        Same((UpdateProblem.Later, 2, true), (world.App.Settings.Problem, world.UpdateFolder.Files.Count, world.App.Settings.IsReady), "a click that ends without an update");
    }

    private static void ClickJoins()
    {
        var world = UpdateChecks.Offer();
        world.Installer.WaitsForApp = false;
        world.Releases.Holds = new();
        Pass(world, 90);
        That(world.UpdateFolder.IsHeld && world.App.Settings.IsFetching, "nothing is being downloaded");
        UpdateChecks.Click(world);
        Pass(world, 5);
        Same((UpdateStep.Downloading, true, 0), (world.App.Settings.Step, world.App.Settings.Downloaded > 0.4, Tried(world)), "while it downloads");
        world.Releases.Holds.SetResult(true);
        Pass(world, 5);
        Same((1, "6 5", UpdateStep.Installing, false), (Tried(world), Downloads(world), world.App.Settings.Step, world.Installer.Handed[0].InBackground), "afterwards");
        // It ends in the middle. Then the click downloads it itself.
        world = UpdateChecks.Offer();
        world.Releases.Holds = new();
        Pass(world, 90);
        UpdateChecks.Click(world);
        var held = world.Releases.Holds;
        world.Releases.Holds = null;
        held.SetResult(false);
        Pass(world, 5);
        Same((1, "6 5 5"), (Tried(world), Downloads(world)), "after a download that was cut");
    }

    private static void CancelHolds()
    {
        var world = UpdateChecks.Offer();
        world.Releases.Holds = new();
        Pass(world, 90);
        UpdateChecks.Click(world);
        world.App.Settings.CancelInstall.Execute(null);
        world.Releases.Holds = null;
        Pass(world, 50 * 60);
        Same(("6 5", UpdateStep.None, false, true, 0), (Downloads(world), world.App.Settings.Step, world.App.Settings.IsFetching, world.App.Settings.OffersInstall, Tried(world)), "in the next hour");
        Pass(world, 20 * 60);
        Same(("6 5 5", true), (Downloads(world), world.App.Settings.IsReady), "after an hour");
    }

    private static void ClickTakesOver()
    {
        // The user opens the window and clicks, before or after the service has said that it runs. Whether GitHub answers then changes nothing.
        foreach (var isEarly in new[] { true, false })
        foreach (var answers in new[] { true, false })
        {
            World Begun()
            {
                var world = Closed();
                world.Installer.WaitsForApp = false;
                if (isEarly) world.Installer.Works = new();
                Pass(world, 240);
                Same(1, Tried(world), "tries");
                world.Desktop.IsWindowVisible = true;
                if (!answers) world.Releases.Answer = null;
                UpdateChecks.Click(world);
                if (isEarly) Same(UpdateStep.Starting, world.App.Settings.Step, "while the service has not answered");
                world.Installer.Works?.SetResult();
                Pass(world, 5);
                Same((1, UpdateStep.Installing, null), (Tried(world), world.App.Settings.Step, world.App.Settings.Problem), $"early {isEarly}: after the click");
                return world;
            }
            var good = Begun();
            good.Installer.WaitsForApp = true;
            Pass(good, 5);
            Same((true, true), (good.Desktop.HasExited, good.Desktop.ShowsUpdate), $"early {isEarly}: when the setup waits for the app");
            // This one is the user's by now, so the next app says it.
            good.Installer.Last = new(Newer, 27, Start);
            good.Restart();
            Same(UpdateProblem.Failed, good.App.Settings.Problem, $"early {isEarly}: after a failure");
            var bad = Begun();
            bad.Installer.Last = new(Newer, 27, Start);
            Pass(bad, 5);
            Same((UpdateStep.None, UpdateProblem.Failed, false), (bad.App.Settings.Step, bad.App.Settings.Problem, bad.Desktop.HasExited), $"early {isEarly}: when it gives up before that");
        }
    }

    private static void Seen()
    {
        var world = UpdateChecks.Offer();
        var settings = world.App.Settings;
        That(!settings.ShowsUpdate, "there is something to see before the look");
        world.Releases.Holds = new();
        Pass(world, 90);
        Same((string.Format(Texts.UpdateDownloading, Newer), true, true, true, false), (settings.UpdateLine, settings.ShowsUpdate, settings.ShowsProgress, settings.OffersInstall, settings.IsDownloading), "while it downloads");
        world.Releases.Holds.SetResult(true);
        Pass(world, 5);
        Same((string.Format(Texts.UpdateReady, Newer), true, false, true), (settings.UpdateLine, settings.ShowsUpdate, settings.ShowsProgress, settings.OffersInstall), "when it is there");
        world.Restart();
        Same(string.Format(Texts.UpdateReady, Newer), world.App.Settings.UpdateLine, "after a restart");
        // Not wanted any more, so it is deleted, and only offered.
        world.App.Settings.InstallsAutomatically = false;
        Pass(world, 5);
        Same((world.App.Settings.NewVersionText, true, 0), (world.App.Settings.UpdateLine, world.App.Settings.OffersInstall, world.UpdateFolder.Files.Count), "after it was turned off");
    }

    private static void LastUpdated()
    {
        var world = new World();
        That(!world.App.Settings.WasUpdated, "it was updated already");
        world.Installer.Updated = new(new ReleaseVersion(1, 8, 0), 0, Start);
        world.Restart();
        That(world.App.Settings.LastUpdatedText is { } text && text.Contains("1.8.0") && text.Contains("2026"), "what it says");
        Same(new LastUpdate(Newer, 0, Start), LastUpdate.ReadDone($"9.8.7 {Start.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}"), "what the setup writes");
        foreach (var other in new[] { null, "", "9.8.7", "9.8.7 0 2026-12-23T10:00:00Z", "x 2026-12-23T10:00:00Z" }) Same(null, LastUpdate.ReadDone(other), $"\"{other}\"");
    }

    private static void NoAnswer()
    {
        foreach (var isDaily in new[] { true, false })
        {
            var world = Closed();
            world.Releases.Assets.Remove(5);
            if (!isDaily) world.App.Settings.CheckNow.Execute(null);
            Pass(world, 50 * 60);
            Same("6 5", Downloads(world), "in the first hour");
            world.Releases.Assets[5] = UpdateChecks.Installer;
            Pass(world, 20 * 60);
            Same(("6 5 5", 1), (Downloads(world), Tried(world)), "after an hour");
        }
        // A click before that does not count again either.
        var clicked = Closed();
        clicked.Releases.Assets.Remove(5);
        Pass(clicked, 120);
        clicked.Releases.Assets[5] = UpdateChecks.Installer;
        UpdateChecks.Click(clicked);
        Pass(clicked, 5);
        Same(("6 5 5", 1), (Downloads(clicked), Tried(clicked)), "a click after a download that failed");
        // Not even the small file: once by the daily look, and once for the download.
        var without = Closed();
        without.Releases.Assets.Remove(6);
        Pass(without, 50 * 60);
        Same("6 6", Downloads(without), "without the small file");
        without.Releases.Assets[6] = UpdateChecks.Signed(Newer.ToString(), UpdateChecks.Installer);
        Pass(without, 20 * 60);
        Same(("6 6 6 5", 1), (Downloads(without), Tried(without)), "without the small file, after an hour");
    }
}
