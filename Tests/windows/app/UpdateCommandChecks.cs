using System.Text.Json.Nodes;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// `passtunnel update`, with the exit codes and the JSON of docs/CLI-JSON.md.
internal static class UpdateCommandChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("command line: update --check only looks", Looks),
        ("command line: update --check says how the last one ended", LastEnd),
        ("command line: update installs as the button does", Installs),
        ("command line: update without a signature, or with a wrong file, starts nothing", Refuses),
        ("command line: update says what is missing before it downloads", NotHere),
        ("command line: update asks before it ends a connection, and --yes answers", Asks),
        ("command line: update asks about a connection that came up meanwhile", AsksAgain),
        ("command line: update ends the connection that was there, and no later one", OneYes),
        ("command line: update installs no beta when betas are turned off meanwhile", BetasOff),
        ("command line: update says why it cannot be, without a question and without a download", SaysWhy),
        ("command line: update gives it to the service, and tells the app to end", ByService),
        ("command line: update can be interrupted", Interrupted),
        ("command line: update takes no other words", Words)
    ];

    internal sealed record Said(int Exit, string Output, string Errors, List<string> Questions)
    {
        public JsonObject Json => JsonNode.Parse(Output)!.AsObject();
    }

    internal static Said Run(World world, string words, bool? says = null, CancellationToken cancel = default, Func<bool>? withBetas = null, Action? whileAsked = null)
    {
        // There is no window, so nothing takes turns.
        SynchronizationContext.SetSynchronizationContext(null);
        var (output, errors, questions) = (new StringWriter(), new StringWriter(), new List<string>());
        var updater = world.Updater;
        var exit = UpdateCommand.Run([.. $"update {words}".Split(' ', StringSplitOptions.RemoveEmptyEntries)], updater, withBetas ?? (() => updater.Own.IsBeta), world.Service, world.Time, output, errors, question =>
        {
            questions.Add(question);
            whileAsked?.Invoke();
            return says;
        }, () => world.Installer.Closed++, cancel).GetAwaiter().GetResult();
        if (words.Contains("--json")) That(output.ToString().Trim().Split('\n').Length == 1, $"not one line of JSON: {output}{errors}");
        return new(exit, output.ToString(), errors.ToString(), questions);
    }

    private static void Error(Said said, int exit, string code)
    {
        Same(exit, said.Exit, "exit");
        Same(code, (string?)said.Json["error"]?["code"], "error");
        That(((string)said.Json["error"]!["message"]!).Length > 10, "no message");
    }

    private static World Connected(World world)
    {
        world.Service.Status = FakeService.Connected;
        return world;
    }

    private static void Looks()
    {
        var world = UpdateChecks.Offer();
        var said = Run(world, "--check --json");
        Same((8, """{"ends_connections":false,"new_version":"9.8.7","status":"available","version":"1.8.0"}"""), (said.Exit, said.Output.Trim()), "a newer version");
        Same(true, (bool?)Run(Connected(UpdateChecks.Offer()), "--check --json").Json["ends_connections"], "with a connection");
        said = Run(world, "--check");
        That(said.Exit == 8 && said.Output.Contains("9.8.7") && said.Output.Contains("Installed: 1.8.0") && said.Errors.Contains("“passtunnel update”"), "words");

        world.Own = Newer;
        said = Run(world, "--check --json");
        Same((0, """{"status":"up_to_date","version":"9.8.7"}"""), (said.Exit, said.Output.Trim()), "the newest");
        That(Run(world, "--check") is { Exit: 0 } words && words.Output.Contains("up to date"), "words for the newest");
        world.Releases.Answer = null;
        Error(Run(world, "--check --json"), 9, "update_failed");
        Same((0, 0), (world.Releases.Downloaded.Count, world.Installer.Handed.Count), "downloads and starts");
        That(!world.Service.Ops.Any(op => op != "status"), "it asked the service for more than its status");
    }

    private static void LastEnd()
    {
        var world = UpdateChecks.Offer();
        foreach (var (code, status) in new[] { ((int?)null, "installing"), (0, "installed"), (30, "failed") })
        {
            world.Installer.Last = new(Newer, code, Start);
            world.Own = code == 0 ? Newer : new(1, 8, 0);
            var last = Run(world, "--check --json").Json["last_update"]!;
            Same((status, "9.8.7", code, "2026-12-21T09:41:10Z"), ((string)last["status"]!, (string)last["version"]!, (int?)last["exit_code"], (string)last["at"]!), "the last update");
        }
        That(Run(world, "--check").Output.Contains("did not succeed (exit code 30)"), "no words for a failure");
        // It may be the reason why there is no network.
        var list = world.Releases.Answer;
        world.Releases.Answer = null;
        var said = Run(world, "--check --json");
        Error(said, 9, "update_failed");
        Same(30, (int?)said.Json["last_update"]?["exit_code"], "the last update without a network");
        said = Run(world, "--check");
        That(said.Exit == 9 && said.Output.Contains("did not succeed (exit code 30)") && said.Errors.Contains("GitHub did not answer"), "no words without a network");
        world.Releases.Answer = list;
        // An installer that was started by hand has done it since.
        world.Own = Newer;
        That(Run(world, "--check --json").Json["last_update"] == null, "a failure is told that is over");
    }

    private static void Installs()
    {
        var world = UpdateChecks.Offer();
        var said = Run(world, "--json");
        Same((10, """{"ends_connections":false,"new_version":"9.8.7","status":"installing","version":"1.8.0"}"""), (said.Exit, said.Output.Trim()), "the update");
        Same((1, false, "6 5", 1), (world.Installer.Handed.Count, world.Installer.Handed[0].InBackground, string.Join(' ', world.Releases.Downloaded), world.Installer.Closed), "what was handed over, and whether the app was told to end");
        Error(Run(world, "--json"), 9, "update_in_progress");

        said = Run(UpdateChecks.Offer(), "");
        That(said.Exit == 10 && said.Errors.Contains("9.8.7") && said.Output.Contains("passtunnel update --check") && said.Questions.Count == 0, "words");
        world = UpdateChecks.Offer();
        world.Own = Newer;
        Same((0, "up_to_date", 0), (Run(world, "--json").Exit, (string?)Run(world, "--json").Json["status"], world.Installer.Handed.Count), "nothing newer");
    }

    private static void Refuses()
    {
        foreach (var asset in new[] { 5, 6 })
        {
            var world = UpdateChecks.Offer();
            world.Releases.Assets[asset] = [.. world.Releases.Assets[asset][..^2], 65, 10];
            Error(Run(world, "--yes --json"), 9, "update_failed");
            Same((0, 0), (world.Installer.Handed.Count, world.UpdateFolder.Files.Count), "handed over, and left");
            world.Releases.Assets.Remove(asset);
            Error(Run(world, "--yes --json"), 9, "update_failed");
        }
    }

    private static void NotHere()
    {
        foreach (var change in new Action<World>[] { world => world.UpdateKey = null, world => world.Installer.IsInstalled = false, world => world.Installer.HasDesktop = false })
        {
            var world = Connected(UpdateChecks.Offer());
            change(world);
            Error(Run(world, "--json", says: true), 9, "update_unavailable");
            var said = Run(world, "", says: true);
            That(said.Errors.Contains("https://github.com/PassTunnel/passtunnel/releases") && said.Questions.Count == 0, "no page, or a question for nothing");
            Same((0, 0), (world.Releases.Downloaded.Count, world.Installer.Handed.Count), "downloads and starts");
            var looked = Run(world, "--check");
            Same((8, world.Installer.HasDesktop), (looked.Exit, looked.Errors.Contains("from its page")), "--check");
        }
    }

    private static void Asks()
    {
        foreach (var (words, says, exit, code) in new[] { ("--json", (bool?)null, 4, "input_required"), ("--json", false, 4, "cancelled"), ("--json", true, 10, null), ("--yes --json", null, 10, null), ("-y --json", null, 10, null) })
        {
            var world = Connected(UpdateChecks.Offer());
            var said = Run(world, words, says);
            if (code != null) Error(said, exit, code);
            else Same((exit, true), (said.Exit, (bool?)said.Json["ends_connections"]), "installed");
            Same((words.Contains("-y") ? 0 : 1, code == null ? 2 : 0), (said.Questions.Count, world.Releases.Downloaded.Count), "questions and downloads");
        }
        // Whoever says yes beforehand means what is there when it begins.
        var alone = UpdateChecks.Offer();
        alone.Installer.Replies.Clear();
        alone.Installer.Replies.Enqueue(new("already_connected"));
        Error(Run(alone, "--yes --json"), 9, "update_failed");
        That(!alone.Service.Ops.Contains("disconnect"), "--yes counts for a later one");
        // One that says nothing would not take the update either. Nobody is asked about a connection that perhaps is none.
        var silent = UpdateChecks.Offer();
        silent.Service.Fail(null);
        var none = Run(silent, "--json", says: true);
        Error(none, 9, "update_unavailable");
        Same((0, 0), (none.Questions.Count, silent.Releases.Downloaded.Count), "questions and downloads without an answer");
    }

    private static void SaysWhy()
    {
        // Before anything is downloaded, whatever the user would say. A yes ends nothing of anybody else.
        foreach (var (what, change) in new (string, Action<World>)[]
        {
            ("does not answer.", w => w.Service.Fail(ServiceState.NotRunning)), ("does not answer.", w => w.Service.Fail(ServiceState.NotInstalled)), ("access denied", w => w.Service.Fail(ServiceState.NoAccess)),
            ("Another user of this PC", w => w.Installer.HasConnection = true), ("Another user of this PC", w => w.Installer.IsOpenElsewhere = true)
        })
        {
            foreach (var words in new[] { "--json", "--yes --json" })
            {
                var world = UpdateChecks.Offer();
                change(world);
                var said = Run(world, words, says: true);
                Error(said, 9, "update_unavailable");
                That(((string)said.Json["error"]!["message"]!).Contains(what), $"{what}: {said.Output}");
                Same((0, 0, 0), (said.Questions.Count, world.Releases.Downloaded.Count, world.Installer.Handed.Count), $"{what}: questions, downloads and tries");
                Same((8, false), (Run(world, "--check --json").Exit, (bool?)Run(world, "--check --json").Json["ends_connections"]), $"{what}: --check");
            }
        }
        foreach (var (reply, code) in new[]
        {
            ("in_use", "update_unavailable"), ("app_open", "update_unavailable"), ("not_a_member", "update_unavailable"), ("service_stopping", "update_unavailable"), ("update_later", "update_failed"),
            ("already_connected", "update_failed"), ("update_failed", "update_failed"), ("update_not_genuine", "update_failed"), ("update_in_progress", "update_in_progress")
        })
        {
            var world = UpdateChecks.Offer();
            world.Installer.Replies.Clear();
            world.Installer.Replies.Enqueue(new(reply));
            Error(Run(world, "--yes --json"), 9, code);
            Same((0, 0), (world.Installer.Closed, world.UpdateFolder.Files.Count), $"{reply}: the app is told to end, or something is left");
        }
    }

    private static void AsksAgain()
    {
        foreach (var says in new[] { true, false })
        {
            var world = UpdateChecks.Offer();
            // It comes up while the update is downloaded.
            world.Service.AnswersStatus = () => Task.FromResult(world.Releases.Downloaded.Count == 0 ? new Reply("disconnected") : FakeService.Connected);
            var said = Run(world, "", says);
            Same((says ? 10 : 4, 1, 2, says ? 1 : 0), (said.Exit, said.Questions.Count, world.Releases.Downloaded.Count, world.Installer.Handed.Count), "after the answer");
        }
    }

    private static void OneYes()
    {
        var (first, second) = (FakeService.Connected with { ProfileId = "work", Since = Start }, FakeService.Connected with { ProfileId = "work", Since = Start.AddMinutes(1) });
        foreach (var (what, later, ends) in new[] { ("the same", first, 1), ("a later one", second, 0), ("another profile", first with { ProfileId = "home" }, 0) })
        {
            var world = UpdateChecks.Offer();
            world.Service.Status = first;
            world.Service.AnswersStatus = () => Task.FromResult(world.Installer.Handed.Count == 0 ? first : later);
            world.Installer.Replies.Clear();
            world.Installer.Replies.Enqueue(new("already_connected"));
            Error(Run(world, "--yes --json"), 9, "update_failed");
            // One that has ended by itself is as good as one that was ended, so the service is asked again. What is there then, nobody has agreed to end.
            Same((ends, 2, 0), (world.Service.Status.Code == "connected" ? 0 : 1, world.Installer.Handed.Count, world.Installer.Closed), what);
        }
    }

    private static void BetasOff()
    {
        foreach (var isOff in new[] { false, true })
        {
            var world = UpdateChecks.OfferBeta();
            // The choice is read when it looks, and again before the installer starts.
            var asked = 0;
            var said = Run(world, "--yes --json", withBetas: () => asked++ == 0 || !isOff);
            if (isOff) Error(said, 4, "cancelled");
            else Same(10, said.Exit, "a beta that is wanted");
            Same((isOff ? 0 : 1, 0), (world.Installer.Handed.Count, world.UpdateFolder.Files.Count), "handed over, and left");
        }
        // While the last question is open.
        var open = UpdateChecks.OfferBeta();
        var wants = true;
        open.Service.AnswersStatus = () => Task.FromResult(open.Releases.Downloaded.Count == 0 ? new Reply("disconnected") : FakeService.Connected);
        var late = Run(open, "--json", says: true, withBetas: () => wants, whileAsked: () => wants = false);
        Error(late, 4, "cancelled");
        Same((1, 0), (late.Questions.Count, open.Installer.Handed.Count), "questions, and handed over");
    }

    private static void ByService()
    {
        var world = UpdateChecks.Offer();
        world.Installer.Replies.Clear();
        world.Installer.Replies.Enqueue(new("update_started"));
        var said = Run(world, "");
        Same((10, 1, 1), (said.Exit, world.Installer.Handed.Count, world.Installer.Closed), "by the service");
        // Its own connection, after a yes.
        world = Connected(UpdateChecks.Offer());
        world.Installer.Replies.Clear();
        world.Installer.Replies.Enqueue(new("already_connected"));
        world.Installer.Replies.Enqueue(new("update_started"));
        Same((10, true), (Run(world, "--yes").Exit, world.Service.Ops.Contains("disconnect")), "with a connection");
    }

    private static void Interrupted()
    {
        var world = UpdateChecks.Offer();
        world.Releases.Holds = new();
        using var stop = new CancellationTokenSource(100);
        Same(130, Run(world, "", cancel: stop.Token).Exit, "exit");
        Same((0, 0, false), (world.Installer.Handed.Count, world.UpdateFolder.Files.Count, world.UpdateFolder.IsHeld), "handed over, and left");
        foreach (var words in new[] { "", "--check" })
        {
            world.Releases.Waits = new();
            using var sooner = new CancellationTokenSource(100);
            Same(130, Run(world, words, cancel: sooner.Token).Exit, $"exit of \"{words}\" while GitHub is asked");
        }
    }

    private static void Words()
    {
        foreach (var words in new[] { "now --json", "--check --check --json", "-y --yes --json", "--json 9.8.7", "--force --json" })
        {
            var world = UpdateChecks.Offer();
            Error(Run(world, words), 2, "invalid_argument");
            Same(0, world.Releases.Asked, "asked");
        }
    }
}
