using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Connects that overlap in time, and what comes in between while one waits: another profile, the network, a long code, a file that nobody can read.
internal static partial class AnyConnectChecks
{
    public static IReadOnlyList<(string, Action)> Several { get; } =
    [
        ("anyconnect: without an answer the last place stays kept", KeepsPlaceWithoutAnswer),
        ("anyconnect: one that only looks does not end the tries of another", OnlyLooks),
        ("anyconnect: nor does it stop one that has sent something", OnlyLooksLater),
        ("anyconnect: nor one that the user has begun", OnlyLooksBesideUser),
        ("anyconnect: one that is further is in the way of others", IsFurther),
        ("anyconnect: one that may have no place takes none", NotLetIn),
        ("anyconnect: by itself it sends no code once the network is gone", NoCodeWithoutNetwork),
        ("anyconnect: a code that takes too long is waited for before the start", LongPeriod),
        ("anyconnect: a file that cannot be read is an error when saving", UnreadableRecord)
    ];

    // MARK: helpers

    /// From now on the service answers only what the check lets through.
    private static void Hold(World world) => world.Service.Waiting = new();

    /// The oldest question gets its answer, from how things are now.
    private static void Let(World world)
    {
        world.Service.Waiting!.Dequeue().SetResult();
        world.Loop.Settle();
    }

    /// There is one question at a time, so this lets through all of them, and those to come.
    private static void LetAll(World world)
    {
        var waiting = world.Service.Waiting!;
        world.Service.Waiting = null;
        while (waiting.TryDequeue(out var one)) one.SetResult();
        world.Loop.Settle();
    }

    /// Goes on until it is so, a quarter of a second at a time.
    private static void Until(World world, Func<bool> isSo, string what, double seconds = 20)
    {
        for (var passed = 0.0; passed < seconds && !isSo(); passed += 0.25) world.Pass(0.25);
        That(isSo(), what);
    }

    /// Two of AnyConnect. The first one was up, and is about to be made again.
    private static (World, ProfileState Office, ProfileState Branch) Rivals(string? secret = null)
    {
        var (world, office) = Ready(form => form.Reconnects = true, secret);
        var branch = Add(world, name: "Branch", secret: null, url: "https://vpn2.example.com");
        world.Service.Tunnels["branch"] = new("10.9.0.6", ["10.9.0.0/24"], [], []);
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        world.Pass(31);
        Drop(world, office);
        That(office.Connection is Connection.Reconnecting, $"after the drop it is {office.Connection}");
        return (world, office, branch);
    }

    /// The user wants the other one instead, and that one looks whether it can.
    private static void SwitchTo(World world, ProfileState branch)
    {
        world.Connect(branch);
        Switch(world);
        That(branch.Connection is Connection.Connecting, $"the other one is {branch.Connection}");
    }

    // MARK: places

    private static void KeepsPlaceWithoutAnswer()
    {
        foreach (var hangs in new[] { false, true })
        {
            var (world, office, work) = Going();
            var count = world.Service.Connects.Count();
            world.Service.AnswersStatus = () =>
            {
                world.Service.AnswersStatus = null;
                return hangs ? new TaskCompletionSource<Reply>().Task : Task.FromException<Reply>(new ServiceFailure(null, false));
            };
            world.Actions.Connect(work);
            world.Loop.Settle();
            if (hangs) world.Pass(11);
            Same((count, office.Connection is Connection.Connecting), (world.Service.Connects.Count(), true), $"hangs {hangs}: the other one is {work.Connection}");
            Same((FailureKind.ServiceNotRunning, false), (Failed(work).Kind, Failed(work).SignInSent), $"hangs {hangs}: the end of the other one");
            That(work.Failure!.Message == $"{Texts.NoServiceMessage} {Texts.NotSent}", $"what it says: {work.Failure.Message}");
            world.SignIns.Last.SignedIn();
            world.Loop.Settle();
            That(office.IsUp, $"hangs {hangs}: it is {office.Connection}");
        }
    }

    private static void OnlyLooks()
    {
        // It looks whether it may be made again when the user wants the other one, or right before it sends its password.
        foreach (var isLate in new[] { false, true })
            foreach (var isFull in new[] { false, true })
                foreach (var end in new[] { "cancelled", "failed", "goes on" })
                {
                    var what = $"late {isLate}, full {isFull}, the other one {end}";
                    var (world, office, branch) = Rivals();
                    if (isFull) Others(world, 3);
                    var greeting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (isLate) world.SignIns.Greeting = greeting;
                    else Hold(world);
                    Until(world, () => office.Connection is Connection.Connecting, $"{what}: it is {office.Connection}");
                    if (isLate)
                    {
                        Hold(world);
                        world.SignIns.Greeting = null;
                        greeting.SetResult();
                        world.Loop.Settle();
                    }
                    Same(1, world.Service.Waiting!.Count, $"{what}: questions");
                    SwitchTo(world, branch);
                    var count = world.SignIns.All.Count;
                    Let(world);
                    That(office.Connection is Connection.Reconnecting, $"{what}: it is {office.Connection}");
                    That(world.SignIns.All.Skip(1).All(program => program.Lines.Count == 0), $"{what}: it signs in");
                    if (end == "cancelled") world.Disconnect(branch);
                    if (end == "failed") world.Service.AnyConnectProblem = Reasons.NotAdded;
                    LetAll(world);
                    world.Service.AnyConnectProblem = null;
                    Same(end == "goes on", branch.IsUp, $"{what}: {branch.Connection}");
                    world.Pass(120);
                    Same((end == "goes on", end != "goes on"), (branch.IsUp, office.IsUp), $"{what}: later {branch.Connection} and {office.Connection}");
                    Same(count + 1, world.SignIns.All.Count, $"{what}: starts");
                }
    }

    private static void OnlyLooksLater()
    {
        // Its password is out, and it is about to answer the question for the code. So it is with one that the user has begun.
        foreach (var (isUser, goesOn) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            var (world, office, branch) = Rivals(Secret);
            var asks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.SignIns.Script = async program =>
            {
                await asks.Task;
                if (await program.Ask("Code?") != null) program.SignedIn();
            };
            if (isUser)
            {
                world.Disconnect(office);
                world.Connect(office);
            }
            Until(world, () => world.SignIns.All.Count == 2 && world.SignIns.Last.Lines.Count > 0, $"it is {office.Connection}");
            Hold(world);
            asks.SetResult();
            world.Loop.Settle();
            world.SignIns.Script = program => { program.SignedIn(); return Task.CompletedTask; };
            SwitchTo(world, branch);
            Let(world);
            Same((1, true), (world.SignIns.All[1].Codes.Count, office.IsUp), $"user {isUser}: it is {office.Connection}");
            if (!goesOn) world.Service.AnyConnectProblem = Reasons.NotAdded;
            LetAll(world);
            world.Pass(5);
            Same((goesOn, !goesOn), (branch.IsUp, office.IsUp), $"user {isUser}, goes on {goesOn}: {branch.Connection} and {office.Connection}");
        }
    }

    private static void OnlyLooksBesideUser()
    {
        // Its program is about to start, so nothing is sent yet.
        var (world, office, wait) = Slow(isLaunch: false, secret: null);
        var branch = Add(world, name: "Branch", secret: null, url: "https://vpn2.example.com");
        world.Connect(office);
        Hold(world);
        world.SignIns.Greeting = null;
        wait.SetResult();
        world.Loop.Settle();
        SwitchTo(world, branch);
        Let(world);
        That(office.IsUp, $"it is {office.Connection}");
        world.Service.AnyConnectProblem = Reasons.NotAdded;
        LetAll(world);
        That(office.IsUp && !branch.IsActive, $"later {office.Connection} and {branch.Connection}");
    }

    private static void IsFurther()
    {
        // One has looked, and waits for the end of the connection that it takes the place of.
        var (world, office, work) = Overlapping();
        var branch = Add(world, name: "Branch", secret: null, url: "https://vpn2.example.com");
        var (end, isOver) = (world.Service.Disconnect, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        world.Service.Disconnect = async () =>
        {
            await isOver.Task;
            return await end();
        };
        world.Connect(office);
        Switch(world);
        That(work.IsDisconnecting, $"the one that ends is {work.Connection}");
        // The app asks before, and this is what comes after that.
        world.Actions.Connect(branch);
        world.Loop.Settle();
        Same(FailureKind.Conflict, Failed(branch).Kind, "beside one that waits");
        isOver.SetResult();
        world.Loop.Settle();
        world.Pass(3);
        That(office.IsUp, $"the one that waited is {office.Connection}");

        // One that is made again by itself has sent its password.
        (world, office, branch) = Rivals();
        world.SignIns.Script = _ => Task.CompletedTask;
        Until(world, () => world.SignIns.All.Count == 2 && world.SignIns.Last.Lines.Count > 0, $"it is {office.Connection}");
        world.Actions.Connect(branch);
        world.Loop.Settle();
        Same(FailureKind.Conflict, Failed(branch).Kind, "beside one that is made again");
        world.SignIns.Last.SignedIn();
        world.Loop.Settle();
        That(office.IsUp, $"the one that is made again is {office.Connection}");

        // One finds a connection of another program. The try to make the other one again is not put off for that, but over.
        (world, office, branch) = Rivals();
        var greeting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.SignIns.Greeting = greeting;
        Until(world, () => world.SignIns.All.Count == 2, $"it is {office.Connection}");
        Hold(world);
        SwitchTo(world, branch);
        greeting.SetResult();
        world.Loop.Settle();
        world.Service.Put(FakeService.Connected with { ProfileId = "branch", SessionId = "of another program", Since = world.Time.GetUtcNow() });
        Let(world);
        That(branch.IsUp, $"the one that is found is {branch.Connection}");
        LetAll(world);
        Same((FailureKind.Conflict, false, 0), (Failed(office).Kind, Failed(office).SignInSent, world.SignIns.Last.Lines.Count), "beside one that is found");
    }

    private static void NotLetIn()
    {
        // Three others are up. The last place is for the sign-in, which has sent the password, and is about to answer the question for the code.
        foreach (var isUser in new[] { false, true })
        {
            var (world, office, work) = Going(reconnects: true);
            world.Disconnect(office);
            Until(world, () => work.IsUp, $"the other one is {work.Connection}", 60);
            world.Pass(130);
            var form = Edit(world, office);
            form.Secret.Text = Secret;
            Save(world, form);
            var (asks, answered) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            world.SignIns.Script = async program =>
            {
                await asks.Task;
                if (await program.Ask("Code?") == null) return;
                await answered.Task;
                program.SignedIn();
            };
            if (isUser) world.Disconnect(work);
            else Drop(world, work);
            world.Connect(office);
            That(world.SignIns.Last.Lines.Count > 0, $"it is {office.Connection}");
            world.Pass(1);
            Hold(world);
            asks.SetResult();
            world.Loop.Settle();
            if (isUser) world.Actions.Connect(work);
            Until(world, () => work.Connection is Connection.Connecting, $"user {isUser}: the other one is {work.Connection}", 6);
            Same(1, world.Service.Waiting!.Count, $"user {isUser}: questions");
            var count = world.Service.Connects.Count();
            Let(world);
            Same(1, world.SignIns.Last.Codes.Count, $"user {isUser}: codes, {office.Connection}");
            LetAll(world);
            Same(count, world.Service.Connects.Count(), $"user {isUser}: the other one took the place");
            if (isUser) Same(Texts.ConflictTooMany, Failed(work).Reason, "the other one of the user");
            else That(work.Connection is Connection.Reconnecting, $"the other one is {work.Connection}");
            answered.SetResult();
            world.Loop.Settle();
            That(office.IsUp, $"user {isUser}: it is {office.Connection}");
        }
    }

    // MARK: codes

    private static void NoCodeWithoutNetwork()
    {
        foreach (var (what, change) in new (string, Action<World>)[]
        {
            ("no network", world => world.Network.State = FakeNetwork.None),
            ("another network", world => { }),
            ("sleep", world => world.Actions.FallsAsleep())
        })
        {
            var (world, office) = Ready(form => form.Reconnects = true);
            world.Connect(office);
            Drop(world, office);
            // The code of this moment is used, so the next one is waited for, with the password out.
            Until(world, () => world.SignIns.All.Count == 2 && office.Connection is Connection.WaitingForCode, $"{what}: it is {office.Connection}");
            That(world.SignIns.Last.Lines.Count > 0, $"{what}: the password is not out");
            Until(world, () => office.Connection is Connection.WaitingForCode { Seconds: 1 }, $"{what}: it is {office.Connection}", 30);
            change(world);
            if (what == "another network") world.Network.State = FakeNetwork.Cable;
            world.Pass(2);
            Same((0, false), (world.SignIns.Last.Codes.Count, office.IsActive), $"{what}: codes, {office.Connection}");
            Same((FailureKind.Other, true, StopReason.InDoubt, Texts.ReasonNetworkMeanwhile + "."), (Failed(office).Kind, Failed(office).SignInSent, Failed(office).Stopped, Failed(office).Reason), $"{what}: the end");
            // The password is not sent again without the user.
            world.Network.State = FakeNetwork.Home;
            world.Actions.WokeUp();
            world.Pass(3600);
            Same(2, world.SignIns.All.Count, $"{what}: sign-ins");
        }
        // The code is still good.
        var (free, own) = Ready(form => form.Reconnects = true);
        free.Connect(own);
        Drop(free, own);
        Until(free, () => free.SignIns.All.Count == 2 && own.Connection is Connection.WaitingForCode { Seconds: 1 }, $"it is {own.Connection}", 30);
        free.Network.State = FakeNetwork.None;
        free.Pass(2);
        That(!own.IsActive, $"it is {own.Connection}");
        free.Connect(own);
        Same((true, Code(free.Time.GetUtcNow())), (own.IsUp, free.SignIns.Last.Codes.SingleOrDefault()), $"by the user {own.Connection}");
        // The program says that the password was not sent either: then it is tried again when there is a network.
        (free, own) = Ready(form => form.Reconnects = true);
        free.Connect(own);
        Drop(free, own);
        free.SignIns.Script = async program => { if (await program.Ask("Code?") == null) program.Ended("requested", false, false); };
        Until(free, () => free.SignIns.All.Count == 2 && own.Connection is Connection.WaitingForCode { Seconds: 1 }, $"it is {own.Connection}", 30);
        free.Network.State = FakeNetwork.None;
        free.Pass(2);
        That(own.Connection is Connection.Reconnecting, $"with nothing sent it is {own.Connection}");
        free.SignIns.Asks();
        free.Network.State = FakeNetwork.Home;
        free.Pass(60);
        That(own.IsUp, $"with nothing sent it is later {own.Connection}");
    }

    private static void LongPeriod()
    {
        // The code of this moment has 530 s left.
        foreach (var isByItself in new[] { false, true })
        {
            var (world, office) = Ready(form => (form.Reconnects, form.Secret.Period) = (true, "600"));
            void Again()
            {
                if (isByItself) Drop(world, office);
                else
                {
                    world.Disconnect(office);
                    world.Connect(office);
                }
            }
            world.Connect(office);
            That(office.IsUp, $"it is {office.Connection}");
            Again();
            world.Pass(200);
            Same(1, world.SignIns.All.Count, $"by itself {isByItself}: starts, {office.Connection}");
            That(office.Connection is Connection.WaitingForCode { Seconds: > 300 }, $"by itself {isByItself}: it is {office.Connection}");
            world.Pass(335);
            Same((true, 2), (office.IsUp, world.SignIns.All.Count), $"by itself {isByItself}: with the next code {office.Connection}");
            Same(2, world.SignIns.All.SelectMany(program => program.Codes).Distinct().Count(), "codes");
            // With less than that left it is as with any other code: the server is asked first.
            world.Pass(330);
            Again();
            Until(world, () => world.SignIns.All.Count == 3, $"by itself {isByItself}: it is {office.Connection}", 12);
            That(office.Connection is Connection.WaitingForCode { Seconds: < 290 }, $"by itself {isByItself}: it is {office.Connection}");
            world.Pass(280);
            Same((true, 3), (office.IsUp, world.SignIns.All.Count), $"by itself {isByItself}: with the one after it {office.Connection}");
        }
    }

    // MARK: files

    private static void UnreadableRecord()
    {
        var (world, office) = Ready(secret: null);
        var count = 0;
        world.Files.Reading = name =>
        {
            if (name != "sign-ins.json") return;
            // Here nobody would ever come back.
            if (++count > 20) throw new CheckFailed("it looks for another name for ever");
            throw new UnauthorizedAccessException();
        };
        var form = New(world);
        (form.Name, form.Server, form.UserName, form.Password) = ("Branch", "https://vpn2.example.com", "alice", Password);
        form.Save.Execute(null);
        world.Loop.Settle();
        Same((Texts.CannotSave, 1), (Dialog<AnyConnectState>(world).Problem, world.App.Profiles.Count), "the form");
        // Deleting needs nothing of that file.
        world.App.Dialog = null;
        office.Delete.Execute(null);
        Dialog<DeleteQuestion>(world).Delete.Execute(null);
        world.Loop.Settle();
        Same(0, world.App.Profiles.Count, "after deleting");
        world.Files.Reading = null;
        Same("branch", Add(world, name: "Branch", secret: null).Id, "when it can be read again");
    }
}
