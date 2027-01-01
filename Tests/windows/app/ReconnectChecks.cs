using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// A lost connection that is made again without the user: when, how often, and above all when not.
internal static class ReconnectChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("reconnect: off at first, also for a profile that was there before", OffAtFirst),
        ("reconnect: the file stays one that version 0.9.5 reads", SameFile),
        ("reconnect: not for a profile that asks for something", NotWhenAsking),
        ("reconnect: a drop is followed by a sign-in with a fresh code", Once),
        ("reconnect: ten tries with growing waits, then no more", Tries),
        ("reconnect: nothing is tried after a sign-in that was refused or may have been", NeverAfterSignIn),
        ("reconnect: nothing is tried when it would not help", NoUse),
        ("reconnect: only a lost connection is followed", OnlyLost),
        ("reconnect: a connect that the user began is not repeated", NotTheFirst),
        ("reconnect: no code is sent twice, whatever the setting", FreshCodes),
        ("reconnect: no code is sent twice across a restart, and nothing goes on by itself", Restarts),
        ("reconnect: no code is sent when nobody knows which ones were", CodesInDoubt),
        ("reconnect: a connection that never holds is given up", Unstable),
        ("reconnect: also when the app starts again in between", UnstableRestart),
        ("reconnect: a connection that is found after a restart is followed", Found),
        ("reconnect: a connection that held for a while starts the count again", Held),
        ("reconnect: the user's word ends it, whatever it is doing", UserWins),
        ("reconnect: a cancelled try cannot come up late", NoLateConnect),
        ("reconnect: a disconnect that was not confirmed is still the user's word", Unconfirmed),
        ("reconnect: also after a restart of the app", UnconfirmedRestart),
        ("reconnect: Windows that ends the app ends it too", WindowsEnds),
        ("reconnect: no try without a network, for as long as it takes", Offline),
        ("reconnect: another network starts the count again", OtherNetwork),
        ("reconnect: a network that comes in steps gives one try", Steps),
        ("reconnect: after hours of sleep it connects once", Sleeps),
        ("reconnect: sleep reported twice and a network change give one try", TwoReports),
        ("reconnect: nothing begins right before sleep", BeforeSleep),
        ("reconnect: nothing begins while the PC sleeps, also when it wakes for a moment", WakesForAMoment),
        ("reconnect: with the times measured on a laptop, it connects after sleep and on another Wi-Fi", Measured),
        ("reconnect: the line about the end has the service's time", TimeOfTheEnd),
        ("reconnect: a try that sleep cut off is not repeated in doubt", SleptInTry),
        ("reconnect: a connection that is there is taken as it is", TakesWhatIsThere),
        ("reconnect: another connection is left alone", LeavesOthers),
        ("reconnect: a sign-in of another program meanwhile ends it", Meanwhile),
        ("reconnect: also when the clock was set back", MeanwhileClockBack),
        ("reconnect: also while it waits for its code", MeanwhileWaiting),
        ("reconnect: nothing is sent without a network, whatever it waited for", CodeWithoutNetwork),
        ("reconnect: nothing is sent right after waking up, whatever it waited for", CodeAfterSleep),
        ("reconnect: a service that is gone for a moment is waited for", ServiceComesBack),
        ("reconnect: a try without an answer ends nothing, and what came of it is found", LostReply),
        ("reconnect: a cancelled try ends nothing of another program", CancelLeavesOthers),
        ("reconnect: after a change of network the server is not blamed", Moved),
        ("reconnect: window, tray and notifications say the same", Words),
        ("reconnect: the command says the same", Command),
        ("reconnect: the command does not believe an app that has ended", DeadApp),
        ("reconnect: this machine's network is read", RealNetwork)
    ];

    private static readonly string[] Lost = [Reasons.ServerLost, Reasons.OpenVpnExited, Reasons.AddressChanged, Reasons.RouteLost, Reasons.DnsLost, Reasons.FilterLost];

    /// With the switch on, and 20 s left of the code.
    private static (World, ProfileState) Ready(string? secret = Secret)
    {
        var world = new World();
        var work = world.Add(secret: secret);
        Switch(world, work, true);
        return (world, work);
    }

    internal static void Switch(World world, ProfileState profile, bool isOn)
    {
        profile.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Reconnects = isOn;
        edit.Save.Execute(null);
        That(!world.App.HasDialog, $"not saved: {edit.Problem}");
        world.Loop.Settle();
    }

    /// Connected for a while, so that the code of the first sign-in is over.
    private static (World, ProfileState) Up(string? secret = Secret)
    {
        var (world, work) = Ready(secret);
        world.Connect(work);
        world.Pass(600);
        That(work.IsUp, "it is not connected");
        return (world, work);
    }

    private static Reply End(World world, ProfileState profile, string? reason = Reasons.ServerLost, string code = "disconnected", bool wasUp = true, bool sent = true) =>
        new(code, "", sent, Reason: reason, LastEnd: new(profile.Id, world.Time.GetUtcNow(), code, reason, wasUp ? 1200 : null, sent));

    /// The service says so at the next look, within 2 s.
    internal static void Drop(World world, ProfileState profile, string? reason = Reasons.ServerLost)
    {
        world.Service.Status = End(world, profile, reason);
        for (var i = 0; i < 9 && profile.IsUp; i++) world.Pass(0.25);
        That(!profile.IsUp, "the drop was not noticed");
    }

    private static void NoAnswer(World world, ProfileState profile) => world.Service.Connect = _ =>
        Task.FromResult(world.Service.Status = End(world, profile, code: "connect_failed", wasUp: false, sent: false));

    private static int Connects(World world) => world.Service.Connects.Count();
    private static List<string> Codes(World world) => [.. world.Service.Connects.Select(asked => asked.Secret![Password.Length..])];

    private static void Stopped(ProfileState profile, StopReason? reason, string when = "")
    {
        That(profile.HasFailure, $"{when}: it is {profile.Connection}");
        Same(reason, Failed(profile).Stopped, $"{when}: why it stopped");
    }

    // MARK: for whom

    private static void OffAtFirst()
    {
        var world = new World();
        var work = world.Add();
        That(!work.Reconnects, "it is on for a new profile");
        // As a version without it wrote the file.
        var file = JsonNode.Parse(world.Files.Contents["profiles/work.json"])!;
        file["profile"]!.AsObject().Remove("auto_reconnect");
        world.Files.Contents["profiles/work.json"] = Encoding.UTF8.GetBytes(file.ToJsonString());
        world.Restart();
        work = world.Find("Work");
        That(!work.Reconnects && world.App.Damaged.Count == 0, "it is on for an old profile");
        world.Connect(work);
        world.Pass(600);
        Drop(world, work);
        world.Pass(7200);
        Same(1, Connects(world), "connects");
        Stopped(work, null);
        That(work.Failure!.Message.EndsWith(Texts.DroppedStays) && work.Failure.Facts.Any(fact => fact.Link == Texts.ReconnectTurnOn), "the card does not say how to change that");
    }

    private static void SameFile()
    {
        var (world, work) = Ready();
        var file = JsonNode.Parse(world.Files.Contents["profiles/work.json"])!;
        Same((1, true), ((int)file["version"]!, (bool)file["profile"]!["auto_reconnect"]!), "version and switch");
        // It asks for each by its name, so one that it does not know (`mark`) does not bother it.
        Same("code_secret config left_out mark password profile server transport version", string.Join(' ', file.AsObject().Select(field => field.Key).Order()), "fields");
        world.Restart();
        That(world.Find("Work").Reconnects, "it is off after a restart");
        // A form that says nothing about it keeps it.
        Switch(world, world.Find("Work"), true);
        That(world.Find("Work").Reconnects, "a save turns it off");
        Switch(world, world.Find("Work"), false);
        world.Restart();
        That(!world.Find("Work").Reconnects, "it cannot be turned off");
    }

    private static void NotWhenAsking()
    {
        foreach (var isPassword in new[] { true, false })
        {
            var (world, work) = Ready();
            work.Edit.Execute(null);
            var edit = (EditState)world.App.Dialog!;
            That(edit.Reconnects && edit.CanReconnect, "it is on");
            if (isPassword) edit.AsksPassword = true;
            else edit.AsksCode = true;
            That(!edit.Reconnects && !edit.CanReconnect && edit.ReconnectWhy == Texts.ReconnectAsks, "the switch stays on");
            edit.Reconnects = true;
            That(!edit.Reconnects, "it can be turned on");
            edit.Save.Execute(null);
            That(!work.Reconnects && work.Asks, "it is saved as on");
            // Also if the file says both.
            var file = JsonNode.Parse(world.Files.Contents["profiles/work.json"])!;
            file["profile"]!["auto_reconnect"] = true;
            world.Files.Contents["profiles/work.json"] = Encoding.UTF8.GetBytes(file.ToJsonString());
            world.Restart();
            work = world.Find("Work");
            That(!work.Reconnects, "a file that says both turns it on");
            world.App.Connect(work);
            var question = (CredentialQuestion)world.App.Dialog!;
            (question.Password, question.Code) = (Password, "482913");
            question.Connect.Execute(null);
            world.Loop.Settle();
            That(work.IsUp, "it is not connected");
            world.Pass(600);
            Drop(world, work);
            world.Pass(3600);
            Same(1, Connects(world), "connects");
            That(!world.App.HasDialog, "the user is asked without a click");
        }
    }

    // MARK: how often

    private static void Once()
    {
        var (world, work) = Up();
        Drop(world, work);
        That(work.Connection is Connection.Reconnecting { Seconds: 5 } && work.IsActive && !work.HoldsConnection, $"it is {work.Connection}");
        world.Pass(4.5);
        Same(1, Connects(world), "connects before it is time");
        world.Pass(1);
        That(work.IsUp && work.Reconnect == null, "it is not up again");
        Same(2, Codes(world).Distinct().Count(), "codes");
        Same("connect connect", string.Join(' ', world.Service.Ops.Where(op => op != "status")), "requests");
        Same("Work dropped|Connected to Work", string.Join('|', world.Desktop.Notices.Select(notice => notice.Title)), "notifications");
        world.Pass(3600);
        Same(2, Connects(world), "connects later");
    }

    private static void Tries()
    {
        var (world, work) = Up();
        NoAnswer(world, work);
        Drop(world, work);
        var last = world.Time.GetUtcNow();
        var waits = new List<int>();
        for (var i = 0; i < 4000; i++)
        {
            var before = Connects(world);
            world.Pass(0.25);
            if (Connects(world) == before) continue;
            waits.Add((int)Math.Round((world.Time.GetUtcNow() - last).TotalSeconds));
            last = world.Time.GetUtcNow();
        }
        // A try waits for a code that is not about to end, so it can take up to 5 s longer.
        int[] least = [5, 15, 45, 30, 30, 30, 30, 30, 30, 30];
        Same(least.Length, waits.Count, $"tries ({string.Join(' ', waits)})");
        That(waits.Zip(least).All(pair => pair.First >= pair.Second && pair.First <= pair.Second + 6), $"waits: {string.Join(' ', waits)}");
        Stopped(work, StopReason.TriesUsed);
        Same("Work dropped|Could not reconnect Work", string.Join('|', world.Desktop.Notices.Select(notice => notice.Title)), "notifications");
        world.Pass(7200);
        world.Sleep(7200);
        world.Network.State = FakeNetwork.Cable;
        world.Pass(600);
        Same(11, Connects(world), "connects after it has given up");
    }

    private static void NeverAfterSignIn()
    {
        foreach (var (what, answer, reason) in new (string, Func<Task<Reply>>, StopReason)[]
        {
            ("refused", () => Task.FromResult(new Reply("sign_in_refused", "AUTH_FAILED", true)), StopReason.Refused),
            // Whatever it says of the sign-in.
            ("refused, not sent", () => Task.FromResult(new Reply("sign_in_refused", "AUTH_FAILED")), StopReason.Refused),
            ("expired", () => Task.FromResult(new Reply("sign_in_expired", null, true)), StopReason.AskedAgain),
            ("unavailable", () => Task.FromResult(new Reply("sign_in_unavailable", null, true)), StopReason.InDoubt),
            ("timeout", () => Task.FromResult(new Reply("connect_failed", null, true, Reason: Reasons.Timeout)), StopReason.InDoubt),
            ("server lost", () => Task.FromResult(new Reply("connect_failed", null, true, Reason: Reasons.ServerLost)), StopReason.InDoubt),
            ("route", () => Task.FromResult(new Reply("route_conflict", null, true)), StopReason.InDoubt),
            ("defect", () => Task.FromResult(new Reply("internal_error", null, true)), StopReason.InDoubt),
            ("ended", () => Task.FromResult(new Reply("disconnected", null, true, Reason: Reasons.ServerLost)), StopReason.InDoubt),
            ("no answer", () => Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true)), StopReason.InDoubt),
            ("broken pipe", () => Task.FromException<Reply>(new IOException("the pipe is broken")), StopReason.InDoubt),
            ("service away in the middle", () => Task.FromException<Reply>(new ServiceFailure(ServiceState.NotRunning, mayHaveSent: true)), StopReason.InDoubt)
        })
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Service.Connect = _ => answer();
            world.Pass(40);
            Same(2, Connects(world), $"{what}: connects");
            Stopped(work, reason, what);
            world.Network.State = FakeNetwork.None;
            world.Pass(5);
            world.Network.State = FakeNetwork.Cable;
            world.Pass(60);
            world.Sleep(5 * 3600);
            world.Actions.WokeUp();
            world.Pass(3600);
            Same(2, Connects(world), $"{what}: connects later");
            Stopped(work, reason, what);
        }

        // The same while it was up: the server wants a new sign-in.
        var (again, profile) = Up();
        again.Service.Status = End(again, profile, null, "sign_in_expired");
        again.Pass(3600);
        Same(1, Connects(again), "connects after the server asked again");
        Stopped(profile, StopReason.AskedAgain);
    }

    private static void NoUse()
    {
        foreach (var (code, reason) in new[]
        {
            ("in_use", StopReason.OtherConnection), ("config_not_allowed", StopReason.NoUse), ("untrusted_path", StopReason.NoUse), ("credentials_missing", StopReason.NoUse),
            ("cleanup_failed", StopReason.NoUse), ("not_owner", StopReason.NoUse), ("something new", StopReason.NoUse)
        })
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Service.AnswerConnect(new(code));
            world.Pass(3600);
            Same(2, Connects(world), $"{code}: connects");
            Stopped(work, reason, code);
        }
        foreach (var state in new[] { ServiceState.NoAccess, ServiceState.NotInstalled, ServiceState.Limited })
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Service.Fail(state);
            world.Pass(3600);
            Same(1, Connects(world), $"{state}: connects");
            Stopped(work, StopReason.NoUse, $"{state}");
        }
        // The codes cannot be written down, so none may be sent.
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Files.Fails = name => name == "used-codes";
            world.Pass(3600);
            Same(1, Connects(world), "connects with a full disk");
            Stopped(work, StopReason.NoUse, "full disk");
        }
    }

    private static void OnlyLost()
    {
        foreach (var reason in Lost)
        {
            var (world, work) = Up();
            Drop(world, work, reason);
            world.Pass(10);
            That(work.IsUp && Connects(world) == 2, $"{reason} is not followed");
        }
        foreach (var reply in new Reply[]
        {
            new("disconnected", null, true, Reason: Reasons.Requested), new("disconnected", null, true, Reason: Reasons.SignedOut),
            new("disconnected", null, true, Reason: Reasons.NotAMember), new("disconnected", null, true, Reason: "something new"), new("internal_error", null, true),
            new("sign_in_refused", null, true), new("route_conflict")
        })
        {
            var (world, work) = Up();
            world.Service.Status = reply;
            world.Pass(3600);
            Same(1, Connects(world), $"connects after {reply.Code} {reply.Reason}");
            Same(reply.Code == "sign_in_refused" ? StopReason.Refused : StopReason.NotLost, Failed(work).Stopped, $"{reply.Code} {reply.Reason}");
        }
    }

    private static void NotTheFirst()
    {
        var (world, work) = Ready();
        NoAnswer(world, work);
        world.Connect(work);
        world.Pass(3600);
        world.Network.State = FakeNetwork.Cable;
        world.Pass(3600);
        Same(1, Connects(world), "connects");
        Stopped(work, null);
    }

    // MARK: codes

    private static void FreshCodes()
    {
        var (world, work) = Ready();
        world.App.Settings.WaitForFreshCode = false;
        // The connection is lost while its code still counts.
        world.Connect(work);
        Drop(world, work);
        world.Pass(5.5);
        That(work.Connection is Connection.WaitingForCode && work.Reconnect != null, $"it does not wait for the next code, but is {work.Connection}");
        Same(1, Connects(world), "connects with the same code");
        world.Pass(20);
        That(work.IsUp, "it is not up again");
        Same($"{Code(Start)} {Code(Start.AddSeconds(30))}", string.Join(' ', Codes(world)), "codes");

        // One that is about to end is not sent, although the user would. The try falls on each part of the 30 s.
        var waited = 0;
        for (var offset = 0; offset < 30; offset += 2)
        {
            (world, work) = Up();
            world.App.Settings.WaitForFreshCode = false;
            world.Pass(offset);
            Drop(world, work);
            world.Pass(5.5);
            if (work.Connection is Connection.WaitingForCode) waited++;
            world.Pass(6);
            That(work.IsUp, "it is not up again");
            var left = 30 - world.Service.Connects.Last().At.Second % 30;
            That(left > 5, $"a code was sent {left} s before its end");
        }
        That(waited is > 0 and < 6, $"it waited {waited} times");
    }

    private static void Restarts()
    {
        // The app ends in the middle of a try that has sent a code.
        var (world, work) = Up();
        Drop(world, work);
        world.Service.Connect = _ => new TaskCompletionSource<Reply>().Task;
        world.Pass(8);
        Same(2, Connects(world), "connects");
        That(world.Files.Contents.ContainsKey("reconnect.json"), "nothing is written down");
        world.Service.Reset();
        world.Service.Status = End(world, work, code: "connect_failed", wasUp: false);
        world.Restart();
        That(!world.Files.Contents.ContainsKey("reconnect.json"), "the note of the old app is still there");
        world.Actions.CheckService();
        world.Pass(3600);
        Same(2, Connects(world), "connects by itself after a restart");
        That(world.Find("Work").Connection is Connection.None, "it goes on after a restart");

        // While it waits, too.
        (world, work) = Up();
        Drop(world, work);
        world.Restart();
        world.Actions.CheckService();
        world.Network.State = FakeNetwork.Cable;
        world.Pass(3600);
        Same(1, Connects(world), "connects after a restart while it waited");

        // The code of the first sign-in still counts when the new app connects and loses the connection at once.
        (world, work) = Ready();
        world.Connect(work);
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        work = world.Find("Work");
        That(work.IsUp, "it is not found again");
        Drop(world, work);
        world.Pass(5.5);
        Same(1, Connects(world), "connects with the code of the old app");
        world.Pass(20);
        Same(2, Codes(world).Distinct().Count(), "codes");
    }

    private static void Unstable()
    {
        foreach (var isMoving in new[] { false, true })
        {
            var (world, work) = Up();
            for (var i = 0; i < 40 && !work.HasFailure; i++)
            {
                if (work.IsUp) world.Service.Status = End(world, work);
                // Neither does another network each time make it go on.
                if (isMoving) world.Network.State = i % 2 == 0 ? FakeNetwork.Cable : FakeNetwork.Home;
                world.Pass(10);
            }
            Stopped(work, StopReason.Unstable);
            Same(4, Connects(world), "sign-ins");
            Same(4, Codes(world).Distinct().Count(), "codes");
            world.Pass(3600);
            Same(4, Connects(world), "sign-ins later");
        }
    }

    private static void CodesInDoubt()
    {
        foreach (var isBack in new[] { true, false })
        {
            // The list is lost while connected. The clock may have been ahead when the first code was sent.
            var (world, work) = Ready();
            world.Connect(work);
            if (isBack) world.Time.ClockIsOff = TimeSpan.FromMinutes(-1);
            world.Files.Contents["used-codes"] = [1];
            world.Restart();
            world.Actions.CheckService();
            world.Loop.Settle();
            work = world.Find("Work");
            world.Pass(54);
            Drop(world, work);
            world.Pass(3600);
            Same(1, Codes(world).Count, "connects by itself");
            Stopped(work, StopReason.CodesInDoubt);
            // The user can, and days later it goes on by itself.
            world.Connect(work);
            world.Pass(4 * 24 * 3600);
            That(work.IsUp, "the user cannot connect");
            Drop(world, work);
            world.Pass(40);
            That(work.IsUp && Connects(world) == 3, "it never reconnects again");
        }
        // Without codes there is no doubt.
        {
            var (world, work) = Ready(secret: null);
            world.Files.Contents["used-codes"] = [1];
            world.Restart();
            work = world.Find("Work");
            world.Connect(work);
            world.Pass(600);
            Drop(world, work);
            world.Pass(12);
            That(work.IsUp, "a profile without codes is not followed");
        }
    }

    internal static ProfileState Restart(World world)
    {
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        var work = world.Find("Work");
        That(work.IsUp, $"it is not found again, but {work.Connection}");
        return work;
    }

    private static void UnstableRestart()
    {
        // At each connection, or only at the last one, right before it drops.
        foreach (var first in new[] { 1, 3 })
        {
            var (world, work) = Up();
            for (var i = 0; i < 12 && !work.HasFailure; i++)
            {
                if (Connects(world) > first) work = Restart(world);
                Drop(world, work);
                for (var j = 0; j < 200 && !work.IsUp && !work.HasFailure; j++) world.Pass(0.25);
            }
            Stopped(work, StopReason.Unstable);
            Same(4, Connects(world), "sign-ins");
        }

        // One that has held is a good one, also for the next app.
        {
            var (world, work) = Up();
            for (var i = 0; i < 6; i++)
            {
                Drop(world, work);
                world.Pass(40);
                That(work.IsUp, $"it is not up again, but {work.Connection}");
                world.Pass(130);
                work = Restart(world);
            }
            Same(7, Connects(world), "connects");
        }
    }

    private static void Found()
    {
        var (world, work) = Up();
        // In the form of the first versions, when there was one.
        var record = JsonNode.Parse(world.Files.Contents["session.json"])!.AsArray().Single()!.AsObject();
        record.Remove("IsUnwanted");
        record.Remove("Drops");
        Same("Profile Session SentAt", string.Join(' ', record.Select(field => field.Key)), "fields");
        world.Files.Contents["session.json"] = Encoding.UTF8.GetBytes(record.ToJsonString());
        work = Restart(world);
        Drop(world, work);
        world.Pass(12);
        That(work.IsUp && Connects(world) == 2, "it is not followed");

        // Not one that this app knows nothing of.
        (world, work) = Up();
        world.Files.Contents.Remove("session.json");
        work = Restart(world);
        work = Restart(world);
        Drop(world, work);
        world.Pass(3600);
        Same(1, Connects(world), "connects without a record");
        Stopped(work, StopReason.Unwanted);
    }

    private static void Held()
    {
        var (world, work) = Up();
        for (var i = 0; i < 6; i++)
        {
            Drop(world, work);
            That(work.Reconnect is { Try: 1 }, "it counts what was before");
            world.Pass(10);
            That(work.IsUp, "it is not up again");
            world.Pass(130);
        }
        Same(7, Connects(world), "connects");
    }

    // MARK: the user

    private static readonly (string Name, Action<World, ProfileState> Prepare)[] Phases =
    [
        ("waiting", (world, work) => Drop(world, work)),
        ("without a network", (world, work) => { world.Network.State = FakeNetwork.None; Drop(world, work); world.Pass(60); }),
        ("asking the service", (world, work) =>
        {
            Drop(world, work);
            world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
            world.Pass(5.5);
            That(work.Connection is Connection.Connecting, "no try is running");
        }),
        ("waiting for a code", WaitForCode)
    ];

    /// A try that has to wait for the next code, for a few seconds.
    private static void WaitForCode(World world, ProfileState work)
    {
        world.Pass((52 - world.Time.GetUtcNow().Second + 60) % 60 - 2);
        Drop(world, work);
        for (var i = 0; i < 40 && work.Connection is not Connection.WaitingForCode; i++) world.Pass(0.25);
        That(work.Connection is Connection.WaitingForCode, $"it does not wait for a code, but is {work.Connection}");
    }

    private static void UserWins()
    {
        foreach (var (phase, prepare) in Phases)
        foreach (var (what, act) in new (string, Action<World, ProfileState>)[]
        {
            ("disconnect", (world, work) => work.Act.Execute(null)),
            ("the switch in the tray", (world, work) => work.IsSwitchedOn = false),
            ("quit", (world, work) =>
            {
                world.Actions.Quit();
                (world.App.Dialog as QuitQuestion)?.Quit.Execute(null);
                world.Loop.Settle();
                That(world.Desktop.HasExited, "the app does not end");
            }),
            ("the switch in the editor", (world, work) => Switch(world, work, false)),
            ("delete", (world, work) => world.Actions.Delete(work, world.Actions.HeldBy(work))),
            ("Windows", (world, work) => world.Actions.WindowsEnds())
        })
        {
            var (world, work) = Up();
            prepare(world, work);
            var before = Connects(world);
            act(world, work);
            world.Loop.Settle();
            That(what == "delete" ? !world.App.Profiles.Contains(work) : work.Connection is Connection.None, $"{what} while {phase}: it is {work.Connection}");
            That(work.Reconnect == null && !world.Files.Contents.ContainsKey("reconnect.json"), $"{what} while {phase}: something is left");
            world.Service.AnswersStatus = null;
            world.Network.State = FakeNetwork.Cable;
            world.Pass(120);
            world.Sleep(3600);
            world.Actions.WokeUp();
            world.Pass(3600);
            Same(before, Connects(world), $"{what} while {phase}: connects");
        }

        // Another profile that connects meanwhile changes nothing for it.
        foreach (var (phase, prepare) in Phases.Take(2))
        {
            var (world, work) = Up();
            var lab = world.Add("Lab", secret: null);
            world.Service.Tunnels[lab.Id] = new("10.9.0.6", ["10.9.0.0/24"], [], []);
            prepare(world, work);
            world.Connect(lab);
            That(lab.IsUp && work.IsActive && !world.App.HasDialog, $"while {phase}: it is {work.Connection}, and the other one {lab.Connection}");
            world.Network.State = FakeNetwork.Cable;
            world.Pass(3600);
            That(lab.IsUp && work.IsUp, $"while {phase}: it is {work.Connection}, and the other one {lab.Connection}");
            Same(3, Connects(world), $"while {phase}: connects");
        }
    }

    private static void NoLateConnect()
    {
        foreach (var isSwitch in new[] { false, true })
        {
            var (world, work) = Up();
            var lab = world.Add("Lab", secret: null);
            Drop(world, work);
            var reply = new TaskCompletionSource<Reply>();
            world.Service.Connect = request =>
            {
                if (request.ProfileId != work.Id) return Task.FromResult(world.Service.Put(FakeService.Connected with { ProfileId = request.ProfileId }));
                world.Service.Status = new("connecting", ProfileId: work.Id);
                return reply.Task;
            };
            world.Service.Disconnect = () =>
            {
                reply.TrySetResult(new("disconnected", null, true, Reason: Reasons.Requested));
                world.Service.Status = new("disconnected", Reason: Reasons.Requested);
                return Task.FromResult(world.Service.Status);
            };
            for (var i = 0; i < 60 && Connects(world) < 2; i++) world.Pass(0.25);
            That(work.Connection is Connection.Connecting && work.Reconnect != null, "no try is running");
            if (isSwitch) world.Actions.Connect(lab, instead: [work]);
            else work.Act.Execute(null);
            world.Loop.Settle();
            world.Pass(1);
            That(work.Connection is Connection.None && lab.IsUp == isSwitch, $"it is {work.Connection}");
            That(world.Service.Ops.Contains("disconnect"), "the service was not told");
            world.Pass(3600);
            Same(isSwitch ? 3 : 2, Connects(world), "connects");
        }
    }

    private static void Unconfirmed()
    {
        var (world, work) = Up();
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Disconnect(work);
        world.Pass(30);
        That(work.IsUp, "it is over");
        Drop(world, work);
        world.Pass(3600);
        Same(1, Connects(world), "connects");
        Stopped(work, StopReason.Unwanted);
    }

    private static void UnconfirmedRestart()
    {
        // The service did not confirm it, or the app was gone before there was an answer.
        foreach (var hasAnswer in new[] { true, false })
        {
            var (world, work) = Up();
            world.Service.Disconnect = () => hasAnswer ? Task.FromException<Reply>(new ServiceFailure(null, true)) : new TaskCompletionSource<Reply>().Task;
            world.Disconnect(work);
            if (hasAnswer) world.Pass(30);
            for (var i = 0; i < 2; i++) work = Restart(world);
            Drop(world, work);
            world.Pass(3600);
            Same(1, Connects(world), "connects");
            Stopped(work, StopReason.Unwanted);
            // The next one is wanted.
            world.Service.Reset();
            world.Connect(work);
            world.Pass(600);
            Drop(world, work);
            world.Pass(12);
            That(work.IsUp && Connects(world) == 3, "it never reconnects again");
        }

        // A profile that does not reconnect says nothing of it.
        {
            var world = new World();
            var work = world.Add();
            world.Connect(work);
            world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
            world.Disconnect(work);
            world.Pass(30);
            Drop(world, work);
            Stopped(work, null);
        }
    }

    private static void WindowsEnds()
    {
        var (world, work) = Up();
        world.Actions.WindowsEnds();
        // What Windows takes down on the way.
        Drop(world, work);
        world.Pass(50);
        Same(1, Connects(world), "connects while Windows ends");
        // Something kept Windows from it. The next drop is one like any other.
        (world, work) = Up();
        world.Actions.WindowsEnds();
        world.Pass(120);
        Drop(world, work);
        world.Pass(10);
        That(work.IsUp && Connects(world) == 2, "it never reconnects again");
    }

    // MARK: the network and sleep

    private static void Offline()
    {
        var (world, work) = Up();
        world.Network.State = FakeNetwork.None;
        Drop(world, work, Reasons.RouteLost);
        That(work.Connection is Connection.Reconnecting { Seconds: null }, $"it is {work.Connection}");
        Same(Texts.NoticeReconnectingOffline, world.Desktop.Notices.Single().Text, "notification");
        world.Pass(3 * 3600);
        Same(1, Connects(world), "connects without a network");
        That(work.Connection is Connection.Reconnecting { Seconds: null }, "it has given up");
        world.Network.State = FakeNetwork.Home;
        world.Pass(1.5);
        Same(1, Connects(world), "connects at once");
        world.Pass(8);
        That(work.IsUp, "it is not up again");

        // One that goes away while it waits.
        (world, work) = Up();
        Drop(world, work);
        world.Pass(1);
        world.Network.State = FakeNetwork.None;
        world.Pass(600);
        Same(1, Connects(world), "connects after the network went away");
        // Not known yet is not there.
        world.Network.State = null;
        world.Pass(60);
        Same(1, Connects(world), "connects while nothing is known");
    }

    private static void OtherNetwork()
    {
        var (world, work) = Up();
        NoAnswer(world, work);
        Drop(world, work);
        world.Pass(100);
        That(work.Reconnect!.Try > 2, "too few tries");
        var before = Connects(world);
        world.Network.State = FakeNetwork.Cable;
        world.Pass(0.5);
        That(work.Reconnect is { Try: 1 } && work.Connection is Connection.Reconnecting { Seconds: 2 }, $"it goes on with try {work.Reconnect!.Try}, {work.Connection}");
        world.Service.Reset();
        world.Pass(8);
        That(work.IsUp && Connects(world) == before + 1, "it does not connect on the other network");
    }

    private static void Steps()
    {
        var (world, work) = Up();
        world.Network.State = FakeNetwork.None;
        Drop(world, work);
        NoAnswer(world, work);
        for (var i = 0; i < 6; i++)
        {
            world.Network.State = new(i % 3 != 2, $"step {i}");
            world.Pass(1);
        }
        world.Network.State = FakeNetwork.Home;
        world.Pass(1.5);
        Same(1, Connects(world), "connects before the network has settled");
        world.Pass(8);
        Same(2, Connects(world), "connects after it");
    }

    private static void Sleeps()
    {
        // The connection is lost during sleep, or on waking up; the network is there at once, or later.
        foreach (var isLate in new[] { false, true })
        {
            var (world, work) = Up();
            if (isLate) world.Network.State = FakeNetwork.None;
            world.Service.Status = End(world, work);
            world.Sleep(9 * 3600);
            world.Pass(29);
            Same(1, Connects(world), "connects at once");
            if (isLate)
            {
                world.Pass(120);
                Same(1, Connects(world), "connects without a network");
                world.Network.State = FakeNetwork.Home;
            }
            world.Pass(12);
            That(work.IsUp, $"it is not up again, but {work.Connection}");
            world.Pass(3600);
            Same(2, Connects(world), "connects");
        }

        // It was waiting already, with most of its tries used.
        {
            var (world, work) = Up();
            NoAnswer(world, work);
            Drop(world, work);
            world.Pass(200);
            var before = Connects(world);
            world.Sleep(12 * 3600);
            Same(before, Connects(world), "connects in the moment of waking up");
            That(work.Reconnect is { Try: 1 }, "it does not count from zero");
            world.Service.Reset();
            world.Pass(40);
            That(work.IsUp && Connects(world) == before + 1, "it is not up after waking");
        }
    }

    private static void TwoReports()
    {
        var (world, work) = Up();
        NoAnswer(world, work);
        Drop(world, work);
        world.Pass(1);
        world.Network.State = FakeNetwork.None;
        world.Sleep(3600);
        // The clock stood still, Windows says it twice, and the network comes a moment later.
        world.Actions.WokeUp();
        world.Pass(0.5);
        world.Actions.WokeUp();
        world.Network.State = FakeNetwork.Cable;
        world.Pass(1);
        world.Actions.WokeUp();
        world.Pass(1);
        That(work.Reconnect is { Try: 1 } && Connects(world) == 1, "a try begins before the networks are back");
        world.Pass(27);
        That(work.Reconnect is { Try: 1 } && Connects(world) == 1, "a try begins 29.5 s after waking up");
        for (var i = 0; i < 40 && Connects(world) < 2; i++) world.Pass(0.25);
        Same(2, Connects(world), "connects for all of it");
    }

    private static void BeforeSleep()
    {
        var (world, work) = Up();
        Drop(world, work);
        world.Pass(4);
        world.Actions.FallsAsleep();
        world.Pass(5);
        Same(1, Connects(world), "connects while it falls asleep");
        world.Sleep(3600);
        world.Actions.WokeUp();
        world.Pass(45);
        That(work.IsUp && Connects(world) == 2, "it is not up after waking");
        // It did not sleep after all, or not for long, and Windows says so or not.
        foreach (var isTold in new[] { true, false })
        {
            (world, work) = Up();
            Drop(world, work);
            world.Actions.FallsAsleep();
            world.Pass(210);
            Same(1, Connects(world), "connects while Windows says that it sleeps");
            if (isTold) world.Actions.WokeUp();
            world.Pass(isTold ? 45 : 140);
            That(work.IsUp, "it waits for a sleep that never came");
        }
    }

    private static void WakesForAMoment()
    {
        // The drop comes 16 s after Windows has said that it sleeps. Then the app stands still, and runs for some seconds in between.
        var (world, work) = Up();
        world.Actions.FallsAsleep();
        world.Pass(14);
        Drop(world, work);
        for (var i = 0; i < 30; i++)
        {
            world.Pass(50);
            world.Sleep(868);
        }
        Same(1, Connects(world), "connects while the PC sleeps");
        That(work.Activity.Count(entry => entry.Text == Texts.ActivityWokeUp) == 0, "it says that the PC woke up");
        world.Actions.WokeUp();
        world.Pass(45);
        That(work.IsUp && Connects(world) == 2, "it is not up after waking");

        // Windows has said nothing. A moment is too short for a try.
        (world, work) = Up();
        world.Service.Status = End(world, work);
        for (var i = 0; i < 30; i++)
        {
            world.Sleep(868);
            world.Pass(25);
        }
        Same(1, Connects(world), "connects in a moment between two sleeps");
        world.Pass(20);
        That(work.IsUp && Connects(world) == 2, "it is not up after the last sleep");

        // It wakes up right after another waking up.
        (world, work) = Up();
        Drop(world, work);
        world.Actions.WokeUp();
        world.Pass(5);
        world.Actions.FallsAsleep();
        world.Pass(5);
        world.Actions.WokeUp();
        world.Pass(45);
        That(work.IsUp, "the second waking up is taken for the first");
    }

    /// A real laptop, 2026-12-23. Starting OpenVPN and hearing that it finds no name or gets no answer takes a second at least.
    private static void Measured()
    {
        foreach (var isSleep in new[] { true, false })
        foreach (var failure in new[] { 1.0, 2, 6, 10 })
        foreach (var gateway in isSleep ? new[] { 0, 5, 12, 22 } : [0])
        {
            var what = $"{(isSleep ? "sleep" : "another Wi-Fi")}, a failure takes {failure} s, a gateway after {gateway} s";
            var (world, work) = Up();
            // Found from then on, but for one more failure.
            var (found, steady) = isSleep ? (42, 46) : (22, 30);
            DateTimeOffset start = default;
            double Since() => (world.Time.GetUtcNow() - start).TotalSeconds;
            var usual = world.Service.Connect;
            world.Service.Connect = request => Since() >= steady ? usual(request) : Fails();
            async Task<Reply> Fails()
            {
                // The sign-in checks have shown that such a hole does not leave a sign-in in doubt.
                await Task.Delay(TimeSpan.FromSeconds(failure), world.Time);
                return world.Service.Status = End(world, work, Reasons.OpenVpnExited, "connect_failed", wasUp: false, sent: false);
            }
            if (isSleep)
            {
                world.Actions.FallsAsleep();
                world.Pass(14);
                Drop(world, work);
                world.Network.State = FakeNetwork.None;
                world.Sleep(868);
                start = world.Time.GetUtcNow();
                world.Actions.WokeUp();
                world.Pass(gateway);
                world.Network.State = FakeNetwork.Home;
            }
            else
            {
                start = world.Time.GetUtcNow();
                world.Network.State = FakeNetwork.Cable;
                world.Pass(9);
                Drop(world, work);
            }
            for (var i = 0; i < 1000 && !work.IsUp && !work.HasFailure; i++) world.Pass(0.25);
            That(work.IsUp, $"{what}: it is {work.Connection}");
            That(Since() < steady + 25 && Connects(world) <= 4, $"{what}: up after {Since()} s, {Connects(world) - 1} tries");
        }
    }

    private static void TimeOfTheEnd()
    {
        // When the line says that it was, in seconds from the service's time.
        double End(World world, ProfileState work, double ago, double slept)
        {
            var at = world.Time.GetUtcNow().AddSeconds(slept - ago);
            world.Service.Status = ReconnectChecks.End(world, work) with { LastEnd = ReconnectChecks.End(world, work).LastEnd! with { At = at } };
            world.Sleep(slept);
            world.Pass(2.25);
            That(!work.IsUp, "the drop was not noticed");
            That(work.Activity.Zip(work.Activity.Skip(1)).All(two => two.First.At <= two.Second.At), "the list is out of order");
            var line = work.Activity.Last(entry => entry.Text.StartsWith(Texts.ActivityDropped[..10]));
            return (line.At - at).TotalSeconds;
        }
        var (world, work) = Up();
        Same(0.0, End(world, work, 62, 62), "it learned of it when the PC woke up");
        // From before the last line, or from a clock that was ahead.
        (world, work) = Up();
        var last = work.Activity[^1].At;
        End(world, work, 5000, 62);
        Same(last, work.Activity.Last(entry => entry.Text.StartsWith(Texts.ActivityDropped[..10])).At, "an end before the last line");
        (world, work) = Up();
        That(End(world, work, -500, 62) is < -490 and >= -500, "an end that is still to come");
    }

    private static void SleptInTry()
    {
        var (world, work) = Up();
        Drop(world, work);
        (world.Service.Connect, world.Service.BeginsLate) = (_ => new TaskCompletionSource<Reply>().Task, true);
        for (var i = 0; i < 60 && Connects(world) < 2; i++) world.Pass(0.25);
        world.Sleep(3600);
        world.Pass(3600);
        Same(2, Connects(world), "connects");
        Stopped(work, StopReason.InDoubt);
    }

    // MARK: what the service has

    private static void TakesWhatIsThere()
    {
        // Of another program, at the look before the try, and in the moment after it.
        foreach (var isLate in new[] { false, true })
        {
            var (world, work) = Up();
            Drop(world, work);
            var there = FakeService.Connected with { ProfileId = work.Id, SessionId = "of another", Since = world.Time.GetUtcNow() };
            if (!isLate) world.Service.Status = there;
            else world.Service.Connect = _ => { world.Service.Status = there; return Task.FromResult(new Reply("already_connected")); };
            world.Pass(12);
            That(work.IsUp, $"it is {work.Connection}");
            Same(isLate ? 2 : 1, Connects(world), "connects");
            That(!world.Service.Ops.Contains("disconnect"), "it ended a connection");
            // Nobody has asked this app for that one.
            Drop(world, work);
            world.Pass(3600);
            Stopped(work, StopReason.Unwanted);
            Same(isLate ? 2 : 1, Connects(world), "connects after the drop of the other one");
        }
    }

    private static void LeavesOthers()
    {
        foreach (var code in new[] { null, "full_tunnel_conflict", "address_conflict", "too_many_connections" })
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Service.Put(FakeService.Connected with { ProfileId = "other", Since = world.Time.GetUtcNow(), Tunnel = new("10.9.0.6", ["10.9.0.0/24"], [], []) });
            if (code != null) world.Service.AnswerConnect(new(code));
            world.Pass(3600);
            if (code == null) That(work.IsUp, $"it is {work.Connection}");
            else Stopped(work, StopReason.OtherConnection, code);
            Same(2, Connects(world), "connects");
            That(world.Service.Of("other") != null && !world.Service.Ops.Contains("disconnect"), "it ended a connection");
        }
    }

    /// What the service can know of a program that connected for the same user since the drop, and what follows. An older one does not name its profile.
    private static readonly (string What, Func<World, ProfileState, Reply> Make, StopReason? Reason)[] News =
    [
        ("refused", (world, work) => End(world, work, null, "sign_in_refused", wasUp: false), StopReason.Refused),
        ("refused, unnamed", (_, _) => new("sign_in_refused", "AUTH_FAILED", true), StopReason.Refused),
        ("in doubt", (world, work) => End(world, work, Reasons.Timeout, "connect_failed", wasUp: false), StopReason.InDoubt),
        ("in doubt, unnamed", (_, _) => new("connect_failed", null, true, Reason: Reasons.Timeout), StopReason.InDoubt),
        ("up and ended, unnamed", (_, _) => new("disconnected", null, true, Reason: Reasons.Requested), StopReason.InDoubt),
        ("up and lost", (world, work) => End(world, work, Reasons.ServerLost), StopReason.NotLost),
        ("ended by the user", (world, work) => End(world, work, Reasons.Requested), StopReason.NotLost),
        ("the same end, with less said of it", (world, _) => { world.Service.CutsDetails = true; return world.Service.Status; }, null),
        ("another profile", (world, _) => new("disconnected", null, true, Reason: Reasons.Requested,
            LastEnd: new("other", world.Time.GetUtcNow(), "disconnected", Reasons.Requested, 900, true)), null),
        // Nobody signed in. But what came before it is not known.
        ("not sent", (world, work) => End(world, work, Reasons.OpenVpnExited, "connect_failed", wasUp: false, sent: false), StopReason.Unwanted),
        ("not sent, unnamed", (_, _) => new("connect_failed", null, Reason: Reasons.OpenVpnExited), null)
    ];

    private static void Meanwhile() => Meanwhile((world, work) => { Drop(world, work); world.Pass(1); }, TimeSpan.Zero);
    private static void MeanwhileClockBack() => Meanwhile((world, work) => { Drop(world, work); world.Pass(1); }, TimeSpan.FromMinutes(-5));
    private static void MeanwhileWaiting() => Meanwhile(WaitForCode, TimeSpan.Zero);

    private static void Meanwhile(Action<World, ProfileState> prepare, TimeSpan clock)
    {
        foreach (var (what, make, reason) in News)
        {
            var (world, work) = Up();
            prepare(world, work);
            world.Time.ClockIsOff = clock;
            world.Service.Status = make(world, work);
            world.Pass(60);
            Same(reason == null ? 2 : 1, Connects(world), $"{what}: connects");
            if (reason == null) That(work.IsUp, $"{what}: it is {work.Connection}");
            else Stopped(work, reason, what);
            That(work.Failure?.Message.StartsWith(' ') != true, $"{what}: {work.Failure?.Message}");
            That(!world.Service.Ops.Contains("disconnect"), $"{what}: it ended a connection");
        }
    }

    private static void CodeWithoutNetwork()
    {
        var (world, work) = Up();
        WaitForCode(world, work);
        world.Network.State = FakeNetwork.None;
        world.Pass(600);
        Same(1, Connects(world), "connects without a network");
        That(work.Connection is Connection.Reconnecting { Seconds: null } && work.Reconnect is { Try: 1 }, $"it is {work.Connection}, try {work.Reconnect?.Try}");
        world.Network.State = FakeNetwork.Cable;
        world.Pass(1.5);
        Same(1, Connects(world), "connects at once");
        world.Pass(12);
        That(work.IsUp && Connects(world) == 2, "it is not up again");

        // It changes right before the code comes, and nothing has told the app yet.
        (world, work) = Up();
        WaitForCode(world, work);
        var seconds = ((Connection.WaitingForCode)work.Connection).Seconds;
        while (work.Connection is Connection.WaitingForCode { Seconds: > 1 }) world.Pass(0.25);
        That(seconds > 1, "there was nothing to wait for");
        world.Network.State = FakeNetwork.Cable;
        var changed = world.Time.GetUtcNow();
        world.Pass(15);
        That(work.IsUp && (world.Service.Connects.Last().At - changed).TotalSeconds >= 2, "it does not wait until the network has settled");
    }

    private static void CodeAfterSleep()
    {
        var (world, work) = Up();
        WaitForCode(world, work);
        world.Sleep(3600);
        Same(1, Connects(world), "connects in the moment of waking up");
        world.Pass(29);
        Same(1, Connects(world), "connects before the networks are back");
        world.Pass(35);
        That(work.IsUp && Connects(world) == 2, "it is not up after waking");

        // Windows says that it is about to sleep, and the code comes before it does.
        (world, work) = Up();
        WaitForCode(world, work);
        world.Actions.FallsAsleep();
        world.Pass(15);
        Same(1, Connects(world), "connects while it falls asleep");
    }

    private static void ServiceComesBack()
    {
        var (world, work) = Up();
        world.Service.Fail(ServiceState.NotRunning);
        world.Pass(5);
        That(work.Connection is Connection.Reconnecting, $"it is {work.Connection}");
        world.Pass(20);
        Same(1, Connects(world), "connects without the service");
        world.Service.Reset();
        world.Service.Status = new("disconnected");
        world.Pass(60);
        That(work.IsUp && Connects(world) == 2, "it does not connect when the service is back");

        // It started again so fast that nobody saw it gone.
        (world, work) = Up();
        world.Service.Status = new("disconnected");
        world.Pass(12);
        That(work.IsUp && Connects(world) == 2, "a service that started again is not followed");
    }

    private static void LostReply()
    {
        foreach (var (what, id, isUp) in new[] { ("nothing", null, false), ("another program's", "other", false), ("its own", "work", true) })
        {
            var (world, work) = Up();
            Same("work", work.Id, "the profile");
            Drop(world, work);
            world.Service.Connect = _ =>
            {
                if (id != null) world.Service.Status = FakeService.Connected with { ProfileId = id, Since = world.Time.GetUtcNow() };
                return Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true));
            };
            world.Pass(20);
            Same("connect connect", string.Join(' ', world.Service.Ops.Where(op => op != "status")), $"{what}: requests");
            if (isUp) That(work.IsUp, $"{what}: it is {work.Connection}");
            else Stopped(work, StopReason.InDoubt, what);
        }

        // The service had not begun when it was asked first.
        {
            var (world, work) = Up();
            Drop(world, work);
            world.Service.Connect = _ => Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true));
            for (var i = 0; i < 60 && Connects(world) < 2; i++) world.Pass(0.25);
            world.Service.Status = FakeService.Connected with { ProfileId = work.Id, Since = world.Time.GetUtcNow() };
            world.Pass(5);
            That(work.IsUp, $"it is {work.Connection}");
        }
    }

    private static void CancelLeavesOthers()
    {
        foreach (var isLost in new[] { false, true })
        {
            var (world, work) = Up();
            Drop(world, work);
            var reply = new TaskCompletionSource<Reply>();
            world.Service.Connect = _ =>
            {
                world.Service.Status = FakeService.Connected with { ProfileId = "other", Since = world.Time.GetUtcNow() };
                return reply.Task;
            };
            for (var i = 0; i < 60 && Connects(world) < 2; i++) world.Pass(0.25);
            world.Disconnect(work);
            world.Pass(1);
            if (isLost) reply.SetException(new ServiceFailure(null, mayHaveSent: true));
            else reply.SetResult(new("already_connected"));
            world.Pass(10);
            That(work.Connection is Connection.None, $"it is {work.Connection}");
            That(world.Service.Of("other") != null, "it ended a connection of another profile");
            Same(2, Connects(world), "connects");
        }
    }

    // MARK: what is said

    private static void Moved()
    {
        foreach (var reason in new[] { Reasons.ServerLost, Reasons.RouteLost })
        foreach (var reconnects in new[] { true, false })
        {
            // OpenVPN's word is for the service's log and the IT team.
            (World, ProfileState) Lose(NetworkState? next, double after)
            {
                var (world, work) = Up();
                if (!reconnects) Switch(world, work, false);
                if (next != null) world.Network.State = next;
                world.Pass(after);
                world.Service.Status = End(world, work, reason) with { Detail = "connection-reset" };
                world.Pass(2.25);
                That(!work.IsUp, "the drop was not noticed");
                return (world, work);
            }
            static string Said(ProfileState work) => string.Join(" | ", work.Activity.Select(entry => entry.Text)) + $" | {work.Failure?.Message} | {work.LastLine}";
            var usual = Texts.ResourceManager.GetString("Detail_" + reason)!;

            // The network came back before the drop was noticed, or is still away.
            foreach (var next in new[] { FakeNetwork.Cable, FakeNetwork.None })
            {
                var (world, work) = Lose(next, 60);
                That(Said(work).Contains(Texts.DetailNetworkChanged) && !Said(work).Contains(usual) && !Said(work).Contains("connection-reset"), Said(work));
                if (reconnects) That(work.LastLine!.EndsWith(Texts.DetailNetworkChanged), work.LastLine!);
                else
                {
                    world.Actions.CopyDetails(work);
                    That(world.Clipboard.Text!.Contains($"{Texts.DetailNetworkChanged} (connection-reset)"), world.Clipboard.Text!);
                }
                // The command keeps the service's word.
                Same(reason, (string?)CommandChecks.Json(world)[0]!["last_end"]!["reason"], "the command");
            }
            // No change, or one that is long ago.
            foreach (var (_, work) in new[] { Lose(null, 1), Lose(FakeNetwork.Cable, 600) })
                That(!Said(work).Contains(Texts.DetailNetworkChanged) && Said(work).Contains(usual) && !Said(work).Contains("connection-reset"), Said(work));
        }
    }

    private static void Words()
    {
        var (world, work) = Up();
        Drop(world, work);
        Same("Reconnecting in 5 s · 1 of 10", work.RowStatus, "row");
        Same("Reconnecting in 5 s · try 1 of 10", work.LongStatus, "page");
        Same("Reconnecting, try 1 of 10", work.Announced, "for a screen reader");
        Same(("Reconnecting to Work", "PassTunnel, reconnecting to Work"), (world.App.TrayStatus, world.App.TrayTip), "tray");
        That(work.LastLine!.EndsWith("the server no longer answers"), "it does not say why");
        Same((Texts.Cancel, false), (work.ActionText, work.IsMainAction), "button");
        Same((Texts.NoticeDropped.Replace("{0}", "Work"), Texts.NoticeReconnectingCode), (world.Desktop.Notices.Last().Title, world.Desktop.Notices.Last().Text), "notification");
        world.Pass(2);
        Same("Reconnecting in 3 s · 1 of 10", work.RowStatus, "row a little later");
        world.Network.State = FakeNetwork.None;
        world.Pass(0.25);
        Same((Texts.ReconnectRowOffline, Texts.ReconnectLongOffline), (work.RowStatus, work.LongStatus), "without a network");
        world.Network.State = FakeNetwork.Home;
        world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
        world.Pass(3);
        Same(("Reconnecting · 1 of 10", "Reconnecting to vpn.example.com:1194 · try 1 of 10"), (work.RowStatus, work.LongStatus), "a try");
        Same("PassTunnel, reconnecting to Work", world.App.TrayTip, "tray during a try");
        world.Disconnect(work);
        Same("PassTunnel, not connected", world.App.TrayTip, "tray after a cancel");

        (world, work) = Up();
        Drop(world, work);
        world.Service.AnswerConnect(new("sign_in_refused", "AUTH_FAILED", true));
        world.Pass(12);
        Same(("Could not reconnect Work", Texts.StoppedRefused), (world.Desktop.Notices.Last().Title, world.Desktop.Notices.Last().Text), "notification");
        That(work.Failure!.Message.Contains("won’t get locked"), "the page does not say why");

        // Each reason has words, and those of the page and the notification are the same.
        foreach (var reason in Enum.GetValues<StopReason>())
        {
            work.Connection = new Connection.Failed(new(FailureKind.Dropped, Reason: "a reason", Stopped: reason));
            That(work.Failure!.Message.EndsWith(FailureCard.WhyStopped(reason)) && !work.Failure.Message.Contains(Texts.DroppedStays), $"{reason}: {work.Failure.Message}");
            Same(FailureCard.WhyStopped(reason), Notice.NotReconnected(work).Text, "notification");
        }

        // Without the setting there is silence, also while the window is hidden.
        foreach (var isVisible in new[] { true, false })
        {
            (world, work) = Up();
            world.App.Settings.NotifyOnDrop = false;
            world.Desktop.IsWindowVisible = isVisible;
            Drop(world, work);
            world.Pass(12);
            That(work.IsUp && world.Desktop.Notices.Count == 0, "it notifies all the same");
            Drop(world, work);
            world.Service.AnswerConnect(new("sign_in_refused", null, true));
            world.Pass(40);
            Stopped(work, StopReason.Refused);
            Same(0, world.Desktop.Notices.Count, "notifications after it gave up");
        }
        // A profile without codes has none that is fresh.
        (world, work) = Up(secret: null);
        Drop(world, work);
        Same(Texts.NoticeReconnecting, world.Desktop.Notices.Single().Text, "notification without a code");
    }

    private static void Command()
    {
        var (world, work) = Up();
        var other = world.Add("Other");
        JsonNode Row() => CommandChecks.Json(world)[0]!;
        string Text() => CommandChecks.Run(world, 0, "status").Split('\n')[0];
        Same((true, false), ((bool)Row()["auto_reconnect"]!, (bool)CommandChecks.Json(world, "list")[1]!["auto_reconnect"]!), "the switch");
        That(Row()["reconnect"] == null && Row()["tries"] == null, "it reconnects while connected");

        NoAnswer(world, work);
        Drop(world, work);
        var row = Row();
        Same("disconnected", (string?)row["state"], "state");
        Same(("waiting", 1, 10, 0), ((string?)row["reconnect"]!["phase"], (int)row["reconnect"]!["attempt"]!, (int)row["reconnect"]!["of"]!, (int)row["tries"]!), "while it waits");
        var next = world.Time.GetUtcNow().AddSeconds(5);
        That(Math.Abs((DateTimeOffset.Parse((string)row["next_try_at"]!) - next).TotalSeconds) < 2, "when the next one is");
        That(Text().Contains($"reconnecting, try 1 of 10 at {(string)row["next_try_at"]!}"), Text());
        foreach (var off in new[] { TimeSpan.FromHours(-3), TimeSpan.Zero })
        {
            world.Time.ClockIsOff = off;
            world.Pass(0.25);
            next = world.Time.GetUtcNow().AddSeconds(5);
            That(Math.Abs((DateTimeOffset.Parse((string)Row()["next_try_at"]!) - next).TotalSeconds) < 2, $"when the next one is, with a clock that is {off} off: {Text()}");
        }
        world.Pass(12);
        Same((2, 1), ((int)Row()["reconnect"]!["attempt"]!, (int)Row()["tries"]!), "after one that failed");

        world.Network.State = FakeNetwork.None;
        world.Pass(1);
        row = Row();
        That((string?)row["reconnect"]!["phase"] == "no_network" && row["next_try_at"] == null && Text().Contains("reconnecting when there is a network"), "without a network");

        world.Network.State = FakeNetwork.Home;
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => { world.Service.Status = new("connecting", ProfileId: work.Id); return reply.Task; };
        world.Pass(9);
        row = Row();
        That((string?)row["state"] == "connecting" && (string?)row["reconnect"]!["phase"] == "connecting" && row["next_try_at"] == null && Text().Contains("try 1 of 10 now"), $"a try: {Text()}");

        world.Service.Status = End(world, work, null, "sign_in_refused", wasUp: false);
        reply.SetResult(world.Service.Status);
        world.Loop.Settle();
        row = Row();
        Same(("stopped", "sign_in_refused", "disconnected"), ((string?)row["reconnect"]!["phase"], (string?)row["reconnect"]!["reason"], (string?)row["state"]), "after it gave up");
        That(row["reconnect"]!["stopped_at"] != null && row["tries"] == null && Text().Contains("stopped reconnecting") && Text().Contains("(sign_in_refused)"), Text());
        world.Service.Reset();
        world.Service.Status = new("disconnected");
        world.Pass(31);
        world.Connect(work);
        That(Row()["reconnect"] == null, "it is said beside a new connection");
        That(!world.Files.Contents.ContainsKey("reconnect.json"), "the note stays");
        Same(null, CommandChecks.Json(world)[1]!["reconnect"], "another profile");
        That(!other.IsActive, "the other one");
        // While a try waits for its code, nothing has begun, and the window says the same.
        {
            (world, work) = Up();
            WaitForCode(world, work);
            world.Pass(0.5);
            row = Row();
            var seconds = ((Connection.WaitingForCode)work.Connection).Seconds;
            Same(("disconnected", "waiting", 1, 0), ((string?)row["state"], (string?)row["reconnect"]!["phase"], (int)row["reconnect"]!["attempt"]!, (int)row["tries"]!), "while it waits for a code");
            That(Math.Abs((DateTimeOffset.Parse((string)row["next_try_at"]!) - world.Time.GetUtcNow()).TotalSeconds - seconds) < 2, $"when the code comes: {Text()}, {seconds} s");
        }

        // What a program can read is said once and for all.
        Same(
            "tries_used sign_in_refused sign_in_in_doubt sign_in_expired unstable in_use not_lost no_use unwanted codes_in_doubt needs_confirmation",
            string.Join(' ', Enum.GetValues<StopReason>().Select(Reconnector.WordOf)), "words");
    }

    private static void DeadApp()
    {
        var (world, work) = Up();
        Drop(world, work);
        That(CommandChecks.Json(world)[0]!["reconnect"] != null, "it is not said");
        var record = ReconnectRecord.Load(world.Files).Single();
        void Save(ReconnectRecord one) => ReconnectRecord.Save(world.Files, [one]);
        // The number belongs to another program now, or to none.
        foreach (var dead in new[] { record with { Started = record.Started.AddMinutes(-3) }, record with { Process = int.MaxValue } })
        {
            Save(dead);
            var row = CommandChecks.Json(world)[0]!;
            That(row["reconnect"] == null && row["next_try_at"] == null && row["tries"] == null, "an app that has ended reconnects");
            // Nor what it said when it gave up.
            Save(dead with { Phase = ReconnectRecord.GaveUp, Stopped = "tries_used", StoppedAt = Start });
            That(CommandChecks.Json(world)[0]!["reconnect"] == null, "an app that has ended has given up");
        }
        // What the service has of the same profile counts more, and another connection nothing.
        Save(record);
        world.Add("Other");
        world.Service.Status = FakeService.Connected with { ProfileId = "other", Since = Start };
        That(CommandChecks.Json(world)[0]!["reconnect"] != null, "it is not said beside another connection");
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = Start });
        That(CommandChecks.Json(world)[0]!["reconnect"] == null, "it is said of a connection that is up");
        world.Files.Contents["reconnect.json"] = [1, 2, 3];
        CommandChecks.Json(world);
    }

    private static void RealNetwork()
    {
        using var network = new Windows.WindowsNetwork();
        That(SpinWait.SpinUntil(() => network.State != null, 15_000), "nothing is known after 15 s");
        Same(network.State, network.State, "the same network twice");
    }
}
