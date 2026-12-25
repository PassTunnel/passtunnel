using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Several connections at the same time: each goes its own way, and what they would both take is asked about.
internal static class SeveralChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("several: two are up beside each other, and each ends by itself", Beside),
        ("several: two that connect at the same moment are not mixed up", SameMoment),
        ("several: a cancel ends the one that it is about, at any moment", CancelOne),
        ("several: an old answer of the service changes nothing", OldAnswers),
        ("several: an older answer does not take back how one ended", OldEnds),
        ("several: two profiles with one secret never send the same code", OneSecret),
        ("several: also when both are made again by themselves", OneSecretAgain),
        ("several: one that drops is made again, and the others stay", DropOne),
        ("several: all come back after sleep and after another network, each once", Sleeps),
        ("several: a service that is gone ends all, and each comes back", ServiceGone),
        ("several: the user's word is for one profile alone", OneWord),
        ("several: after a restart of the app all are found", Found),
        ("several: one that comes up while the app looks is found at once", FoundLate),
        ("several: what overlaps is asked about, with what both take", Asked),
        ("several: what cannot be together has no third button", Impossible),
        ("several: a yes is for the connection in the question, not for the next one", SwitchReplaced),
        ("several: a disconnect that comes too late ends nothing else", LateDisconnect),
        ("several: another connection of the profile is not shown as the one before", ShownAnew),
        ("several: another connection is known for one before it is up", ReplacedWhileConnecting),
        ("several: a cancel ends no connection that another program makes meanwhile", CancelReplaced),
        ("several: how another connection ended says nothing about this one", EndOfAnother),
        ("several: what the service says is taken for all profiles, whichever asked", SeenByAnother),
        ("several: a yes to both is for the connection in the question too", BothReplaced),
        ("several: a route past the tunnel counts only as the service set it", PastTunnel),
        ("several: deleting says what it ends", DeleteSays),
        ("several: deleting asks again when there is another connection", DeleteAsksAgain),
        ("several: quitting asks again about what the question did not name", QuitsAgain),
        ("several: a try goes by what the service has now", FreshReply),
        ("several: the details of a drop have nothing of another connection", OwnDetails),
        ("several: a network that comes back is news for each", NetworkForEach),
        ("several: a network that was away for a moment is not waited for", BriefNetwork),
        ("several: what is left out beside another connection is not forgotten", PartKept),
        ("several: also when the profile was never connected without it", PartFirst),
        ("several: as many routes as the service allows are all compared", ManyRoutes),
        ("several: an update names what waits as what it is", UpdateWaiting),
        ("several: what has changed since the answer is asked about again", AsksAgain),
        ("several: without an overlap nobody is asked", NotAsked),
        ("several: a try that cannot work sends nothing", NoUselessTry),
        ("several: the service's no is explained, and is no error of the profile", Refused),
        ("several: what a connection had is remembered, until the profile is another one", Remembered),
        ("several: tray and command line name each", Shown),
        ("several: the command line gives no half answer", HalfAnswer),
        ("several: Disconnect all ends all", EndsAll),
        ("several: quitting names all, and says which may still be up", Quits),
        ("several: an update names all, and a yes is for these alone", Updates),
        ("several: also in the command line", UpdatesInCommand),
        ("several: an update by itself waits until the last has ended", UpdatesLater)
    ];

    private const string SecretOfLab = "MFRGGZDFMZTWQ2LK", SecretOfHome = "NB2W45DFOIZA2LTC";

    /// Work, Lab and Home, each with networks and a secret of its own.
    private static (World World, ProfileState Work, ProfileState Lab, ProfileState Home) Three(bool reconnects = false)
    {
        var world = new World();
        var (work, lab, home) = (world.Add(), world.Add("Lab", SecretOfLab), world.Add("Home", SecretOfHome));
        Same("work lab home", $"{work.Id} {lab.Id} {home.Id}", "the profiles");
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24", "10.20.0.0/16"], ["10.8.0.1"], ["corp.example.com"]);
        world.Service.Tunnels["lab"] = new("10.9.0.6", ["10.9.0.0/24", "10.30.0.0/16"], ["10.9.0.1"], ["lab.example.com"]);
        world.Service.Tunnels["home"] = new("10.10.0.6", ["10.10.0.0/24"], [], []);
        if (reconnects) foreach (var profile in new[] { work, lab, home }) Reconnects(world, profile);
        return (world, work, lab, home);
    }

    private static void Reconnects(World world, ProfileState profile)
    {
        profile.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Reconnects = true;
        edit.Save.Execute(null);
        world.Loop.Settle();
        That(!world.App.HasDialog, $"not saved: {edit.Problem}");
    }

    private static void Up(World world, params ProfileState[] profiles)
    {
        foreach (var profile in profiles)
        {
            world.Connect(profile);
            That(profile.IsUp, $"{profile.Name} is {profile.Connection}, {world.App.Dialog}");
        }
    }

    private static string States(params ProfileState[] profiles) => string.Join(' ', profiles.Select(profile => profile.Connection.GetType().Name));
    private static string Has(World world) => string.Join(' ', world.Service.Sessions.Select(session => session.ProfileId));
    private static int Connects(World world, string id) => world.Service.Connects.Count(asked => asked.Original.ProfileId == id);
    private static List<string> CodesSent(World world) => [.. world.Service.Connects.Select(asked => asked.Secret![Password.Length..])];

    private static void Until(World world, Func<bool> isSo, string what, double seconds = 120)
    {
        for (var i = 0; i < seconds * 4 && !isSo(); i++) world.Pass(0.25);
        That(isSo(), what);
    }

    // MARK: each by itself

    private static void Beside()
    {
        var (world, work, lab, home) = Three();
        Up(world, work, lab, home);
        Same(("10.8.0.6", "10.9.0.6", "10.10.0.6"), (work.Address, lab.Address, home.Address), "addresses");
        That(!world.App.HasDialog && !world.Service.Ops.Contains("disconnect"), "one took the place of another");
        world.Pass(30);
        world.Disconnect(lab);
        Same(("Up None Up", "work home"), (States(work, lab, home), Has(world)), "after one disconnect");
        world.Pass(30);
        Up(world, lab);
        world.Disconnect(work);
        world.Disconnect(home);
        Same(("None Up None", "lab"), (States(work, lab, home), Has(world)), "after two more");
    }

    private static void SameMoment()
    {
        foreach (var isTurned in new[] { false, true })
        {
            var (world, work, lab, home) = Three();
            var usual = world.Service.Connect;
            var gates = new Dictionary<string, TaskCompletionSource> { ["work"] = new(), ["lab"] = new(), ["home"] = new() };
            // The real one has them as "connecting" meanwhile.
            world.Service.Connect = async request =>
            {
                await gates[request.ProfileId!].Task;
                world.Service.End(request.ProfileId!);
                return await usual(request);
            };
            foreach (var profile in new[] { work, lab, home }) world.App.Connect(profile);
            world.Loop.Settle();
            Same(3, world.Service.Connects.Count(), "connects at the same moment");
            world.Pass(5);
            Same("Connecting Connecting Connecting", States(work, lab, home), "while they connect");
            foreach (var id in isTurned ? ["home", "lab", "work"] : new[] { "work", "lab", "home" })
            {
                gates[id].SetResult();
                world.Loop.Until(() => world.Find(id switch { "work" => "Work", "lab" => "Lab", _ => "Home" }).IsUp, id);
            }
            Same(("10.8.0.6", "10.9.0.6", "10.10.0.6"), (work.Address, lab.Address, home.Address), "addresses");
            Same($"{Code(Start)} {Code(Start, SecretOfLab)} {Code(Start, SecretOfHome)}", string.Join(' ', CodesSent(world)), "codes");
            world.Pass(30);
            Same("Up Up Up", States(work, lab, home), "a little later");
        }
    }

    private static void CancelOne()
    {
        // While the service has not begun, while it connects, and when it is up a moment before the cancel.
        foreach (var moment in new[] { "begins late", "connecting", "too late" })
        {
            var (world, work, lab, _) = Three();
            var (first, second) = (new TaskCompletionSource<Reply>(), new TaskCompletionSource<Reply>());
            world.Service.BeginsLate = moment == "begins late";
            world.Service.Connect = request => request.ProfileId == "work" ? first.Task : second.Task;
            world.App.Connect(work);
            world.App.Connect(lab);
            world.Loop.Settle();
            world.Actions.Disconnect(work);
            world.Loop.Settle();
            world.Pass(1);
            That(work.IsDisconnecting && lab.Connection is Connection.Connecting, $"{moment}: {States(work, lab)}");
            var up = FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow() };
            if (moment == "too late") first.SetResult(world.Service.Put(up));
            else first.SetResult(new("disconnected", SignInSent: false, Reason: Reasons.Requested));
            second.SetResult(world.Service.Put(up with { ProfileId = "lab" }));
            world.Pass(5);
            Same(("None Up", "lab"), (States(work, lab), Has(world)), moment);
        }
    }

    private static void OldAnswers()
    {
        // The service has answered before the second one was there, and the answer comes after it.
        var (world, work, lab, _) = Three();
        Up(world, work);
        var late = new TaskCompletionSource<Reply>();
        var old = world.Service.Status with { Sessions = [.. world.Service.Sessions], Ends = [] };
        world.Service.AnswersStatus = () => late.Task;
        world.Actions.CheckService();
        world.Pass(3);
        Up(world, lab);
        world.Service.AnswersStatus = null;
        late.SetResult(old);
        world.Loop.Settle();
        Same("Up Up", States(work, lab), "after the old answer");
        world.Pass(10);
        Same("Up Up", States(work, lab), "a little later");

        // And the other way round: it was there, and has ended since.
        late = new();
        old = world.Service.Status with { Sessions = [.. world.Service.Sessions], Ends = [] };
        world.Service.AnswersStatus = () => late.Task;
        world.Actions.CheckService();
        world.Loop.Settle();
        // A disconnect knows the name already, so it does not wait for that answer.
        world.Service.AnswersStatus = null;
        world.Disconnect(lab);
        Same("Up None", States(work, lab), "a disconnect beside a slow answer");
        late.SetResult(old);
        world.Loop.Settle();
        world.Pass(10);
        Same("Up None", States(work, lab), "one that has ended is back");
        Same("work", Has(world), "what the service has");
    }

    private static void OldEnds()
    {
        var (world, work, lab, _) = Three();
        Up(world, work, lab);
        world.Pass(4);
        var late = new TaskCompletionSource<Reply>();
        var old = world.Service.Status with { Sessions = [.. world.Service.Sessions], Ends = [new("lab", Start, "connect_failed", Reasons.Timeout)] };
        world.Service.AnswersStatus = () => late.Task;
        world.Actions.CheckService();
        world.Loop.Settle();
        world.Service.AnswersStatus = null;
        world.Service.Disconnect = () =>
        {
            var end = world.Service.End("lab", Reasons.Requested);
            return Task.FromResult(new Reply("disconnected", Reason: Reasons.Requested, LastEnd: end));
        };
        world.Disconnect(lab);
        var said = lab.LastEnd;
        That(said != null, "nothing is said of the end");
        late.SetResult(old);
        world.Loop.Settle();
        That(Equals(said, lab.LastEnd), $"an older answer says {lab.LastEnd}");
        That(work.LastEnd == null, "the end of one is said of the other");
    }

    // MARK: codes

    private static void OneSecret()
    {
        var world = new World();
        var (work, lab, home) = (world.Add(), world.Add("Lab"), world.Add("Home"));
        foreach (var (id, net) in new[] { ("work", 8), ("lab", 9), ("home", 10) }) world.Service.Tunnels[id] = new($"10.{net}.0.6", [$"10.{net}.0.0/24"], [], []);
        foreach (var profile in new[] { work, lab, home }) world.App.Connect(profile);
        world.Loop.Settle();
        Same("Up WaitingForCode WaitingForCode", States(work, lab, home), "all with one code");
        world.Pass(21);
        // Both have waited for the same code.
        Same(2, world.Service.Connects.Count(), "connects with the second code");
        world.Pass(31);
        Same("Up Up Up", States(work, lab, home), "in the end");
        Same(3, CodesSent(world).Distinct().Count(), "codes");
    }

    private static void OneSecretAgain()
    {
        var world = new World();
        var (work, lab) = (world.Add(), world.Add("Lab"));
        foreach (var (id, net) in new[] { ("work", 8), ("lab", 9) }) world.Service.Tunnels[id] = new($"10.{net}.0.6", [$"10.{net}.0.0/24"], [], []);
        foreach (var profile in new[] { work, lab }) Reconnects(world, profile);
        world.Connect(work);
        world.Connect(lab);
        world.Pass(400);
        Same("Up Up", States(work, lab), "at first");
        for (var i = 0; i < 4; i++)
        {
            world.Pass(i * 7);
            world.Service.End("work");
            world.Service.End("lab");
            Until(world, () => !work.IsUp && !lab.IsUp, "the drops were not noticed", 5);
            Until(world, () => work.IsUp && lab.IsUp, $"they do not come back: {States(work, lab)}");
            // So that they hold.
            world.Pass(200);
        }
        Same(10, CodesSent(world).Distinct().Count(), "codes");
        Same(10, world.Service.Connects.Count(), "connects");
    }

    // MARK: connections that are lost

    private static void DropOne()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Up(world, work, lab, home);
        world.Pass(600);
        world.Service.End("lab");
        Until(world, () => !lab.IsUp, "the drop was not noticed", 3);
        Same("Up Reconnecting Up", States(work, lab, home), "after the drop");
        Lines(["Lab dropped"], world.Desktop.Notices.Select(notice => notice.Title), "notifications");
        world.Pass(12);
        Same("Up Up Up", States(work, lab, home), "a little later");
        Same((1, 2, 1), (Connects(world, "work"), Connects(world, "lab"), Connects(world, "home")), "connects");
        That(!world.Service.Ops.Contains("disconnect"), "it ended a connection");

        // Two at once, one of which the server refuses.
        world.Pass(600);
        var usual = world.Service.Connect;
        world.Service.Connect = request => request.ProfileId == "work" ? Task.FromResult(new Reply("sign_in_refused", null, true)) : usual(request);
        world.Service.End("work");
        world.Service.End("lab");
        world.Pass(60);
        Same("Failed Up Up", States(work, lab, home), "one refused");
        Same(StopReason.Refused, Failed(work).Stopped, "why it stopped");
        world.Pass(3600);
        Same((2, 3, 1), (Connects(world, "work"), Connects(world, "lab"), Connects(world, "home")), "connects in the end");
    }

    private static void Lines(string[] expected, IEnumerable<string> actual, string what) => Same(string.Join('|', expected), string.Join('|', actual), what);

    private static void Sleeps()
    {
        foreach (var isSleep in new[] { true, false })
        {
            var (world, work, lab, home) = Three(reconnects: true);
            Up(world, work, lab, home);
            world.Pass(600);
            if (isSleep) world.Actions.FallsAsleep();
            else world.Network.State = FakeNetwork.None;
            world.Pass(1);
            foreach (var id in new[] { "work", "lab", "home" }) world.Service.End(id, Reasons.RouteLost);
            if (isSleep) world.Sleep(3600);
            else world.Pass(3600);
            Same(3, world.Service.Connects.Count(), $"connects meanwhile, sleep: {isSleep}");
            if (isSleep) world.Actions.WokeUp();
            else world.Network.State = FakeNetwork.Cable;
            Until(world, () => work.IsUp && lab.IsUp && home.IsUp, $"they are {States(work, lab, home)}, sleep: {isSleep}");
            world.Pass(600);
            Same((2, 2, 2), (Connects(world, "work"), Connects(world, "lab"), Connects(world, "home")), $"connects, sleep: {isSleep}");
            That(!world.Files.Contents.ContainsKey("reconnect.json"), "a note is left");
        }
    }

    private static void ServiceGone()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        world.Service.Fail(ServiceState.NotRunning);
        world.Service.Status = new("disconnected");
        world.Pass(8);
        Same("Reconnecting Reconnecting", States(work, lab), "without the service");
        world.Service.Reset();
        Until(world, () => work.IsUp && lab.IsUp, $"they are {States(work, lab)}");
        Same((2, 2, 0), (Connects(world, "work"), Connects(world, "lab"), Connects(world, "home")), "connects");
    }

    private static void OneWord()
    {
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        world.Service.End("work");
        world.Service.End("lab");
        Until(world, () => work.Connection is Connection.Reconnecting && lab.Connection is Connection.Reconnecting, "the drops were not noticed", 5);
        work.Act.Execute(null);
        world.Loop.Settle();
        Same("None Reconnecting", States(work, lab), "after one word");
        var note = JsonNode.Parse(world.Files.Contents["reconnect.json"])!.AsArray();
        Same("lab", string.Join(' ', note.Select(one => (string)one!["Profile"]!)), "what the command can read");
        world.Pass(60);
        Same(("None Up", 1, 2), (States(work, lab), Connects(world, "work"), Connects(world, "lab")), "a little later");

        // Connected by hand while the other one waits: neither takes anything from the other.
        world.Service.End("lab");
        Until(world, () => lab.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.Connect(work);
        Same("Up Reconnecting", States(work, lab), "a click beside it");
        world.Pass(60);
        Same("Up Up", States(work, lab), "in the end");
    }

    // MARK: a restart

    private static void Found()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(31);
        Up(world, home);
        world.Pass(600);
        var since = (work.Up!.Since, lab.Up!.Since, home.Up!.Since);
        // Lab is to end, and the service does not confirm it.
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Disconnect(lab);
        world.Service.Reset();
        var before = world.Service.Ops.Count(op => op == "disconnect");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        (work, lab, home) = (world.Find("Work"), world.Find("Lab"), world.Find("Home"));
        Same("Up Up Up", States(work, lab, home), "after the restart");
        Same(since, (work.Up!.Since, lab.Up!.Since, home.Up!.Since), "since when");
        That(work.Up.CodeSentAt == Start && home.Up.CodeSentAt == Start.AddSeconds(31), "when the codes were sent");
        Same(before, world.Service.Ops.Count(op => op == "disconnect"), "disconnects after the restart");
        // Each goes on as it was meant.
        foreach (var id in new[] { "work", "lab", "home" }) world.Service.End(id);
        world.Pass(60);
        Same("Up Failed Up", States(work, lab, home), "after a drop");
        Same(StopReason.Unwanted, Failed(lab).Stopped, "why it stopped");
        var records = JsonNode.Parse(world.Files.Contents["session.json"])!.AsArray();
        Same("home work", string.Join(' ', records.Select(record => (string)record!["Profile"]!).Order()), "records");
        world.Disconnect(work);
        world.Disconnect(home);
        That(!world.Files.Contents.ContainsKey("session.json"), "a record is left");
    }

    private static void FoundLate()
    {
        var (world, work, lab, home) = Three();
        Up(world, work, lab);
        world.Restart();
        (work, lab, home) = (world.Find("Work"), world.Find("Lab"), world.Find("Home"));
        // The first answer is held up, and the user connects Home before it comes.
        var late = new TaskCompletionSource<Reply>();
        var old = world.Service.Status with { Sessions = [.. world.Service.Sessions], Ends = [] };
        var isFirst = true;
        world.Service.AnswersStatus = () => isFirst && !(isFirst = false) ? late.Task : Task.FromResult(world.Service.Status with { Sessions = [.. world.Service.Sessions], Ends = [] });
        world.Actions.CheckService();
        world.Loop.Settle();
        world.Connect(home);
        world.Disconnect(home);
        late.SetResult(old);
        world.Loop.Settle();
        world.Pass(3);
        Same(("Up Up None", "work lab"), (States(work, lab, home), Has(world)), "after the answer");
    }

    // MARK: overlaps

    private static OverlapQuestion Question(World world) => world.App.Dialog as OverlapQuestion ?? throw new CheckFailed($"no question, but {world.App.Dialog}");

    /// Lab has had a connection that takes a part of Work's networks.
    private static (World World, ProfileState Work, ProfileState Lab, ProfileState Home) Overlapping(TunnelInfo? ofLab = null)
    {
        var three = Three();
        three.World.Service.Tunnels["lab"] = ofLab ?? new("10.9.0.6", ["10.9.0.0/24", "10.20.4.0/24"], ["10.9.0.1"], ["corp.example.com"]);
        Up(three.World, three.Lab);
        three.World.Disconnect(three.Lab);
        three.World.Pass(31);
        Up(three.World, three.Work);
        return three;
    }

    private static void Asked()
    {
        foreach (var answer in new[] { "cancel", "both", "switch" })
        {
            var (world, work, lab, _) = Overlapping();
            world.Connect(lab);
            var question = Question(world);
            Same(("Lab overlaps with Work", true, true), (question.Title, question.CanBoth, question.IsWide), "the question");
            var rows = question.Tables.Single().Rows;
            Lines(["10.20.4.0/24 Yes Yes", "DNS · corp.example.com 10.8.0.1 10.9.0.1"], rows.Select(row => $"{row.Label} {row.Theirs} {row.Mine}"), "what both take");
            Same("DNS · corp.example.com: Work 10.8.0.1, Lab 10.9.0.1, overlap", rows[1].Spoken, "for a screen reader");
            Same(1, Connects(world, "lab"), "connects before the answer");
            (answer switch { "cancel" => question.Close, "both" => question.Both, _ => question.Switch }).Execute(null);
            world.Loop.Settle();
            That(!world.App.HasDialog, "another question");
            Same(answer switch { "cancel" => "Up None", "both" => "Up Up", _ => "None Up" }, States(work, lab), answer);
            Same(answer switch { "cancel" => "work", "both" => "work lab", _ => "lab" }, Has(world), $"what the service has after {answer}");
        }
    }

    private static void Impossible()
    {
        var all = new TunnelInfo("10.9.0.6", ["0.0.0.0/0"], ["10.9.0.1"], []);
        foreach (var (what, ofWork, ofLab, part) in new (string, TunnelInfo, TunnelInfo, string)[]
        {
            ("all traffic", new("10.8.0.6", ["0.0.0.0/0"], [], []), all, "all traffic"),
            ("one network", new("10.9.0.7", ["10.9.0.0/24"], [], []), new("10.9.0.6", ["10.9.0.0/24"], [], []), "10.9.0.0/24"),
            ("a large part of the internet", new("10.8.0.6", ["0.0.0.0/0"], [], []), new("10.9.0.6", ["10.9.0.0/24", "64.0.0.0/3"], [], []), "large part"),
            ("a route into the network", new("10.8.0.6", ["10.8.0.0/24", "10.20.0.0/24"], [], []), new("10.20.0.6", ["10.20.0.0/24"], [], []), "10.20.0.0/24")
        })
        {
            var (world, work, lab, _) = Three();
            (world.Service.Tunnels["work"], world.Service.Tunnels["lab"]) = (ofWork, ofLab);
            Up(world, lab);
            world.Disconnect(lab);
            world.Pass(31);
            Up(world, work);
            world.Connect(lab);
            var question = Question(world);
            That(!question.CanBoth && question.Text.Contains(part) && question.Tables.Count == 0, $"{what}: {question.Text}");
            question.Both.Execute(null);
            That(world.App.Dialog == question, $"{what}: it can be answered with both all the same");
            question.Switch.Execute(null);
            world.Loop.Settle();
            Same(("None Up", "lab"), (States(work, lab), Has(world)), what);
        }

        // The lines of a profile say what goes past its tunnel. Beside one with all traffic that is left out, but all traffic cannot come second.
        foreach (var isUp in new[] { true, false })
        {
            const string past = Profile + "route 198.51.100.0 255.255.255.0 net_gateway\n";
            var world = new World();
            var (work, lab) = (world.Add(text: isUp ? past : Profile), world.Add("Lab", SecretOfLab, text: isUp ? Profile : past));
            var (full, part) = (new TunnelInfo("10.8.0.6", ["0.0.0.0/0"], [], []), new TunnelInfo("10.9.0.6", ["10.9.0.0/24"], [], []));
            (world.Service.Tunnels["work"], world.Service.Tunnels["lab"]) = isUp ? (part, full) : (full, part);
            Up(world, lab);
            world.Disconnect(lab);
            world.Pass(31);
            Up(world, work);
            world.Connect(lab);
            That(Question(world).CanBoth != isUp && Question(world).Text.Contains("out of the VPN") == isUp, $"past the tunnel of the one that is up: {isUp}: {Question(world).Text}");
        }

        // One that can stay and one that cannot: first the one, then the other.
        {
            var (world, work, lab, home) = Three();
            world.Service.Tunnels["work"] = new("10.9.0.7", ["10.9.0.0/24"], [], []);
            world.Service.Tunnels["home"] = new("10.10.0.6", ["10.10.0.0/24", "10.30.8.0/24"], [], []);
            Up(world, lab);
            world.Disconnect(lab);
            world.Pass(31);
            Up(world, work, home);
            world.Connect(lab);
            That(!Question(world).CanBoth && !Question(world).Title.Contains("Home"), Question(world).Title);
            Question(world).Switch.Execute(null);
            That(Question(world).CanBoth && Question(world).Title == "Lab overlaps with Home" && work.IsUp, "the second question");
            Question(world).Both.Execute(null);
            world.Loop.Settle();
            Same(("None Up Up", "home lab"), (States(work, lab, home), Has(world)), "in the end");
        }
    }

    private static void AsksAgain()
    {
        // Another one that overlaps comes up while the question is open.
        var (world, work, lab, home) = Overlapping();
        world.Service.Tunnels["home"] = new("10.10.0.6", ["10.10.0.0/24", "10.20.4.128/25"], [], []);
        world.Connect(lab);
        var first = Question(world);
        world.Actions.Connect(home);
        world.Loop.Settle();
        That(home.IsUp, "the other one does not connect");
        first.Both.Execute(null);
        world.Loop.Settle();
        That(!lab.IsActive && Question(world).Title == "Lab overlaps with Home", "the second one is not asked about");
        Question(world).Switch.Execute(null);
        world.Loop.Settle();
        Same(("Up Up None", "work lab"), (States(work, lab, home), Has(world)), "Work was to stay, and Home to end");

        // The one that was to stay cannot any more: it has all traffic by now.
        (world, work, lab, _) = Overlapping(new("10.9.0.6", ["0.0.0.0/0"], [], []));
        world.Connect(lab);
        first = Question(world);
        That(first.CanBoth, "one with all traffic and one without go together");
        world.Disconnect(work);
        world.Service.Tunnels["work"] = new("10.8.0.6", ["0.0.0.0/0"], [], []);
        world.Pass(31);
        world.Actions.Connect(work);
        world.Loop.Settle();
        first.Both.Execute(null);
        That(!Question(world).CanBoth && !lab.IsActive, "the answer to another question counts");
    }

    private static void NotAsked()
    {
        // The networks of each are known, and nothing of them is the same.
        var (world, work, lab, home) = Three();
        for (var i = 0; i < 2; i++)
        {
            Up(world, work, lab, home);
            foreach (var profile in new[] { work, lab, home }) world.Disconnect(profile);
            world.Pass(31);
        }
        // One that overlaps, but is just ending: it is waited for.
        (world, work, lab, _) = Overlapping();
        var end = new TaskCompletionSource<Reply>();
        world.Service.Disconnect = () => end.Task;
        world.Actions.Disconnect(work);
        world.Connect(lab);
        That(!world.App.HasDialog && Connects(world, "lab") == 1 && lab.Connection is Connection.Connecting, "it does not wait for the end");
        world.Service.End("work", Reasons.Requested);
        end.SetResult(new("disconnected"));
        world.Loop.Settle();
        Same("None Up", States(work, lab), "after the end");
    }

    private static void NoUselessTry()
    {
        var (world, work, lab, _) = Three(reconnects: true);
        world.Service.Tunnels["work"] = new("10.8.0.6", ["0.0.0.0/0"], [], []);
        Up(world, work);
        world.Pass(600);
        world.Service.End("work");
        Until(world, () => work.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.Service.Tunnels["lab"] = new("10.9.0.6", ["0.0.0.0/0"], [], []);
        Up(world, lab);
        world.Pass(3600);
        Same(("Failed Up", 1), (States(work, lab), Connects(world, "work")), "a try that the service would refuse");
        Same((StopReason.OtherConnection, false), (Failed(work).Stopped, Failed(work).SignInSent), "why it stopped");
        That(work.Failure!.Message.Contains("all traffic"), work.Failure.Message);
    }

    private static void Refused()
    {
        foreach (var (code, part) in new[] { ("full_tunnel_conflict", "This VPN and Work can’t be connected"), ("address_conflict", "a network that Work uses too"), ("too_many_connections", "no more connections") })
        {
            var (world, work, lab, _) = Three();
            Up(world, work);
            world.Service.AnswerConnect(new(code, code == "too_many_connections" ? null : "work"));
            world.Connect(lab);
            Same("Up Failed", States(work, lab), code);
            That(lab.Failure!.Message.Contains(part) && !lab.Failure.IsError && !lab.Failure.CanCopyDetails, $"{code}: {lab.Failure.Message}");
            // The code was not sent.
            world.Service.Reset();
            Up(world, lab);
        }
        {
            // Of a profile that is gone, or by a service that says something else.
            var (world, _, lab, _) = Three();
            world.Service.AnswerConnect(new("full_tunnel_conflict", "gone"));
            world.Connect(lab);
            That(lab.Failure!.Message.Contains("another of your connections") && !lab.Failure.Message.Contains("gone"), lab.Failure.Message);
        }
        {
            var (world, work, lab, home) = Three();
            world.Service.Limit = 2;
            Up(world, work, lab);
            world.Connect(home);
            Same(FailureKind.Conflict, Failed(home).Kind, "one too many");
        }
    }

    private static void Remembered()
    {
        var (world, _, lab, _) = Overlapping();
        That(!Encoding.UTF8.GetString(world.Files.Contents["networks.json"]).Contains("alice"), "more than the networks");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        world.Connect(world.Find("Lab"));
        That(Question(world).CanBoth, "forgotten after a restart");
        Question(world).Close.Execute(null);

        // Another file can be another VPN.
        lab = world.Find("Lab");
        lab.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        world.Actions.ReplaceFile(edit, Write("other.ovpn", Profile.Replace("vpn.example.com", "vpn2.example.com")));
        world.Loop.Until(() => edit.File == "other.ovpn", "the new file");
        edit.Save.Execute(null);
        world.Loop.Settle();
        That(!world.App.HasDialog, $"not saved: {edit.Problem}");
        world.Connect(lab);
        That(lab.IsUp && !world.App.HasDialog, "the networks of the old file still count");
        world.Disconnect(lab);
        world.Actions.Delete(lab, world.Actions.HeldBy(lab));
        That(!Encoding.UTF8.GetString(world.Files.Contents["networks.json"]).Contains("lab"), "a profile that is gone is still there");

        // Whatever is in the file, the app starts, and nobody is asked for nothing.
        foreach (var text in new[] { "", "null", "[]", "{\"lab\":null}", "{\"lab\":{}}", "{\"work\":{\"Address\":\"x\",\"Routes\":[null],\"DnsServers\":[],\"DnsDomains\":[]}}" })
        {
            var (odd, _, _, home) = Three();
            odd.Files.Contents["networks.json"] = Encoding.UTF8.GetBytes(text);
            odd.Restart();
            Up(odd, odd.Find("Work"), odd.Find("Home"));
        }
        // A disk that takes nothing does not stop a connect.
        var (full, work, _, _) = Three();
        full.Files.Fails = name => name == "networks.json";
        Up(full, work);
    }

    // MARK: what is shown

    private static void Shown()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Same((Texts.NotConnected, Texts.TrayNotConnected, false, false), (world.App.TrayStatus, world.App.TrayTip, world.App.IsAnyUp, world.App.CanDisconnectAll), "nothing");
        Up(world, work);
        Same(("Connected to Work", "PassTunnel, connected to Work", true, false), (world.App.TrayStatus, world.App.TrayTip, world.App.IsAnyUp, world.App.CanDisconnectAll), "one");
        Up(world, lab, home);
        Same(("3 connected", "PassTunnel, connected to Work, Lab and Home", true), (world.App.TrayStatus, world.App.TrayTip, world.App.CanDisconnectAll), "three");
        world.Pass(600);
        world.Service.End("lab");
        Until(world, () => lab.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        Same(("2 connected, 1 reconnecting", "PassTunnel, connected to Work and Home, reconnecting to Lab"), (world.App.TrayStatus, world.App.TrayTip), "one is lost");

        var rows = CommandChecks.Json(world).AsArray();
        Lines(["work connected 10.8.0.6 ", "lab disconnected  waiting", "home connected 10.10.0.6 "],
            rows.Select(row => $"{row!["id"]} {row["state"]} {row["ip"]} {row["reconnect"]?["phase"]}"), "status --json");
        Same("server_lost", (string?)rows[1]!["last_end"]!["reason"], "its last end");
        That(rows[0]!["last_end"] == null && rows[2]!["last_end"] == null, "the end of one is said of the others");
        var lines = CommandChecks.Run(world, 0, "status").Trim().Split('\n');
        That(lines.Length == 3 && lines[0].Contains("connected  10.8.0.6") && lines[1].Contains("reconnecting, try 1 of 10") && lines[2].Contains("connected  10.10.0.6"), string.Join('|', lines));

        // Windows cuts a tip that is too long, and then half of a name would be the last one.
        foreach (var profile in new[] { work, lab, home }) profile.Name = new string('n', 60);
        Same("PassTunnel, 2 connected, 1 reconnecting", world.App.TrayTip, "long names");
    }

    private static void HalfAnswer()
    {
        var (world, work, _, _) = Three();
        Up(world, work);
        world.Service.Put(FakeService.Connected with { ProfileId = "gone", Since = Start });
        CommandChecks.Json(world, expected: 5);
        world.Service.End("gone");
        CommandChecks.Json(world);
        // A service that does not know the word `all`.
        world.Service.AnswersStatus = () => Task.FromResult(new Reply("busy"));
        CommandChecks.Json(world, expected: 5);
        world.Pass(60);
        That(work.IsUp, "a reply without the connections is taken for the end of them");
    }

    // MARK: all at once

    private static void EndsAll()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Up(world, work, lab, home);
        world.Pass(600);
        world.Service.End("home");
        Until(world, () => home.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.App.DisconnectAll.Execute(null);
        world.Loop.Settle();
        Same(("None None None", ""), (States(work, lab, home), Has(world)), "after it");
        world.Pass(600);
        Same(3, world.Service.Connects.Count(), "connects");
    }

    private static void Quits()
    {
        var (world, work, lab, home) = Three(reconnects: true);
        Up(world, work, lab, home);
        world.Pass(600);
        world.Service.End("home");
        Until(world, () => home.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.Actions.Quit();
        var question = (QuitQuestion)world.App.Dialog!;
        Same("Work and Lab are connected. Quitting disconnects them.", question.Text, "the question");
        var usual = world.Service.Disconnect;
        world.Service.Disconnect = () => world.Service.Of("lab")!.SessionId == world.Service.Ending!.SessionId ? Task.FromException<Reply>(new ServiceFailure(null, true)) : usual();
        question.Quit.Execute(null);
        world.Loop.Settle();
        That(!world.Desktop.HasExited && question.HasFailed && question.Text.Contains("Lab") && !question.Text.Contains("Work"), $"it says: {question.Text}");
        Same("None Up None", States(work, lab, home), "after it");
        question.Quit.Execute(null);
        world.Loop.Settle();
        That(world.Desktop.HasExited, "the user cannot quit at all");
    }

    // MARK: updates

    private static World Offered((World World, ProfileState Work, ProfileState Lab, ProfileState Home) three, params string[] codes)
    {
        UpdateChecks.Offer(three.World);
        UpdateChecks.Found(three.World);
        UpdateChecks.Answers(three.World, codes);
        return three.World;
    }

    private static void Updates()
    {
        var three = Three();
        var (world, work, lab, home) = three;
        Up(world, work, lab);
        Offered(three, "already_connected", "update_started");
        UpdateChecks.Click(world);
        var question = (UpdateQuestion)world.App.Dialog!;
        Same("Work and Lab are connected. The update ends all VPN connections on this PC.", question.Text, "the question");
        question.Update.Execute(null);
        world.Loop.Settle();
        Same(("None None", "", 2), (States(work, lab), Has(world), world.Installer.Handed.Count), "after the yes");

        // A third one comes while it is downloaded or handed over: it was not agreed to.
        three = Three();
        (world, work, lab, home) = three;
        Up(world, work, lab);
        Offered(three, "already_connected", "already_connected");
        world.Installer.Meanwhile = () => Up(world, home);
        UpdateChecks.Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        Same(("None None Up", 0, UpdateProblem.Failed), (States(work, lab, home), world.Installer.Started.Count, world.App.Settings.Problem), "one that came after the yes");

        // One of the two has ended by itself since. That is no reason to ask again, nor to stop.
        three = Three();
        (world, work, lab, _) = three;
        Up(world, work, lab);
        Offered(three, "already_connected", "update_started");
        world.Installer.Meanwhile = () => world.Service.End("lab");
        UpdateChecks.Click(world);
        ((UpdateQuestion)world.App.Dialog!).Update.Execute(null);
        world.Loop.Settle();
        world.Pass(3);
        Same(("", 2, true), (Has(world), world.Installer.Handed.Count, !world.App.HasDialog), "one that has ended since");
    }

    private static void UpdatesInCommand()
    {
        var three = Three();
        var world = three.World;
        Up(world, three.Work, three.Lab);
        Offered(three, "already_connected", "update_started");
        var said = UpdateCommandChecks.Run(world, "", says: true);
        Same((10, "You have 2 VPN connections. The update ends all VPN connections on this PC. Continue? [y/N] ", ""), (said.Exit, said.Questions.Single(), Has(world)), "with a yes");

        three = Three();
        world = three.World;
        Up(world, three.Work, three.Lab);
        Offered(three, "already_connected", "already_connected");
        world.Installer.Meanwhile = () => world.Service.Put(FakeService.Connected with { ProfileId = "home", Since = Start });
        said = UpdateCommandChecks.Run(world, "--json", says: true);
        Same((9, "home", 0), (said.Exit, Has(world), world.Installer.Started.Count), "a third one that came after the yes");

        // Both have ended by themselves since: that is as good.
        three = Three();
        world = three.World;
        Up(world, three.Work, three.Lab);
        Offered(three, "already_connected", "update_started");
        world.Installer.Meanwhile = () => { world.Service.End("work"); world.Service.End("lab"); };
        Same((10, 2), (UpdateCommandChecks.Run(world, "", says: true).Exit, world.Installer.Handed.Count), "ended since");
    }

    // MARK: one connection after another

    /// The connection of the profile ends, and another program makes a new one before the app looks again.
    private static Reply Replaced(World world, string id, TunnelInfo? tunnel = null, string code = "connected")
    {
        world.Service.End(id);
        return world.Service.Put(FakeService.Connected with
        {
            Code = code, ProfileId = id, Since = code == "connected" ? world.Time.GetUtcNow().AddMilliseconds(1) : null, Tunnel = code == "connected" ? tunnel ?? world.Service.Tunnels[id] : null
        });
    }

    private static IEnumerable<string?> Ended(World world) => world.Service.All.Where(asked => asked.Op == "disconnect").Select(asked => asked.Original.SessionId);

    private static void SwitchReplaced()
    {
        foreach (var overlaps in new[] { true, false })
        {
            var (world, work, lab, _) = Overlapping();
            world.Connect(lab);
            var first = Question(world);
            Replaced(world, "work", overlaps ? null : new("10.8.0.9", ["10.8.0.0/24"], [], []));
            world.Pass(3);
            That(work.IsUp, "the new one is not shown");
            first.Switch.Execute(null);
            world.Loop.Settle();
            Same(0, Ended(world).Count() - 1, "disconnects after the answer");
            if (!overlaps) Same("Up Up", States(work, lab), "nothing in common any more");
            else
            {
                That(!lab.IsActive && Question(world) != first, "it does not ask about the new one");
                Question(world).Switch.Execute(null);
                world.Loop.Settle();
                Same("None Up", States(work, lab), "after the second yes");
            }
        }

        // The app has not seen the new one yet when the user answers: that one stays, and this one goes beside it only where the service would take it.
        foreach (var isFull in new[] { true, false })
        {
            var (world, work, lab, _) = Overlapping(isFull ? new("10.9.0.6", ["0.0.0.0/0"], [], []) : null);
            world.Connect(lab);
            var connects = Connects(world, "lab");
            Replaced(world, "work", isFull ? new("10.8.0.6", ["0.0.0.0/0"], [], []) : null);
            Question(world).Switch.Execute(null);
            world.Loop.Settle();
            Same((isFull ? "Up Failed" : "Up Up", isFull ? 0 : 1), (States(work, lab), Connects(world, "lab") - connects), $"full: {isFull}");
            if (isFull) That(lab.Failure!.Message.Contains("Work"), lab.Failure.Message);
        }
    }

    private static void LateDisconnect()
    {
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        var name = world.Service.Of("work")!.SessionId;
        var next = Replaced(world, "work", new("10.8.0.77", ["10.8.0.0/24"], [], []));
        world.Disconnect(work);
        Same(("Up Up", "10.8.0.77", name), (States(work, lab), work.Address, string.Join(' ', Ended(world))), "after the first");
        world.Pass(10);
        world.Disconnect(work);
        Same(("None Up", $"{name} {next.SessionId}"), (States(work, lab), string.Join(' ', Ended(world))), "after the second");

        // Before the app has looked once since the connect.
        Up(world, work);
        Replaced(world, "work");
        world.Disconnect(work);
        Same(("Up", 3, "work"), (States(work), Ended(world).Count(), world.Service.Of("work")?.ProfileId), "right after the connect");

        // Nobody has said that the new one is to be made again.
        world.Service.End("work");
        world.Pass(120);
        Same("Failed", States(work), "after its drop");

        // The profile stays with a connection that nobody has agreed to end.
        Up(world, work);
        world.Pass(5);
        Replaced(world, "work");
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        That(work.IsUp && world.App.Profiles.Contains(work), "it was deleted under a connection");
    }

    private static void ShownAnew()
    {
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        var next = Replaced(world, "work", code: "connecting");
        world.Pass(3);
        Same("Connecting Up", States(work, lab), "while the new one connects");
        world.Service.End("work", Reasons.Timeout, "connect_failed", wasUp: false);
        world.Pass(3);
        Same(FailureKind.Unreachable, Failed(work).Kind, "it is taken for a connection that was up");

        Up(world, work);
        world.Pass(5);
        Replaced(world, "work", new("10.8.0.77", ["10.8.0.0/24"], [], []));
        world.Pass(3);
        Same(("10.8.0.77", 0), (work.Address, Ended(world).Count()), "another address");
    }

    private static void ReplacedWhileConnecting()
    {
        foreach (var isEnded in new[] { true, false })
        {
            var (world, work, lab, _) = Three(reconnects: true);
            Up(world, work, lab);
            // Before the app has looked once since the connect.
            var next = Replaced(world, "work", code: "connecting");
            if (isEnded)
            {
                var first = world.Service.Connects.First().Original.SessionId;
                world.Disconnect(work);
                Same(("Connecting Up", first), (States(work, lab), string.Join(' ', Ended(world))), "after a disconnect");
            }
            world.Pass(3);
            Same("Connecting Up", States(work, lab), "while the other one connects");
            world.Service.Put(next with { Code = "connected", Since = world.Time.GetUtcNow(), Tunnel = new("10.8.0.77", ["10.8.0.0/24"], [], []) });
            world.Pass(3);
            Same(("Up", "10.8.0.77", isEnded ? 1 : 0), (States(work), work.Address, Ended(world).Count()), "once it is up");
        }
    }

    private static void CancelReplaced()
    {
        var (world, work, lab, _) = Three();
        Up(world, lab);
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Connect(work);
        var name = world.Service.Connects.Last().Original.SessionId;
        Same(name, world.Service.Of("work")!.SessionId, "what the service calls it");
        // It ends by itself right before the cancel gets there, and somebody else is faster than the reply.
        world.Service.End("work", Reasons.OpenVpnExited, "connect_failed", wasUp: false);
        world.Service.Put(FakeService.Connected with { ProfileId = "work", SessionId = "of another", Since = world.Time.GetUtcNow() });
        world.Disconnect(work);
        world.Pass(3);
        That(work.IsDisconnecting && Ended(world).Count() > 1 && Ended(world).All(ended => ended == name), $"{States(work)}: {string.Join(' ', Ended(world))}");
        reply.SetResult(new("connect_failed", null, true, Reason: Reasons.OpenVpnExited, SessionId: name));
        world.Pass(1);
        // The other one is there, so it is shown.
        Same(("Up Up", "lab work"), (States(work, lab), Has(world)), "after the reply");
        That(Ended(world).All(ended => ended == name), "it was ended");
    }

    private static void EndOfAnother()
    {
        // Ended on purpose, or lost: the service only has the end of the one after it.
        foreach (var reason in new[] { Reasons.Requested, Reasons.ServerLost })
        {
            var (world, work, lab, _) = Three(reconnects: true);
            Up(world, work, lab);
            world.Pass(600);
            world.Service.End("work", reason);
            world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow() });
            world.Service.End("work");
            world.Pass(120);
            Same(("Failed Up", 1, StopReason.Unwanted), (States(work, lab), Connects(world, "work"), Failed(work).Stopped), reason);
            That(work.Failure!.Message.Contains("another program has used this VPN since"), work.Failure.Message);
        }
    }

    private static void SeenByAnother()
    {
        // The app only asks because Lab is up.
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, lab);
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow() });
        world.Service.Put(FakeService.Connected with { ProfileId = "gone", Since = world.Time.GetUtcNow() });
        world.Pass(3);
        Same(("Up Up", true), (States(work, lab), world.App.HasStrangers), "what another program has made");
        world.Service.End("gone");
        world.Pass(3);
        That(!world.App.HasStrangers, "it is still shown after its end");

        // The end of another one stops the wait at once, whatever became of it.
        foreach (var isSent in new[] { true, false })
        {
            (world, work, lab, _) = Three(reconnects: true);
            Up(world, work, lab);
            world.Pass(600);
            world.Service.Connect = _ => Task.FromException<Reply>(new ServiceFailure(ServiceState.NotRunning, mayHaveSent: false));
            world.Service.End("work");
            Until(world, () => work.Connection is Connection.Reconnecting { Seconds: > 25 }, "it does not wait for long");
            world.Service.Reset();
            var connects = Connects(world, "work");
            world.Service.Put(FakeService.Connected with { ProfileId = "work", SessionId = "of another", Since = world.Time.GetUtcNow() });
            world.Service.End("work", Reasons.OpenVpnExited, "connect_failed", wasUp: false, sent: isSent);
            world.Pass(3);
            Same(("Failed Up", isSent ? StopReason.InDoubt : StopReason.Unwanted), (States(work, lab), Failed(work).Stopped), $"sent: {isSent}");
            Same("Could not reconnect Work", world.Desktop.Notices.Last().Title, "notification");
            world.Pass(600);
            Same(connects, Connects(world, "work"), "sign-ins after it");
        }
    }

    private static void BothReplaced()
    {
        // The new one overlaps too, but the user has only said yes to the one before it.
        var (world, work, lab, _) = Overlapping();
        world.Connect(lab);
        var first = Question(world);
        var connects = Connects(world, "lab");
        Replaced(world, "work");
        world.Pass(3);
        first.Both.Execute(null);
        world.Loop.Settle();
        That(!lab.IsActive && Connects(world, "lab") == connects && Question(world) != first, "the yes was taken for the next one");
        Question(world).Both.Execute(null);
        world.Loop.Settle();
        Same("Up Up", States(work, lab), "after the second yes");
    }

    /// Work has a route past its tunnel, and Lab all traffic.
    private static void PastTunnel()
    {
        const string left = "route 10.90.0.0/16 (past the tunnel of another VPN connection, which has all traffic)";
        foreach (var isLeftOut in new[] { true, false })
        foreach (var isManual in new[] { true, false })
        {
            var world = new World();
            var work = world.Add("Work", text: Profile + "route 10.90.0.0 255.255.0.0 net_gateway\n");
            var lab = world.Add("Lab", SecretOfLab, Profile + "redirect-gateway def1\n");
            Reconnects(world, lab);
            world.Service.Tunnels["lab"] = new("10.9.0.6", ["0.0.0.0/0"], [], []);
            Up(world, lab);
            world.Service.Connect = request => Task.FromResult(world.Service.Put(FakeService.Connected with
            {
                ProfileId = request.ProfileId, SessionId = request.SessionId, Since = world.Time.GetUtcNow(), Tunnel = new("10.8.0.6", ["10.8.0.0/24"], [], []), LeftOut = isLeftOut ? [left] : []
            }));
            world.Connect(work);
            if (world.App.Dialog is OverlapQuestion) Question(world).Both.Execute(null);
            world.Loop.Settle();
            That(work.IsUp, $"Work is {work.Connection}");
            world.Service.Reset();
            world.Pass(600);
            var connects = Connects(world, "lab");
            var what = $"left out: {isLeftOut}, by hand: {isManual}";
            if (isManual)
            {
                world.Disconnect(lab);
                world.Pass(31);
                world.Connect(lab);
                if (world.App.Dialog is OverlapQuestion question)
                {
                    Same(isLeftOut, question.CanBoth, $"{what}: both");
                    if (isLeftOut) question.Both.Execute(null);
                    world.Loop.Settle();
                }
            }
            else
            {
                world.Service.End("lab");
                world.Pass(60);
            }
            Same((isLeftOut, isLeftOut ? 1 : 0), (lab.IsUp, Connects(world, "lab") - connects), what);
        }
    }

    private static void DeleteSays()
    {
        var (world, work, _, _) = Three(reconnects: true);
        string? Says()
        {
            work.Delete.Execute(null);
            var question = (DeleteQuestion)world.App.Dialog!;
            question.Close.Execute(null);
            Same(question.Ends != null, question.HasEnds, "shown");
            return question.Ends;
        }
        Same(null, Says(), "not connected");
        Up(world, work);
        Same(Texts.DeleteConnected, Says(), "connected");
        world.Pass(600);
        world.Service.End("work");
        Until(world, () => work.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        Same(Texts.DeleteConnecting, Says(), "waits for the next try");
        world.Service.Connect = _ => new TaskCompletionSource<Reply>().Task;
        Until(world, () => work.Connection is Connection.Connecting, "it does not try");
        Same(Texts.DeleteConnecting, Says(), "connects");
    }

    private static void DeleteAsksAgain()
    {
        // The app has seen the other one already, or not yet.
        foreach (var isSeen in new[] { true, false })
        {
            var (world, work, _, _) = Three();
            Up(world, work);
            world.Pass(5);
            work.Delete.Execute(null);
            var first = (DeleteQuestion)world.App.Dialog!;
            Replaced(world, "work");
            if (isSeen) world.Pass(3);
            first.Delete.Execute(null);
            world.Loop.Settle();
            Same(("Up", "work", true), (States(work), Has(world), world.App.Profiles.Contains(work)), $"seen: {isSeen}, after the first answer");
            if (!isSeen) work.Delete.Execute(null);
            That(world.App.Dialog is DeleteQuestion second && second != first, "it does not ask again");
            ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
            world.Loop.Settle();
            Same(("", false), (Has(world), world.App.Profiles.Contains(work)), "after the second answer");
        }
    }

    private static void QuitsAgain()
    {
        // One comes up by itself while the question is open.
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        world.Service.End("lab");
        Until(world, () => lab.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.Actions.Quit();
        var first = (QuitQuestion)world.App.Dialog!;
        Until(world, () => lab.IsUp, "it is not up again");
        first.Quit.Execute(null);
        world.Loop.Settle();
        That(!world.Desktop.HasExited && world.App.Dialog is QuitQuestion second && second != first && second.Text.Contains("Work and Lab"), "it does not ask again");
        Same(("Up Up", 0), (States(work, lab), Ended(world).Count()), "before the second answer");
        ((QuitQuestion)world.App.Dialog!).Quit.Execute(null);
        world.Loop.Settle();
        That(world.Desktop.HasExited && Has(world) == "", "after it");

        // Another one of the same profile, that the app has not seen yet.
        (world, work, _, _) = Three();
        Up(world, work);
        world.Pass(5);
        world.Actions.Quit();
        Replaced(world, "work");
        ((QuitQuestion)world.App.Dialog!).Quit.Execute(null);
        world.Loop.Settle();
        That(!world.Desktop.HasExited && work.IsUp && Has(world) == "work" && world.App.Dialog is QuitQuestion { HasFailed: false }, "the new one was ended, or left without a word");
    }

    private static void FreshReply()
    {
        var (world, work, _, _) = Three(reconnects: true);
        world.Service.Tunnels["work"] = new("10.8.0.6", ["0.0.0.0/0"], [], []);
        Up(world, work);
        world.Pass(600);
        world.Service.End("work");
        Until(world, () => work.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        // Another program connects Lab. This app has not looked since.
        world.Service.Put(FakeService.Connected with { ProfileId = "lab", Since = world.Time.GetUtcNow(), Tunnel = new("10.9.0.6", ["0.0.0.0/0"], [], []) });
        world.Pass(120);
        Same(1, Connects(world, "work"), "sign-ins");
        That(Failed(work).Stopped == StopReason.OtherConnection && work.Failure!.Message.Contains("Lab"), $"{Failed(work).Stopped}: {work.Failure!.Message}");
    }

    private static void OwnDetails()
    {
        foreach (var isSaid in new[] { false, true })
        {
            var (world, work, lab, _) = Three();
            Up(world, work, lab);
            world.Service.End("work");
            world.Service.CutsDetails = !isSaid;
            world.Pass(3);
            world.Actions.CopyDetails(work);
            var text = world.Clipboard.Text!;
            Same((isSaid, false), (text.Contains("connection-reset"), text.Contains("usable")), text);
        }
    }

    private static void NetworkForEach()
    {
        var (world, work, lab, _) = Three(reconnects: true);
        Up(world, work, lab);
        world.Pass(600);
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Service.End("lab");
        Until(world, () => Connects(world, "lab") == 2, "no try");
        world.Service.End("work");
        Until(world, () => work.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        world.Network.State = FakeNetwork.None;
        world.Pass(1);
        That(work.Connection is Connection.Reconnecting { Seconds: null }, "it does not wait for a network");
        // It is back, and before the app looks, the try of the other one is over.
        world.Network.State = FakeNetwork.Cable;
        world.Service.Reset();
        reply.SetResult(new("connect_failed", Reason: Reasons.OpenVpnExited));
        world.Loop.Settle();
        world.Pass(90);
        Same("Up Up", States(work, lab), "after the network came back");
    }

    private static void BriefNetwork()
    {
        var (world, work, _, _) = Three(reconnects: true);
        Up(world, work);
        world.Pass(600);
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Service.End("work");
        Until(world, () => Connects(world, "work") == 2, "no try");
        world.Network.State = FakeNetwork.None;
        reply.SetResult(new("busy"));
        world.Loop.Settle();
        That(work.Connection is Connection.Reconnecting { Seconds: null }, $"it does not wait for a network, but is {work.Connection}");
        // The same one, before the app has looked.
        world.Network.State = FakeNetwork.Home;
        world.Service.Reset();
        world.Pass(60);
        Same("Up", States(work), "after the network came back");
    }

    private static void PartFirst()
    {
        var (world, work, _, _) = Three();
        var branch = world.Add("Branch", null, Profile + "dns server 0 address 10.12.0.1\ndns server 0 resolve-domains corp.example.com\n");
        Up(world, work);
        // Beside Work it gets no DNS.
        world.Service.Connect = request => Task.FromResult(world.Service.Put(FakeService.Connected with
        {
            ProfileId = branch.Id, Since = world.Time.GetUtcNow(), Tunnel = new("10.12.0.6", ["10.12.0.0/24"], [], []), LeftOut = ["DNS for corp.example.com (another VPN connection has a rule for it)"]
        }));
        for (var i = 0; i < 3; i++)
        {
            world.Connect(branch);
            Same("DNS · corp.example.com", Question(world).Tables.Single().Rows.Single().Label, $"question {i + 1}");
            Question(world).Both.Execute(null);
            world.Loop.Settle();
            That(branch.IsUp, "it is not up");
            world.Disconnect(branch);
        }
        // Alone it gets all there is, and that has none.
        world.Disconnect(work);
        world.Service.Reset();
        world.Service.Tunnels[branch.Id] = new("10.12.0.6", ["10.12.0.0/24"], [], []);
        world.Service.Connect = request => Task.FromResult(world.Service.Put(FakeService.Connected with
        {
            ProfileId = branch.Id, Since = world.Time.GetUtcNow(), Tunnel = world.Service.Tunnels[branch.Id], LeftOut = []
        }));
        Up(world, branch);
        world.Disconnect(branch);
        world.Pass(31);
        world.Service.Reset();
        Up(world, work, branch);
    }

    private static void ManyRoutes()
    {
        // The most that the service takes from a server, and the network of the tunnel before them. The last one is that of the other.
        var (world, work, lab, _) = Three();
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24", .. Enumerable.Range(0, 1023).Select(i => $"172.{16 + i / 256}.{i % 256}.0/24"), "10.9.0.0/24"], [], []);
        Up(world, lab);
        world.Disconnect(lab);
        world.Pass(31);
        Up(world, work);
        world.Connect(lab);
        That(!Question(world).CanBoth, "it offers both");
    }

    private static void PartKept()
    {
        var (world, work, lab, _) = Three();
        world.Service.Tunnels["lab"] = new("10.9.0.6", ["10.9.0.0/24", "10.30.0.0/16"], ["10.9.0.1"], ["corp.example.com"]);
        Up(world, lab);
        world.Disconnect(lab);
        world.Pass(31);
        Up(world, work);
        for (var i = 0; i < 2; i++)
        {
            world.Connect(lab);
            Same("DNS · corp.example.com", Question(world).Tables.Single().Rows.Single().Label, $"question {i + 1}");
            // Beside Work it gets none of that.
            world.Service.Connect = request => Task.FromResult(world.Service.Put(FakeService.Connected with
            {
                ProfileId = "lab", Since = world.Time.GetUtcNow(), Tunnel = new("10.9.0.6", ["10.9.0.0/24", "10.30.0.0/16"], [], []),
                LeftOut = ["DNS for corp.example.com (another VPN connection has a rule for it)"]
            }));
            Question(world).Both.Execute(null);
            world.Loop.Settle();
            That(lab.IsUp, "it is not up");
            world.Disconnect(lab);
            world.Pass(31);
        }
        // Alone it gets all there is by now, and that counts.
        world.Disconnect(work);
        world.Service.Reset();
        world.Service.Connect = request => Task.FromResult(world.Service.Put(FakeService.Connected with
        {
            ProfileId = "lab", Since = world.Time.GetUtcNow(), Tunnel = new("10.9.0.6", ["10.9.0.0/24"], [], []), LeftOut = []
        }));
        Up(world, lab);
        world.Disconnect(lab);
        world.Pass(31);
        world.Service.Reset();
        Up(world, work, lab);
    }

    private static void UpdateWaiting()
    {
        var three = Three(reconnects: true);
        var (world, work, lab, _) = three;
        Up(world, work, lab);
        world.Pass(600);
        world.Network.State = FakeNetwork.None;
        world.Service.End("lab");
        Until(world, () => lab.Connection is Connection.Reconnecting, "the drop was not noticed", 5);
        Offered(three, "already_connected", "update_started");
        UpdateChecks.Click(world);
        Same("Work is connected. The update ends all VPN connections on this PC. PassTunnel stops reconnecting to Lab.", ((UpdateQuestion)world.App.Dialog!).Text, "the question");
    }

    private static void UpdatesLater()
    {
        var three = Three();
        var (world, work, lab, _) = three;
        Up(world, work, lab);
        UpdateChecks.Offer(world);
        world.Installer.Replies.Clear();
        world.Installer.Replies.Enqueue(new("update_started"));
        world.Desktop.IsWindowVisible = false;
        SilentUpdateChecks.Pass(world, 1200);
        Same(0, world.Installer.Handed.Count, "handed with two connections");
        world.Disconnect(work);
        SilentUpdateChecks.Pass(world, 1200);
        Same(0, world.Installer.Handed.Count, "handed with one connection");
        world.Disconnect(lab);
        SilentUpdateChecks.Pass(world, 1200);
        Same(1, world.Installer.Handed.Count, "handed when nobody is connected");
    }
}
