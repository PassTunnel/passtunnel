using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The order of a connect: what is looked at before something ends, goes to a server or uses up a code, and what changes meanwhile.
internal static partial class AnyConnectChecks
{
    public static IReadOnlyList<(string, Action)> Order { get; } =
    [
        ("anyconnect: a yes to the end of one connection is no yes for the next", EndsWhatWasAgreed),
        ("anyconnect: others are only given up when it can come up", RoundsGoOn),
        ("anyconnect: what came while the program started stops the password", LooksBeforePassword),
        ("anyconnect: and what came before a code stops the code", LooksBeforeCode),
        ("anyconnect: a service that hangs then is not waited for", LooksBriefly),
        ("anyconnect: a cancel in any moment is the end of what is sent", CancelsAnywhere),
        ("anyconnect: this app keeps the last place for a sign-in that goes on", KeepsPlace),
        ("anyconnect: a code that reached nobody is free, whatever is said of another", LostCode),
        ("anyconnect: a code that gets old while it is written down is free", OldWhenWrittenDown),
        ("anyconnect: the question before a connect names server and user", AsksForWhom),
        ("anyconnect: after a restart the page has the server of the connection", FoundWithServer),
        ("anyconnect: networks of another server are not remembered", NetworksOfAnother),
        ("anyconnect: what changed since is for the next connect", ReceivesNext),
        ("anyconnect: sent is what is sent, also a code without the password", SentCodeOnly),
        ("anyconnect: the end in the middle of a sign-in is told as it is", SentBefore),
        ("anyconnect: one that is found interrupted is not said to be connected", FoundBroken),
        ("anyconnect: an unclear question gets a code only from the user", Unclear),
        ("anyconnect: and none by itself", UnclearAlone),
        ("anyconnect: ten questions are ten answers of the user", TenQuestions),
        ("anyconnect: a name that cannot be freed is not used again", KeptRecord),
        ("anyconnect: a wrong server name from before is said, and can be put right", SavedHost),
        ("anyconnect: what an old card offers is gone", StaleCard)
    ];

    // MARK: helpers

    /// Something happens in the moment in which the service is asked: it is in that answer already.
    /// <param name="skip">So many answers are as usual before that.</param>
    private static void AtLook(World world, Action change, int skip = 0) => world.Service.AnswersStatus = () =>
    {
        world.Service.AnswersStatus = null;
        if (skip > 0) AtLook(world, change, skip - 1);
        else change();
        return Task.FromResult(world.Service.Status);
    };

    private static void Others(World world, int count)
    {
        for (var i = 0; i < count; i++)
            world.Service.Put(new("connected", ProfileId: $"other{i}", SessionId: $"other session {i}", Tunnel: new($"10.{40 + i}.0.6", [$"10.{40 + i}.0.0/24"], [], []), Since: world.Time.GetUtcNow()));
    }

    private static bool HasUsedCodes(World world) => world.Files.Contents.ContainsKey("used-codes");
    private static int Ends(World world) => world.Service.Ops.Count(op => op == "disconnect");

    /// Both have the same networks, and that is known.
    private static (World, ProfileState Office, ProfileState Work) Overlapping(bool reconnects = false)
    {
        var (world, office) = Ready(secret: null);
        var work = world.Add("Work", null);
        if (reconnects) Change(world, work, form => form.Reconnects = true);
        world.Connect(office);
        world.Disconnect(office);
        world.Connect(work);
        world.Pass(5);
        That(work.IsUp && !world.App.HasDialog, $"it is {work.Connection}");
        world.Service.All.Clear();
        return (world, office, work);
    }

    /// One of OpenVPN.
    private static void Change(World world, ProfileState work, Action<EditState> change)
    {
        work.Edit.Execute(null);
        change(Dialog<EditState>(world));
        Dialog<EditState>(world).Save.Execute(null);
        world.Loop.Settle();
        That(!world.App.HasDialog, "not saved");
    }

    private static void Switch(World world)
    {
        Dialog<OverlapQuestion>(world).Switch.Execute(null);
        world.Loop.Settle();
    }

    // MARK: before anything ends

    private static void EndsWhatWasAgreed()
    {
        var (world, office, work) = Overlapping();
        var count = world.SignIns.All.Count;
        world.Connect(office);
        void Replace(string name) => world.Service.Put(FakeService.Connected with { ProfileId = "work", SessionId = name, Since = world.Time.GetUtcNow() });
        // Another program has ended it and made another one, after the question and before the app looks again.
        AtLook(world, () => Replace("another"));
        Switch(world);
        Same(("another", 0, count), (world.Service.Of("work")?.SessionId, Ends(world), world.SignIns.All.Count), "what is ended, and sign-ins");
        That(work.IsUp && office.Connection is Connection.None, $"it is {office.Connection}, and the other one {work.Connection}");
        Same(1, office.Activity.Count(entry => entry.Text == Texts.ActivityDisconnected), "disconnects in the activity, with the one of the beginning");
        // It asks again, about that one. And that is what ends then.
        That(Dialog<OverlapQuestion>(world).Text.Contains("Work"), "it does not ask again");
        Switch(world);
        Same((1, true, false), (Ends(world), office.IsUp, work.IsActive), $"after the second yes {office.Connection}");

        // It is another one in the moment in which it is to end.
        (world, office, work) = Overlapping();
        count = world.SignIns.All.Count;
        world.Connect(office);
        AtLook(world, () => Replace("another"), skip: 1);
        Switch(world);
        world.Pass(5);
        Same(("another", true, false, count), (world.Service.Of("work")?.SessionId, world.Service.Of("office") == null, office.IsActive, world.SignIns.All.Count(program => program.Lines.Count > 0)), $"in the last moment: {office.Connection}, {work.Connection}");

        // It is replaced while it ends. The other one stays.
        (world, office, work) = Overlapping();
        count = world.SignIns.All.Count;
        world.Connect(office);
        var end = world.Service.Disconnect;
        world.Service.Disconnect = async () =>
        {
            var reply = await end();
            Replace("a third");
            return reply;
        };
        Switch(world);
        world.Pass(3);
        That(world.Service.Of("work")?.SessionId == "a third" && !office.IsUp && world.SignIns.All.Skip(count).All(program => program.Lines.Count == 0), $"it is {office.Connection}, {world.Service.Of("work")?.SessionId}");
    }

    private static void RoundsGoOn()
    {
        // The other one waits for its next try, and the user agrees that it is given up.
        foreach (var canComeUp in new[] { false, true })
        {
            var (world, office, work) = Overlapping(reconnects: true);
            world.Network.State = FakeNetwork.None;
            Drop(world, work);
            world.Pass(2);
            That(work.Connection is Connection.Reconnecting, $"it is {work.Connection}");
            world.Connect(office);
            if (!canComeUp) world.Service.AnyConnectProblem = Reasons.NotAdded;
            Switch(world);
            That(office.IsUp == canComeUp && work.IsActive != canComeUp, $"it is {office.Connection}, and the other one {work.Connection}");
            world.Network.State = FakeNetwork.Cable;
            world.Pass(120);
            Same((canComeUp, !canComeUp), (office.IsUp, work.IsUp), $"later {office.Connection} and {work.Connection}");
        }
        // Another program has connected it, and the app hears of that in the answer. Or it does not even take that in, because something else began meanwhile.
        foreach (var isOld in new[] { false, true })
        {
            var (taken, other, lost) = Overlapping(reconnects: true);
            var lab = taken.Add("Lab", null);
            taken.Service.Tunnels["lab"] = new("10.9.0.6", ["10.9.0.0/24"], [], []);
            taken.Network.State = FakeNetwork.None;
            Drop(taken, lost);
            taken.Pass(2);
            taken.Connect(other);
            AtLook(taken, () =>
            {
                taken.Service.Put(FakeService.Connected with { ProfileId = "work", SessionId = "of another program", Since = taken.Time.GetUtcNow() });
                if (isOld) taken.Actions.Connect(lab);
            });
            var count = taken.SignIns.All.Count;
            Switch(taken);
            That(isOld ? Failed(other).Kind == FailureKind.Conflict : Dialog<OverlapQuestion>(taken).Text.Contains("Work"), $"old {isOld}: beside one of another program it is {other.Connection}");
            That(lost.IsActive && Ends(taken) == 0 && taken.SignIns.All.Count == count, $"old {isOld}: the tries are given up: {lost.Connection}");
        }
        // It is there again when the service is asked: nobody has agreed to the end of that one.
        var (back, asked, again) = Overlapping(reconnects: true);
        back.Network.State = FakeNetwork.None;
        Drop(back, again);
        back.Pass(2);
        back.Connect(asked);
        var wait = new TaskCompletionSource<Reply>();
        back.Service.AnswersStatus = () => { back.Service.AnswersStatus = null; return wait.Task; };
        Dialog<OverlapQuestion>(back).Switch.Execute(null);
        back.Loop.Settle();
        back.Network.State = FakeNetwork.Cable;
        for (var i = 0; i < 28 && !again.IsUp; i++) back.Pass(0.25);
        That(again.Connection is Connection.Connecting && asked.Connection is Connection.Connecting, $"before the answer it is {again.Connection}, and {asked.Connection}");
        wait.SetResult(back.Service.Status);
        back.Loop.Settle();
        Same((true, 0), (again.IsUp, Ends(back)), "the one that came back");
        That(Dialog<OverlapQuestion>(back).Text.Contains("Work"), "it does not ask again");
    }

    // MARK: before anything is sent

    private static void LooksBeforePassword()
    {
        foreach (var (what, change, kind) in new (string, Action<World>, FailureKind?)[]
        {
            ("four others", world => Others(world, 4), FailureKind.Conflict),
            ("no adapter", world => world.Service.AnyConnectProblem = Reasons.NotAdded, FailureKind.Other),
            ("no service", world => world.Service.Fail(ServiceState.NotRunning), FailureKind.ServiceNotRunning),
            ("its own", world => world.Service.Put(FakeService.Connected with { ProfileId = "office", SessionId = "of another program", Since = world.Time.GetUtcNow() }), null)
        })
        {
            var (world, office, wait) = Slow(isLaunch: false);
            world.Connect(office);
            world.Pass(1);
            change(world);
            wait.SetResult();
            world.Loop.Settle();
            world.Pass(1);
            That(world.SignIns.Last is { Lines.Count: 0, IsClosed: true } && !HasUsedCodes(world), $"{what}: the password goes out");
            if (kind is { } wrong) Same((wrong, false), (Failed(office).Kind, Failed(office).SignInSent), what);
            else That(office.IsUp && world.Service.Of("office")?.SessionId == "of another program" && office.ServerInUse == null, $"{what}: {office.Connection}, with {office.ServerInUse}");
            That(kind != null || !world.Files.Contents.ContainsKey("sign-ins.json"), $"{what}: the command line has a failure");
        }
    }

    private static void LooksBeforeCode()
    {
        // The app makes the code. The other connections come while the server looks at the password.
        var (world, office) = Ready();
        AtLook(world, () => Others(world, 4), skip: 2);
        world.Connect(office);
        That(world.SignIns.Last is { Lines.Count: > 0, Codes.Count: 0, IsClosed: true } && !HasUsedCodes(world), "a code is spent");
        Same((FailureKind.Conflict, true, false, Texts.ConflictTooMany), (Failed(office).Kind, Failed(office).SignInSent, Failed(office).IsTemporary, Failed(office).Reason), "the end");
        That(!office.Failure!.Message.Contains(Texts.NotSent), $"what is said: {office.Failure.Message}");
        for (var i = 0; i < 4; i++) world.Service.End($"other{i}");
        Same(true, (bool?)Row(world)["failure"]?["credentials_sent"], "in the command line");
        // They come while it waits for the next code.
        (world, office) = Ready();
        world.Connect(office);
        world.Disconnect(office);
        world.Connect(office);
        That(office.Connection is Connection.WaitingForCode, $"it is {office.Connection}");
        Others(world, 4);
        world.Pass(25);
        Same((FailureKind.Conflict, 0), (Failed(office).Kind, world.SignIns.Last.Codes.Count), "after a wait");
        // Or while the user types.
        (world, office) = Asking();
        world.Connect(office);
        Others(world, 4);
        Dialog<CodeQuestion>(world).Code = OwnCode;
        Dialog<CodeQuestion>(world).Send.Execute(null);
        world.Loop.Settle();
        Same((FailureKind.Conflict, 0), (Failed(office).Kind, world.SignIns.Last.Codes.Count), "after a typed one");
    }

    private static void LooksBriefly()
    {
        // The program ends itself after 10 s without its lines (docs/WINDOWS_CONNECT_PROGRAM.md).
        var (world, office, wait) = Slow(isLaunch: false);
        world.Connect(office);
        world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
        wait.SetResult();
        world.Loop.Settle();
        world.Pass(7.5);
        That(office.Connection is Connection.Connecting, $"it is {office.Connection}");
        world.Pass(1);
        Same(false, Failed(office).SignInSent, "whether it is sent");
        That(world.SignIns.Last is { Lines.Count: 0, IsClosed: true } && !HasUsedCodes(world), "it is sent without an answer");
    }

    private static void CancelsAnywhere()
    {
        foreach (var isCode in new[] { false, true })
        {
            var (before, after) = (0, 0);
            for (var turns = 0; turns < 40; turns++)
            {
                var (world, office) = Ready(form => form.FormatIndex = isCode ? 0 : 1 + (int)CodeFormat.Append);
                (int, int) Sent() => (world.SignIns.All.Sum(program => program.Lines.Count), world.SignIns.All.Sum(program => program.Codes.Count));
                var sent = (-1, -1);
                void Later(int left)
                {
                    if (left > 0) world.Loop.Post(_ => Later(left - 1), null);
                    else
                    {
                        sent = Sent();
                        world.Actions.Disconnect(office);
                    }
                }
                // The user cancels so many turns after the last look began.
                AtLook(world, () => Later(turns), skip: isCode ? 2 : 1);
                world.Connect(office);
                world.Pass(1);
                Same(sent, Sent(), $"code {isCode}, after {turns} turns: lines and codes");
                That(office.Connection is Connection.None, $"code {isCode}, after {turns} turns: it is {office.Connection}");
                var isSent = isCode ? sent.Item2 > 0 : sent.Item1 > 0;
                That(isSent || !HasUsedCodes(world) || world.SignIns.Last.Codes.Count == 0 && IsFree(world, office), $"code {isCode}, after {turns} turns: a code is spent");
                if (isSent) after++;
                else before++;
            }
            That(before > 0 && after > 0, $"code {isCode}: {before} before and {after} after it was sent");
        }

        static bool IsFree(World world, ProfileState office)
        {
            world.SignIns.Reset();
            if (office.SendsCodeSeparately) world.SignIns.Asks();
            world.Connect(office);
            return office.IsUp;
        }
    }

    private static void KeepsPlace()
    {
        // Three others, and a sign-in that the service does not know of.
        (World, ProfileState, ProfileState) Going(bool reconnects = false)
        {
            var (world, office) = Ready(secret: null);
            var work = world.Add("Work", null);
            world.Service.Tunnels["office"] = new("10.9.0.6", ["10.9.0.0/24"], [], []);
            if (reconnects)
            {
                Change(world, work, form => form.Reconnects = true);
                world.Connect(work);
                world.Pass(5);
                Drop(world, work);
            }
            Others(world, 3);
            world.SignIns.Script = _ => Task.CompletedTask;
            world.Connect(office);
            That(office.Connection is Connection.Connecting && world.SignIns.Last.Lines.Count > 0, $"it is {office.Connection}");
            return (world, office, work);
        }
        var (world, office, work) = Going();
        var count = world.Service.Connects.Count();
        world.Actions.Connect(work);
        world.Loop.Settle();
        Same((FailureKind.Conflict, false, Texts.ConflictTooMany, count), (Failed(work).Kind, Failed(work).SignInSent, Failed(work).Reason, world.Service.Connects.Count()), "the other one");
        world.SignIns.Last.SignedIn();
        world.Loop.Settle();
        That(office.IsUp, $"it is {office.Connection}");
        // With room for both there is nothing to keep.
        (world, office, work) = Going();
        world.Service.End("other2");
        world.Pass(3);
        world.Actions.Connect(work);
        world.Loop.Settle();
        That(work.IsUp, $"with room it is {work.Connection}");
        // One that comes back by itself waits, and does not give up.
        (world, office, work) = Going(reconnects: true);
        count = world.Service.Connects.Count();
        world.Pass(40);
        Same((count, true), (world.Service.Connects.Count(), work.IsActive), $"by itself: {work.Connection}");
        world.SignIns.Last.Ended("refused", true, false, new { what = "password" });
        world.Loop.Settle();
        world.Pass(120);
        That(work.IsUp, $"when the place is free it is {work.Connection}");
    }

    // MARK: codes

    private static void LostCode()
    {
        var (world, office) = Ready();
        FakeSignIn? program = null;
        var answers = new TaskCompletionSource();
        world.SignIns.Script = async one =>
        {
            program = one;
            await one.Ask("Code?");
            await answers.Task;
            _ = one.Ask("And the next one?");
        };
        world.Connect(office);
        world.Pass(21);
        Same(1, program!.Codes.Count, "codes before");
        // The program is over when the second one is ready. What it says of codes is about the first one.
        program.IsGone = true;
        answers.SetResult();
        world.Loop.Settle();
        Same(1, program.Codes.Count, "codes");
        program.Ended("timeout", true, true);
        world.Loop.Settle();
        // It was a question that got no answer, and not the server that gave none.
        Same((FailureKind.CodeTooLate, true), (Failed(office).Kind, Failed(office).SignInSent), "the end");
        world.SignIns.Asks();
        world.Connect(office);
        That(office.IsUp, $"the second one counts as sent: {office.Connection}");
        Same(Code(Start.AddSeconds(21)), world.SignIns.Last.Codes.Single(), "the code");
    }

    /// The first code takes 17 s until it is written down, and has 3 s left then.
    private static void SlowDisk(World world)
    {
        var isSlow = true;
        world.Files.Fails = name =>
        {
            if (name != "used-codes" || !isSlow) return false;
            isSlow = false;
            world.Time.Set(Start.AddSeconds(17));
            return false;
        };
    }

    private static void OldWhenWrittenDown()
    {
        foreach (var isTogether in new[] { false, true })
        {
            var (world, office) = Ready(form => form.FormatIndex = isTogether ? 1 + (int)CodeFormat.Append : 0);
            SlowDisk(world);
            world.Connect(office);
            That(office.Connection is Connection.WaitingForCode && world.SignIns.Last.Codes.Count == 0 && world.SignIns.Last.Lines.Count == 0 == isTogether, $"together {isTogether}: it is {office.Connection}");
            That(!office.Activity.Any(entry => entry.Text.StartsWith("Sending") && entry.Text.Contains(CodeState.Half(Code(Start)))), "it says that the old one was sent");
            // It is not spent: a user who does not want to wait can still use it.
            if (isTogether) world.Disconnect(office);
            else world.SignIns.Last.Ended("timeout", true, false);
            world.Loop.Settle();
            world.App.Settings.WaitForFreshCode = false;
            world.Connect(office);
            That(office.IsUp, $"the old one counts as sent: {office.Connection}");
            Same(isTogether ? Password + Code(Start) : Code(Start), isTogether ? world.SignIns.Last["password"] : world.SignIns.Last.Codes.Single(), "the code");
        }
        // Without a user who gives up, the next one goes.
        var (goes, on) = Ready();
        SlowDisk(goes);
        goes.Connect(on);
        goes.Pass(4);
        Same((true, 1, Code(Start.AddSeconds(21))), (on.IsUp, goes.SignIns.All.Count, goes.SignIns.Last.Codes.SingleOrDefault()), "the next one");
        // Also when the user has said that one goes: that was about the question, and is not asked twice.
        (goes, on) = Ready();
        goes.SignIns.Script = async program => { if (await program.Ask("Login:", clear: false) != null) program.SignedIn(); };
        SlowDisk(goes);
        goes.Connect(on);
        Dialog<CodeQuestion>(goes).Send.Execute(null);
        goes.Loop.Settle();
        That(on.Connection is Connection.WaitingForCode && !goes.App.HasDialog, $"after a yes: {on.Connection}, {goes.App.Dialog}");
        goes.Pass(4);
        Same((true, Code(Start.AddSeconds(21))), (on.IsUp, goes.SignIns.Last.Codes.SingleOrDefault()), "the next one, after a yes");
    }

    // MARK: whom it is about

    private static void AsksForWhom()
    {
        var (world, office) = Ready(form => form.AsksPassword = true, secret: null);
        world.Connect(office);
        var question = Dialog<CredentialQuestion>(world);
        Same(string.Format(Texts.OnlyNotSavedFor, "vpn.example.com:8443/engineering", "alice"), question.Text, "the question");
        question.Password = Typed;
        // The profile is for another server when the answer comes.
        var form = Edit(world, office);
        (form.Server, form.UserName) = ("https://vpn2.example.com", "bob");
        Save(world, form);
        question.Password = Typed;
        question.Connect.Execute(null);
        world.Loop.Settle();
        Same(0, world.SignIns.All.Count, "sign-ins with a password for another server");
        var next = Dialog<CredentialQuestion>(world);
        Same((string.Format(Texts.OnlyNotSavedFor, "vpn2.example.com", "bob"), ""), (next.Text, next.Password), "the next question");
        next.Password = Typed;
        next.Connect.Execute(null);
        world.Loop.Settle();
        Same((Typed, "vpn2.example.com"), (world.SignIns.Last["password"], world.SignIns.Last["host"]), "what is sent");
        // OpenVPN's question is as it was.
        var work = world.Add();
        Change(world, work, edit => edit.AsksPassword = true);
        world.Disconnect(office);
        world.Connect(work);
        Same(Texts.OnlyNotSaved, Dialog<CredentialQuestion>(world).Text, "for OpenVPN");
    }

    /// Up, and then the profile is for another server.
    private static (World, ProfileState) UpAndEdited(Action<AnyConnectState>? change = null)
    {
        var (world, office) = Ready(secret: null);
        world.Connect(office);
        world.Pass(3);
        var form = Edit(world, office);
        if (change == null) form.Server = "https://vpn2.example.com";
        else change(form);
        Save(world, form);
        return (world, office);
    }

    private static ProfileState Found(World world)
    {
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        return world.Find("Office");
    }

    private static void FoundWithServer()
    {
        var (world, office) = UpAndEdited();
        office = Found(world);
        Same((true, "vpn.example.com:8443", "vpn2.example.com:443"), (office.IsUp, office.ShownServer, office.Server), "after a restart");
        Same(string.Format(Texts.EditInUse, "vpn.example.com:8443"), Edit(world, office).ActiveNote, "in the form");
        world.App.Dialog = null;
        world.Disconnect(office);
        Same("vpn2.example.com:443", office.ShownServer, "without a connection");
        // Another program has made another connection meanwhile: nobody knows whom that one is with.
        (world, _) = UpAndEdited();
        world.Service.Put(FakeService.Connected with { ProfileId = "office", SessionId = "of another program", Since = world.Time.GetUtcNow() });
        office = Found(world);
        Same((true, null, false), (office.IsUp, office.ServerInUse, office.IsEdited), "another connection");
        // The record of a version that did not have it.
        (world, _) = UpAndEdited();
        var record = JsonNode.Parse(world.Files.Contents["session.json"])!.AsArray();
        foreach (var field in new[] { "Target", "IsEdited" }) That(record[0]!.AsObject().Remove(field), $"no {field}");
        world.Files.Contents["session.json"] = Encoding.UTF8.GetBytes(record.ToJsonString());
        office = Found(world);
        Same((true, null), (office.IsUp, office.ServerInUse), "an older record");
        That(office.Up!.CodeSentAt != null, "and the rest of it is lost");
    }

    private static void NetworksOfAnother()
    {
        // The networks that a server gave, and the profile has another one by the time that they come.
        foreach (var (change, isKept) in new (Action<AnyConnectState>, bool)[] { (form => form.Server = "https://vpn2.example.com", false), (form => form.Group = "Guests", false), (form => form.UserName = "bob", true) })
        {
            var (world, office) = Ready(secret: null);
            var work = world.Add("Work", null);
            FakeSignIn? program = null;
            world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
            world.Connect(office);
            var form = Edit(world, office);
            change(form);
            Save(world, form);
            program!.SignedIn();
            world.Loop.Settle();
            That(office.IsUp, $"it is {office.Connection}");
            world.Disconnect(office);
            world.Connect(work);
            world.SignIns.Reset();
            world.App.Connect(office);
            Same(isKept, world.App.Dialog is OverlapQuestion, "whether it says what the next connect gets");
        }
    }

    private static void ReceivesNext()
    {
        foreach (var (what, change) in new (string, Action<AnyConnectState>)[] { ("the user", form => form.UserName = "bob"), ("the format", form => form.FormatIndex = 1 + (int)CodeFormat.Comma), ("the secret", form => form.Secret.Text = "GEZDGNBVGY3TQOJQ") })
        {
            var (world, office) = Ready();
            world.Connect(office);
            That(office.ReceivesNote.Contains(office.Up!.CodeSentAt!.Value.ToString("HH:mm:ss")), $"before: {office.ReceivesNote}");
            var form = Edit(world, office);
            change(form);
            Save(world, form);
            Same(Texts.ReceivesEdited, office.ReceivesNote, $"{what} is another");
            office = Found(world);
            Same((true, Texts.ReceivesEdited), (office.IsUp, office.ReceivesNote), $"{what}, after a restart");
            world.Disconnect(office);
            That(office.ReceivesNote != Texts.ReceivesEdited, $"{what}, without a connection");
        }
        // What the server does not get changes nothing there.
        var (same, one) = UpAndEdited(form => form.Reconnects = true);
        That(one.ReceivesNote != Texts.ReceivesEdited, "something else");
        // Nor does an edit of OpenVPN.
        var work = same.Add("Work", null);
        same.Disconnect(one);
        same.Connect(work);
        Change(same, work, form => form.UserName = "bob");
        That(work is { IsUp: true, IsEdited: false }, "OpenVPN has it too");
    }

    // MARK: what was sent

    private static void SentCodeOnly()
    {
        // A server can ask for the code first.
        var (world, office) = Ready();
        world.SignIns.Script = async program => { await program.Ask("Code?", clear: true); program.Ended("no_connection", false, true, new { detail = "reset" }); };
        world.Connect(office);
        var failure = Failed(office);
        Same((FailureKind.Unreachable, true, false, Texts.NoServerSent), (failure.Kind, failure.SignInSent, failure.IsTemporary, failure.Reason), "the end");
        That(!office.Failure!.Message.Contains(Texts.NotSent) && office.Failure.Message.Contains(Texts.WasSent), $"on the page: {office.Failure.Message}");
        world.Actions.CopyDetails(office);
        That(world.Clipboard.Text!.Contains(Texts.DetailsSent) && !world.Clipboard.Text.Contains(Texts.DetailsNotSent), $"in the details: {world.Clipboard.Text}");
        Same(true, (bool?)Row(world)["failure"]?["credentials_sent"], "in the command line");
        // By itself it does not go on after that.
        (world, office) = Ready(form => form.Reconnects = true);
        world.Connect(office);
        world.Pass(5);
        world.SignIns.Script = async program => { await program.Ask("Code?", clear: true); program.Ended("no_connection", false, true); };
        Drop(world, office);
        world.Pass(600);
        Same((2, false), (world.SignIns.All.Count, office.IsActive), $"sign-ins, {office.Connection}");
        // Nothing at all is as before.
        Refuse(world, "no_connection");
        world.Connect(office);
        That(Failed(office) is { SignInSent: false, IsTemporary: true, Reason: var reason } && reason == Texts.NoServer && office.Failure!.Message.EndsWith(Texts.NotSent), $"nothing sent: {office.Failure!.Message}");
    }

    private static void SentBefore()
    {
        // Another key came in the middle of the sign-in.
        var (world, office) = Ready(secret: null);
        Refuse(world, "certificate", password: true, more: new { problem = "unknown_issuer", pin = FakeSignIn.Pin });
        world.Connect(office);
        Same((FailureKind.NotTrusted, true), (Failed(office).Kind, Failed(office).SignInSent), "the end");
        That(office.Failure!.Message.EndsWith(Texts.WasSent), $"on the page: {office.Failure.Message}");
        Refuse(world, "certificate", more: new { problem = "unknown_issuer", pin = FakeSignIn.Pin });
        world.Connect(office);
        That(office.Failure!.Message.EndsWith(Texts.NotSent), $"with nothing sent: {office.Failure.Message}");
    }

    private static void FoundBroken()
    {
        var (world, office) = Ready(secret: null);
        world.Connect(office);
        world.Pass(3);
        world.Service.Put(world.Service.Of("office")! with { Reconnecting = true });
        world.Restart();
        world.Desktop.IsWindowVisible = false;
        world.Actions.CheckService();
        world.Loop.Settle();
        office = world.Find("Office");
        That(office.Up is { IsBroken: true }, $"it is {office.Connection}");
        Same((0, Texts.ActivityBroken, Tone.Waiting), (world.Desktop.Notices.Count, office.Activity[^1].Text, office.Activity[^1].Tone), "what is said");
        // One that works is.
        world.Service.Put(world.Service.Of("office")! with { Reconnecting = null });
        world.Restart();
        world.Desktop.IsWindowVisible = false;
        world.Actions.CheckService();
        world.Loop.Settle();
        Same(1, world.Desktop.Notices.Count, "notifications of one that works");
        // The host alone, in each form.
        foreach (var (url, host) in new[] { ("https://[2001:db8::1]:8443", "2001:db8::1"), ("https://[2001:db8::1]", "2001:db8::1"), ("https://vpn.example.com:8443", "vpn.example.com"), ("https://10.0.0.1", "10.0.0.1") })
        {
            var (other, one) = Ready(form => form.Server = url, secret: null);
            other.Connect(one);
            That(Notice.Connected(one).Text.EndsWith($"· {host}"), $"{url}: {Notice.Connected(one).Text}");
        }
    }

    // MARK: questions

    private static void Unclear()
    {
        // The app has the secret, and does not use it by itself.
        var (world, office) = Ready();
        world.SignIns.Script = async program => { if (await program.Ask("Login:", clear: false) != null) program.SignedIn(); else program.Ended("requested", true, false); };
        world.Desktop.IsWindowVisible = false;
        world.Connect(office);
        var question = Dialog<CodeQuestion>(world);
        Same((string.Format(Texts.CodeAskedUnclearMakes, "vpn.example.com:8443/engineering", "alice"), "Login:", false, Texts.SendNewCode), (question.Text, question.Words, question.TypesCode, question.SendText), "the question");
        That(world.Desktop.IsWindowVisible && question.CanSend && world.SignIns.Last.Codes.Count == 0 && !HasUsedCodes(world), "a code goes by itself");
        Same(Texts.ActivityAskedUnclear, office.Activity[^1].Text, "in the activity");
        question.Send.Execute(null);
        world.Loop.Settle();
        Same((true, Code(Start)), (office.IsUp, world.SignIns.Last.Codes.Single()), "after a yes");
        // A no is a disconnect.
        world.Disconnect(office);
        world.Connect(office);
        Dialog<CodeQuestion>(world).Close.Execute(null);
        world.Loop.Settle();
        That(office.Connection is Connection.None && world.SignIns.Last is { Codes.Count: 0, IsClosed: true }, $"after a no: {office.Connection}");
        // With a code that the user types, the question says so too.
        (world, office) = Asking();
        world.SignIns.Script = async program => { if (await program.Ask("Login:", clear: false) != null) program.SignedIn(); };
        world.Connect(office);
        question = Dialog<CodeQuestion>(world);
        Same((string.Format(Texts.CodeAskedUnclear, "vpn.example.com:8443/engineering", "alice"), true, false, Texts.SendCode), (question.Text, question.TypesCode, question.CanSend, question.SendText), "a typed one");
        question.Code = OwnCode;
        question.Send.Execute(null);
        world.Loop.Settle();
        Same(OwnCode, world.SignIns.Last.Codes.Single(), "the typed code");
        // A clear one, and one from a program that does not say it, are as before.
        foreach (var clear in new bool?[] { true, null })
        {
            (world, office) = Ready();
            world.SignIns.Script = async program => { if (await program.Ask("Code?", clear) != null) program.SignedIn(); };
            world.Connect(office);
            That(office.IsUp && !world.App.HasDialog, $"clear {clear}: it is {office.Connection}");
        }
        // Without a code to give nobody claims to know what the server wants.
        foreach (var (format, hint) in new[] { (0, Texts.CodeWantedAdd), (1, string.Format(Texts.CodeWantedChange, Texts.FormatAsked)) })
        {
            (world, office) = Ready(form => form.FormatIndex = format, secret: format == 0 ? null : Secret);
            world.SignIns.Script = async program => { if (await program.Ask("Login:", clear: false) == null) program.Ended("requested", true, false); };
            world.Connect(office);
            Same((FailureKind.CodeWanted, true, true, "Login:"), (Failed(office).Kind, Failed(office).IsUnclear, Failed(office).SignInSent, Failed(office).ServerSays), "without a code");
            That(office.Failure!.Long == Texts.UnclearLong && office.Failure.Message.Contains(Texts.UnclearMessage.TrimEnd('.')) && office.Failure.Message.Contains("Login:"), $"on the page: {office.Failure.Message}");
            That(office.Failure.Facts.Any(fact => fact.Title == Texts.ChangedPassword) && office.Failure.Facts.Any(fact => fact.Detail == hint), "what helps");
            That(!office.Activity.Any(entry => entry.Text.Contains("Login:")), "the server's words are in the activity");
        }
    }

    private static void UnclearAlone()
    {
        // It comes back by itself, and nobody is there to ask.
        var (world, office) = Ready(form => form.Reconnects = true);
        world.Connect(office);
        world.Pass(5);
        world.SignIns.Script = async program => { if (await program.Ask("Login:", clear: false) != null) program.SignedIn(); else program.Ended("requested", true, false); };
        Drop(world, office);
        world.Pass(900);
        Same((2, 0, false), (world.SignIns.All.Count, world.SignIns.Last.Codes.Count, world.App.HasDialog), $"sign-ins, codes and questions, {office.Connection}");
        Same((FailureKind.CodeWanted, true), (Failed(office).Kind, Failed(office).IsUnclear), "the end");
        That(office.Failure!.Facts.Any(fact => fact.Detail == Texts.UnclearAgain), "how it goes on");
        // With the user there it is asked.
        world.Connect(office);
        That(Dialog<CodeQuestion>(world) is { TypesCode: false }, "the user is not asked");
    }

    private static void TenQuestions()
    {
        // Two go by themselves if the program does not say more, and each one after that is up to the user.
        foreach (var (clear, byItself) in new (Func<int, bool?>, int)[] { (_ => null, 2), (i => i == 0, 1) })
        {
            var (world, office) = Ready();
            world.SignIns.Script = async program =>
            {
                for (var i = 0; i < 10; i++)
                    if (await program.Ask($"Question {i}", clear(i)) == null) return;
                program.SignedIn();
            };
            world.Connect(office);
            for (var i = 0; i < 10; i++)
            {
                if (i >= byItself)
                {
                    world.Pass(100);
                    Same(i, world.SignIns.Last.Codes.Count, "codes without the user");
                    Same($"Question {i}", Dialog<CodeQuestion>(world).Words, "the question");
                    Dialog<CodeQuestion>(world).Send.Execute(null);
                }
                for (var s = 0; s < 40 && world.SignIns.Last.Codes.Count == i; s++) world.Pass(1);
                Same(i + 1, world.SignIns.Last.Codes.Count, "codes");
            }
            That(office.IsUp && !world.App.HasDialog, $"it is {office.Connection}");
            Same((1, 10), (world.SignIns.All.Count, world.SignIns.Last.Codes.Distinct().Count()), "sign-ins and codes");
        }
    }

    // MARK: what is left from before

    private static void KeptRecord()
    {
        var (world, office) = Ready(secret: null);
        Refuse(world, "refused", true, false, new { what = "password", message = "Login failed." });
        world.Connect(office);
        world.Files.Fails = name => name == "sign-ins.json";
        office.Delete.Execute(null);
        Dialog<DeleteQuestion>(world).Delete.Execute(null);
        world.Loop.Settle();
        That(world.App.Profiles.Count == 0 && world.Files.Contents.ContainsKey("sign-ins.json"), "it could be deleted");
        // The next one with this name does not get what was said of the old one.
        world.SignIns.Reset();
        office = Add(world, secret: null);
        Same(("office-2", null), (office.Id, (string?)Row(world, "office-2")["error"]), "the name of the new one");
        world.Files.Fails = _ => false;
        Same("office", Add(world, name: "Office!", secret: null).Id, "when it can be deleted again");
    }

    private static void SavedHost()
    {
        var (world, _) = Ready();
        Put(world, "host", "vpn..example.com");
        var office = world.Find("Office");
        world.Connect(office);
        Same((FailureKind.WrongServerName, false, Texts.ServerHostParts), (Failed(office).Kind, Failed(office).SignInSent, Failed(office).Reason), "the end");
        That(world.SignIns.All.Count == 0 && office.Failure!.Message.EndsWith(Texts.NotSent), $"on the page: {office.Failure!.Message}");
        office.Failure.Facts.Single().Open!.Execute(null);
        var form = Form(world);
        form.Server = "https://vpn.example.com";
        Save(world, form);
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        // The page shows where the sign-in goes, also if the file has two answers to that.
        world.Disconnect(office);
        var file = JsonNode.Parse(world.Files.Contents["profiles/office.json"])!;
        That((string?)file["server"] == "vpn.example.com:443", $"the file: {file["server"]}");
        file["server"] = "vpn9.example.com:443";
        world.Files.Contents["profiles/office.json"] = Encoding.UTF8.GetBytes(file.ToJsonString());
        world.Restart();
        Same("vpn.example.com:443", world.Find("Office").Server, "the server on the page");
    }

    private static void StaleCard()
    {
        // The profile is for another server by the time that the answer of the first one comes.
        foreach (var isGroup in new[] { true, false })
            foreach (var changes in new[] { true, false })
            {
                var (world, office) = Ready(secret: null);
                FakeSignIn? program = null;
                world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
                world.Connect(office);
                var form = Edit(world, office);
                if (changes) form.Server = "https://vpn2.example.com";
                Save(world, form);
                if (isGroup) program!.Ended("group_needed", false, false, new { groups = new[] { "Staff" } });
                else program!.Ended("certificate", false, false, new { problem = "unknown_issuer", pin = FakeSignIn.Pin });
                world.Loop.Settle();
                world.App.Dialog = null;
                Same(changes, office.Failure!.Facts.Any(fact => fact.Title == Texts.TrustStale), "whether it says so");
                Same(!changes, office.Failure.Facts.Any(fact => fact.Open != null), "whether it can be opened");
            }
    }
}
