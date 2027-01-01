using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Profiles that Windows Hello protects, in the window and on the command line.
internal static partial class HelloAppChecks
{
    public static IReadOnlyList<(string Name, Action Check)> All { get; } =
    [
        ("hello app: off at first, and turned on and off in the editor", Switches),
        ("hello app: where it cannot be used, the switch says why", CannotSwitch),
        ("hello app: a connect asks once, and says before where the sign-in goes", Connects),
        ("hello app: a connect that is not confirmed sends nothing and ends nothing", NotConfirmed),
        ("hello app: an answer that comes too late does nothing", TooLate),
        ("hello app: a server of somebody else gets nothing", OtherServer),
        ("hello app: the code is hidden until the user confirms, and again after a minute", Shows),
        ("hello app: the code is hidden when the PC is locked or sleeps", Hides),
        ("hello app: copying asks, and nothing is copied without a yes", Copies),
        ("hello app: a lost connection is made again without a question", Reconnects),
        ("hello app: after sleep, a restart or a change it asks", ReconnectsNot),
        ("hello app: what was typed stays when the answer is no", Edits),
        ("hello app: a form that is closed or overtaken saves nothing", EditsNot),
        ("hello app: after a lost key, both are entered again", EnterAgain),
        ("hello app: an account", Account),
        ("hello shell: every command that needs a secret asks, and no other", Commands),
        ("hello shell: no answer, and no question", CommandsRefused),
        ("hello shell: a connect", ShellConnects),
        ("hello shell: a connect that ends before the answer", ShellConnectEnds),
        ("hello shell: require_auth", Sets),
        ("hello shell: a server that says the password is not repeated", Redacts),
        ("hello mcp: a connect asks on the PC, and a late answer does nothing", Mcp)
    ];

    private const string Name = "profiles/work.json";

    private static EditState Edit(World world, ProfileState profile)
    {
        profile.Edit.Execute(null);
        world.Loop.Settle();
        return (EditState)world.App.Dialog!;
    }

    private static void Save(World world, FormState form)
    {
        (form is EditState edit ? edit.Save : ((AccountState)form).Save).Execute(null);
        world.Loop.Settle();
    }

    /// Protected, with 20 s left of the code, and nobody was asked anything since.
    private static (World, ProfileState) Ready(bool reconnects = false, string? secret = Secret)
    {
        var world = new World();
        var work = world.Add(secret: secret);
        var edit = Edit(world, work);
        (edit.IsProtected, edit.Reconnects) = (true, reconnects);
        Save(world, edit);
        That(!world.App.HasDialog && work.IsProtected, $"not protected: {edit.Problem}");
        world.Hello.Asked.Clear();
        return (world, work);
    }

    /// The next question waits until the check says what the user does.
    private static TaskCompletionSource<HelloOutcome> Waits(World world)
    {
        var answer = new TaskCompletionSource<HelloOutcome>();
        world.Hello.Answers = () => answer.Task;
        return answer;
    }

    private static void Answer(World world, TaskCompletionSource<HelloOutcome> question, HelloOutcome outcome = HelloOutcome.Confirmed)
    {
        world.Hello.Answers = () => Task.FromResult(HelloOutcome.Confirmed);
        question.SetResult(outcome);
        world.Loop.Settle();
    }

    private static void Says(World world, HelloOutcome outcome) => world.Hello.Answers = () => Task.FromResult(outcome);
    private static void Asked(World world, int times, string what) => Same(times, world.Hello.Asked.Count, $"the questions: {what}");
    private static int Sent(World world) => world.Service.Connects.Count();

    /// Nothing that was decrypted, derived or signed is left.
    private static void IsWiped(World world, string what) => world.Secrets.AreWiped(what);

    private static byte[] FileOf(World world) => world.Files.Contents[Name];

    // MARK: the switch

    private static void Switches()
    {
        var world = new World();
        var work = world.Add();
        var before = FileOf(world);
        var edit = Edit(world, work);
        That(edit is { IsProtected: false, CanProtect: true } && !work.IsProtected, "on at first, or not offered");
        That(edit.ProtectWhy.Contains("PIN"), "what a new PIN costs is not said");
        edit.IsProtected = true;
        That(edit.ProtectWhy.Contains("several times"), "that it asks several times is not said");

        // A no changes nothing, and the form stays as it is.
        edit.Name = "Office";
        var question = Waits(world);
        Save(world, edit);
        That(world.App.Dialog == edit && edit is { IsSaving: true, CanSave: false }, "the form does not wait");
        Answer(world, question, HelloOutcome.Cancelled);
        That(world.App.Dialog == edit && edit is { IsSaving: false, CanSave: true, IsProtected: true, Name: "Office" }, "what was typed is gone");
        That(edit.Problem == Texts.HelloCancelled + " " + Texts.NothingSaved && before.AsSpan().SequenceEqual(FileOf(world)), $"a no: {edit.Problem}");

        world.Hello.Asked.Clear();
        Save(world, edit);
        Same("make,sign,sign", string.Join(',', world.Hello.Asked), "the questions to turn it on");
        That(!world.App.HasDialog && work is { IsProtected: true, Name: "Office", HasCode: false, IsCodeHidden: true, HasPassword: true }, $"not protected: {edit.Problem}");
        IsWiped(world, "turned on");

        // It is so after a new start, without a question.
        world.Hello.Asked.Clear();
        world.Restart();
        work = world.Find("Office");
        That(work is { IsProtected: true, IsCodeHidden: true, HasFailure: false } && world.App.Damaged.Count == 0, "not protected after a restart");
        world.Pass(120);
        Asked(world, 0, "a start");

        // Off asks, also right after a yes.
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        edit = Edit(world, work);
        That(edit is { IsProtected: true, CanProtect: true, Secret.IsHidden: true, Secret.IsLost: false, CanSave: true }, "the form does not know what is saved");
        edit.IsProtected = false;
        Save(world, edit);
        Asked(world, 2, "show, and turn off");
        That(!work.IsProtected && work.HasCode && (int)JsonNode.Parse(FileOf(world))!["version"]! == 1, "still protected");
        world.Connect(work);
        Asked(world, 2, "a connect of one that is not protected");
        Same(Password + Code(Start.AddSeconds(120)), world.Service.Connects.Single().Secret, "the sign-in");
    }

    private static void CannotSwitch()
    {
        var world = new World();
        var work = world.Add();
        world.Hello.IsThere = false;
        var edit = Edit(world, work);
        edit.IsProtected = true;
        That(edit is { CanProtect: false, IsProtected: false } && edit.ProtectWhy == Texts.HelloNotSetUp, $"without a PIN: {edit.ProtectWhy}");
        world.Hello.IsThere = true;
        edit = Edit(world, work);
        edit.IsProtected = true;
        (edit.AsksPassword, edit.AsksCode) = (true, true);
        That(edit is { CanProtect: false, IsProtected: false } && edit.ProtectWhy == Texts.HelloNothingSaved, $"with nothing saved: {edit.ProtectWhy}");
        // The password alone is enough.
        (edit.AsksPassword, edit.Password) = (false, Password);
        That(edit.CanProtect, "not for a password alone");
        // Other signatures than this needs.
        world.Hello.Padding = System.Security.Cryptography.RSASignaturePadding.Pss;
        edit = Edit(world, work);
        edit.IsProtected = true;
        Save(world, edit);
        That(edit.Problem!.StartsWith(Texts.HelloUnusable) && !work.IsProtected && work.HasCode, $"a signature that changes: {edit.Problem}");
        // Off is possible as long as the key answers, whatever Windows says of it.
        (world, work) = Ready();
        world.Hello.IsThere = false;
        edit = Edit(world, work);
        That(edit is { IsHelloThere: false, CanProtect: true, IsProtected: true }, "cannot be turned off");
        edit.IsProtected = false;
        world.Hello.IsThere = true;
        Save(world, edit);
        That(!work.IsProtected, $"not turned off: {edit.Problem}");
        // A certificate alone has nothing to protect.
        world = new World();
        var review = world.Review(Profile.Replace("auth-user-pass\n", ""));
        review.Add.Execute(null);
        world.Loop.Settle();
        That(!Edit(world, (ProfileState)world.App.Page).SignsIn, "the switch is there for a certificate alone");
    }

    // MARK: connect

    private static void Connects()
    {
        var (world, work) = Ready();
        world.Desktop.IsWindowVisible = false;
        var question = Waits(world);
        world.Connect(work);
        That(world.Desktop.IsWindowVisible && world.App.Page == work, "the page is not there");
        That(work is { IsBusy: true, Connection: Connection.Confirming { Server: "vpn.example.com:1194" } } && work.LongStatus.Contains("vpn.example.com") && work.RowStatus.Contains("vpn.example.com"), $"it is {work.Connection}");
        world.Pass(60);
        Same(0, Sent(world), "sent before the answer");
        Answer(world, question);
        That(work.IsUp, $"not connected, but {work.Connection}");
        Same(Password + Code(Start.AddSeconds(60)), world.Service.Connects.Single().Secret, "the sign-in");
        Asked(world, 1, "a connect");
        IsWiped(world, "connected");
        That(work.IsCodeHidden, "the code is there");

        // Each time anew, and not a second time while it waits for its code. Nothing of a minute that began elsewhere.
        world.Disconnect(work);
        world.Hello.Asked.Clear();
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, $"no fresh code: {work.Connection}");
        world.Pass(40);
        That(work.IsUp, $"not connected, but {work.Connection}");
        Asked(world, 2, "show, and connect");
        world.Pass(60);
        IsWiped(world, "a fresh code");

        // More than one server, which the file says beside the one that it shows.
        world = new World();
        work = world.Add(text: Profile.Replace("remote vpn.example.com 1194\n", "remote vpn.example.com 1194\nremote vpn2.example.com 1194\n"));
        var edit = Edit(world, work);
        edit.IsProtected = true;
        Save(world, edit);
        Waits(world);
        world.Connect(work);
        Same(string.Format(Texts.ServerAndMore, "vpn.example.com:1194", 1), (work.Connection as Connection.Confirming)?.Server, "two servers");
    }

    private static void NotConfirmed()
    {
        foreach (var (outcome, lose) in new (HelloOutcome, Action<FakeHello>?)[]
            { (HelloOutcome.Cancelled, null), (HelloOutcome.Unavailable, null), (HelloOutcome.Confirmed, hello => hello.Lose()), (HelloOutcome.Confirmed, hello => hello.Replace()) })
        {
            var (world, work) = Ready(reconnects: true);
            var lab = world.Add("Lab", secret: null, text: Overlapping);
            world.Connect(lab);
            That(lab.IsUp, "the other one is not connected");
            Says(world, outcome);
            lose?.Invoke(world.Hello);
            world.Desktop.Notices.Clear();
            world.App.Connect(work);
            world.Loop.Settle();
            if (world.App.Dialog is { } overlap) throw new CheckFailed($"no overlap was known, and it asks: {overlap}");
            // The user has agreed to the end of the other one before Windows Hello asks.
            world.Actions.Connect(work, instead: [lab]);
            world.Loop.Settle();
            var what = $"{outcome}, {(lose == null ? "the key is there" : "another key or none")}";
            That(lab.IsUp && Sent(world) == 1, $"{what}: something was ended or sent");
            That(!world.Files.Contents.Keys.Any(name => name.Contains("activity") && Encoding.UTF8.GetString(world.Files.Contents[name]).Contains("\"work\"")), $"{what}: in the log");
            if (outcome == HelloOutcome.Cancelled)
            {
                That(work.Connection is Connection.None, $"{what}: {work.Connection}");
                continue;
            }
            var failure = Failed(work);
            Same((FailureKind.NotConfirmed, outcome == HelloOutcome.Unavailable ? Refusal.Unavailable : Refusal.KeyLost), (failure.Kind, failure.Refused!.Value), what);
            That(work.Failure!.Facts.Any(fact => fact.Link == Texts.UpdateIt) == (outcome != HelloOutcome.Unavailable), $"{what}: what helps");
            IsWiped(world, what);
            world.Pass(600);
            That(Sent(world) == 1 && world.Hello.Asked.Count <= 2, $"{what}: it was tried again");
        }
        // With a yes, the other one ends after it.
        var (own, mine) = Ready();
        var other = own.Add("Lab", secret: null, text: Overlapping);
        own.Connect(other);
        var question = Waits(own);
        own.Actions.Connect(mine, instead: [other]);
        own.Loop.Settle();
        That(other.IsUp, "ended before the answer");
        Answer(own, question);
        own.Pass(40);
        That(!other.IsActive && mine.IsUp, $"after the answer: {other.Connection}, {mine.Connection}");

        // Another connection of that profile by then is not what the user agreed to.
        (own, mine) = Ready();
        other = own.Add("Lab", secret: null, text: Overlapping);
        own.Connect(other);
        question = Waits(own);
        own.Actions.Connect(mine, instead: [other]);
        own.Loop.Settle();
        own.Disconnect(other);
        own.Connect(other);
        Answer(own, question);
        own.Pass(40);
        That(other.IsUp, $"one that came meanwhile was ended: {other.Connection}");
    }

    private static void TooLate()
    {
        foreach (var (what, act) in new (string, Action<World, ProfileState>)[]
        {
            ("cancelled", (world, work) => work.Act.Execute(null)),
            ("deleted", (world, work) =>
            {
                work.Delete.Execute(null);
                ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
            }),
            ("deleted by the command", (world, _) => Shell.Start(world, "rm", "work", "--yes").Ends(0)),
            ("renamed by the command", (world, _) => Shell.Start(world, "set", "work", "name=Office").Ends(0)),
            ("changed by hand", (world, _) => world.Files.Contents[Name] = [.. FileOf(world), (byte)' ']),
            ("the app ends", (world, _) =>
            {
                world.Actions.Quit();
                (world.App.Dialog as QuitQuestion)?.Quit.Execute(null);
            })
        })
        {
            var (world, work) = Ready();
            var question = Waits(world);
            world.Connect(work);
            act(world, work);
            world.Loop.Settle();
            Answer(world, question);
            world.Pass(60);
            Same(0, Sent(world), $"{what}: sent");
            That(!work.IsActive, $"{what}: {work.Connection}");
            IsWiped(world, what);
        }
    }

    private static void OtherServer()
    {
        var (world, work) = Ready();
        var file = JsonNode.Parse(FileOf(world))!;
        file["config"] = Convert.ToBase64String(world.Protector.Protect(Encoding.UTF8.GetBytes(Profile.Replace("vpn.example.com", "vpn.example.net")), "configuration"));
        world.Files.Contents[Name] = Encoding.UTF8.GetBytes(file.ToJsonString());
        world.Restart();
        work = world.Find("Work");
        var question = Waits(world);
        world.Connect(work);
        Same("vpn.example.net:1194", (work.Connection as Connection.Confirming)?.Server, "the server of the configuration, and not the one beside it");
        Answer(world, question);
        Same(Refusal.Altered, Failed(work).Refused, "another server");
        That(Sent(world) == 0 && work.Failure!.Facts.Any(fact => fact.Link == Texts.UpdateIt), "sent, or no way out");
    }

    // MARK: show and copy

    private static void Shows()
    {
        var (world, work) = Ready();
        That(work is { HasCode: false, IsCodeHidden: true, ShowsHiddenCode: true, GivesCodes: true, CanCopyPasswordAndCode: true }, "the code is there, or nothing to show it");
        That(!work.HiddenCode.Any(char.IsDigit), "digits in place of a hidden code");
        var question = Waits(world);
        work.ShowCode.Execute(null);
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        That(work is { IsAsking: true, HasCode: false }, "it is there before the answer");
        Answer(world, question);
        Asked(world, 1, "two clicks");
        Same(Code(Start), work.Code?.Current, "the code");
        IsWiped(world, "shown");
        // The next code comes by itself within the minute.
        world.Pass(30);
        Same(Code(Start.AddSeconds(30)), work.Code?.Current, "the next code");
        work.CopyCode.Execute(null);
        world.Loop.Settle();
        Asked(world, 1, "a copy within the minute");
        world.Pass(31);
        That(work is { HasCode: false, IsCodeHidden: true }, "still there after a minute");
        IsWiped(world, "hidden");
        // A lost key, and one that Windows cannot use now.
        Says(world, HelloOutcome.Unavailable);
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        Same(Refusal.Unavailable, Failed(work).Refused, "unavailable");
        Says(world, HelloOutcome.Confirmed);
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        That(work is { HasCode: true, HasFailure: false }, "the old reason stays");
    }

    private static void Hides()
    {
        foreach (var (what, act) in new (string, Action<World>)[]
            { ("locked", world => world.Actions.Locks()), ("falls asleep", world => world.Actions.FallsAsleep()), ("has slept", world => world.Sleep(3600)), ("Windows ends", world => world.Actions.WindowsEnds()) })
        {
            var (world, work) = Ready();
            work.ShowCode.Execute(null);
            world.Loop.Settle();
            That(work.HasCode, "not shown");
            act(world);
            That(!work.HasCode && work.IsCodeHidden, $"{what}: it is still there");
            world.Pass(5);
            That(!work.HasCode, $"{what}: it is there again");
        }
        // An answer from before does not count after it.
        var (own, mine) = Ready();
        var question = Waits(own);
        mine.CopyCode.Execute(null);
        own.Loop.Settle();
        own.Actions.Locks();
        Answer(own, question);
        That(!mine.HasCode && own.Clipboard.Text == null, "an answer from before the lock");
        IsWiped(own, "locked");
    }

    private static void Copies()
    {
        foreach (var (what, copy, expected) in new (string, Func<ProfileState, Command>, string)[]
            { ("the code", work => work.CopyCode, Code(Start)), ("both", work => work.CopyPassword, Password + Code(Start)) })
        {
            var (world, work) = Ready();
            Says(world, HelloOutcome.Cancelled);
            copy(work).Execute(null);
            world.Loop.Settle();
            That(world.Clipboard.Text == null && !work.HasFailure && !work.HasCode, $"{what}: copied without a yes");
            Says(world, HelloOutcome.Confirmed);
            copy(work).Execute(null);
            world.Loop.Settle();
            Same(expected, world.Clipboard.Text, what);
            Asked(world, 2, what);
        }
    }

    // MARK: a lost connection

    private static (World, ProfileState) Up(bool reconnects = true)
    {
        var (world, work) = Ready(reconnects);
        world.Connect(work);
        world.Pass(600);
        That(work.IsUp, $"not connected, but {work.Connection}");
        world.Hello.Asked.Clear();
        world.Desktop.Notices.Clear();
        return (world, work);
    }

    private static void Reconnects()
    {
        var (world, work) = Up();
        // Also while the PC is locked.
        world.Actions.Locks();
        for (var i = 0; i < 2; i++)
        {
            ReconnectChecks.Drop(world, work);
            world.Pass(60);
            That(work.IsUp, $"drop {i}: {work.Connection}");
            world.Pass(600);
        }
        Asked(world, 0, "a lost connection");
        Same(3, Sent(world), "connects");
        IsWiped(world, "connected again");
        // Another name has nothing to do with it.
        Shell.Start(world, "set", "work", "name=Office").Ends(0);
        ReconnectChecks.Drop(world, work);
        world.Pass(60);
        That(work.IsUp, $"renamed: {work.Connection}");
        Asked(world, 0, "renamed");
    }

    private static void ReconnectsNot()
    {
        foreach (var (what, act) in new (string, Action<World>)[]
        {
            ("slept", world => { world.Actions.FallsAsleep(); world.Sleep(3600); world.Actions.WokeUp(); world.Pass(120); }),
            ("slept, and Windows did not say so", world => { world.Sleep(3600); world.Pass(120); }),
            ("the app was started again", world => ReconnectChecks.Restart(world)),
            ("another password", world => new Shell(world) { Input = "another"u8.ToArray() }.Run("secret", "work", "password").Ends(0))
        })
        {
            var (world, work) = Up();
            act(world);
            work = world.Find("Work");
            world.Hello.Asked.Clear();
            world.Desktop.Notices.Clear();
            var before = Sent(world);
            world.Pass(3);
            That(work.IsUp, $"{what}: the connection is gone: {work.Connection}");
            ReconnectChecks.Drop(world, work);
            world.Pass(600);
            Same(StopReason.NeedsConfirmation, Failed(work).Stopped, $"{what}: why it stopped");
            That(Sent(world) == before && world.Hello.Asked.Count == 0, $"{what}: it asks or connects by itself");
            var notice = world.Desktop.Notices.Single();
            That(notice.Connects && notice.Text == Texts.NoticeConfirm, $"{what}: {notice}");
            // The click is the wish to connect, once.
            world.Actions.Open(notice);
            world.Loop.Settle();
            world.Pass(40);
            That(work.IsUp, $"{what}: after the click: {work.Connection}");
            Asked(world, 1, $"{what}: the click");
            world.Disconnect(work);
            world.Actions.Open(notice);
            world.Loop.Settle();
            That(!work.IsActive, $"{what}: an old notification connects");
        }
        // It sleeps while it waits for the next try.
        var (own, mine) = Up();
        ReconnectChecks.Drop(own, mine);
        own.Actions.FallsAsleep();
        own.Sleep(3600);
        own.Actions.WokeUp();
        own.Pass(120);
        Same(StopReason.NeedsConfirmation, Failed(mine).Stopped, "slept while it waited");
        Asked(own, 0, "slept while it waited");
        // Of the command line: this app has no secrets of it.
        (own, mine) = Ready(reconnects: true);
        Shell.Start(own, "connect", "work").Ends(0);
        own.Pass(600);
        That(mine.IsUp, $"the command has connected, and here it is {mine.Connection}");
        own.Hello.Asked.Clear();
        ReconnectChecks.Drop(own, mine);
        own.Pass(60);
        Same(StopReason.NeedsConfirmation, Failed(mine).Stopped, "of the command line");
        // Off: nothing is kept, and it is as for every other profile.
        (own, mine) = Up(reconnects: false);
        ReconnectChecks.Drop(own, mine);
        own.Pass(60);
        Same((StopReason?)null, Failed(mine).Stopped, "does not reconnect");
        Asked(own, 0, "does not reconnect");
    }

    // MARK: the editor

    private static void Edits()
    {
        var (world, work) = Ready();
        var before = FileOf(world);
        foreach (var outcome in new[] { HelloOutcome.Cancelled, HelloOutcome.Unavailable })
        {
            var edit = Edit(world, work);
            (edit.Name, edit.Password) = ("Office", "another");
            edit.Secret.Text = "GEZDGNBVGY3TQOJQ";
            Says(world, outcome);
            Save(world, edit);
            That(world.App.Dialog == edit && edit is { Name: "Office", Password: "another", Secret.IsAdded: true, IsSaving: false }, $"{outcome}: what was typed is gone");
            That(edit.Problem!.EndsWith(Texts.NothingSaved) && before.AsSpan().SequenceEqual(FileOf(world)), $"{outcome}: {edit.Problem}");
            // The same form, and now a yes.
            world.Hello.Asked.Clear();
            Says(world, HelloOutcome.Confirmed);
            if (outcome == HelloOutcome.Cancelled) continue;
            Save(world, edit);
            That(!world.App.HasDialog, $"not saved: {edit.Problem}");
            Asked(world, 1, "a password and a code secret");
        }
        world.Connect(work);
        Same("another" + Code(Start, "GEZDGNBVGY3TQOJQ"), world.Service.Connects.Single().Secret, "the new sign-in");
        world.Disconnect(work);
        world.Hello.Asked.Clear();
        // What is no secret asks nobody.
        var other = Edit(world, work);
        (other.Name, other.UserName) = ("Third", "bob");
        Save(world, other);
        That(!world.App.HasDialog && work is { Name: "Third", IsProtected: true }, $"not saved: {other.Problem}");
        Asked(world, 0, "name and user name");
        // Without the code.
        other = Edit(world, work);
        other.Secret.Remove.Execute(null);
        Save(world, other);
        That(!work.HasSecret && work.IsProtected, "the code secret is still there");
        Asked(world, 1, "no code any more");
    }

    private static void EditsNot()
    {
        // Our Cancel first only ends the question.
        var (world, work) = Ready();
        var before = FileOf(world);
        var edit = Edit(world, work);
        edit.Password = "another";
        var question = Waits(world);
        Save(world, edit);
        edit.Close.Execute(null);
        world.Loop.Settle();
        That(world.App.Dialog == edit && edit is { IsSaving: false, Password: "another" }, "the form is gone, or still waits");
        Answer(world, question);
        That(before.AsSpan().SequenceEqual(FileOf(world)) && world.App.Dialog == edit, "a late yes has saved");
        edit.Close.Execute(null);
        That(!world.App.HasDialog, "it does not close");

        // The form is gone while Windows asks.
        edit = Edit(world, work);
        edit.Secret.Text = "GEZDGNBVGY3TQOJQ";
        question = Waits(world);
        Save(world, edit);
        world.App.Dialog = null;
        Answer(world, question);
        That(before.AsSpan().SequenceEqual(FileOf(world)), "a form that is gone has saved");
        IsWiped(world, "the form is gone");

        // Somebody else has changed it meanwhile.
        edit = Edit(world, work);
        edit.Password = "another";
        question = Waits(world);
        Save(world, edit);
        Shell.Start(world, "set", "work", "username=bob").Ends(0);
        Answer(world, question);
        That(edit.Problem!.StartsWith(Texts.HelloChanged) && Encoding.UTF8.GetString(FileOf(world)).Contains("bob"), $"changed meanwhile: {edit.Problem}");

        // Or deleted it.
        (world, work) = Ready();
        edit = Edit(world, work);
        edit.Password = "another";
        question = Waits(world);
        Save(world, edit);
        Shell.Start(world, "rm", "work", "--yes").Ends(0);
        Answer(world, question);
        That(!world.Files.Contents.ContainsKey(Name) && world.App.Profiles.Count == 0, "a deleted one is there again");
    }

    private static void EnterAgain()
    {
        var (world, work) = Ready();
        world.Hello.Lose();
        world.Connect(work);
        Same(Refusal.KeyLost, Failed(work).Refused, "the key is gone");
        var before = FileOf(world);
        work.Failure!.Facts.Single(fact => fact.Link == Texts.UpdateIt).Open!.Execute(null);
        world.Loop.Settle();
        var edit = (EditState)world.App.Dialog!;
        edit.Password = "another";
        Save(world, edit);
        That(edit.Problem!.StartsWith(Texts.HelloKeyLost) && before.AsSpan().SequenceEqual(FileOf(world)), $"the password alone: {edit.Problem}");
        edit.Secret.Text = Secret;
        world.Hello.Asked.Clear();
        Save(world, edit);
        That(!world.App.HasDialog && work is { IsProtected: true, HasFailure: false }, $"both: {edit.Problem}");
        Same("make,sign,sign", string.Join(',', world.Hello.Asked), "the questions");
        world.Connect(work);
        Same("another" + Code(Start), world.Service.Connects.Single().Secret, "the sign-in");
    }

    private static void Account()
    {
        var world = new World();
        world.App.StartAdd();
        new Shell(world).Run("add", "Mail", "--type", "code").Ends(0);
        new Shell(world) { Input = Encoding.UTF8.GetBytes(Password) }.Run("secret", "mail", "password").Ends(0);
        new Shell(world) { Input = Encoding.UTF8.GetBytes(Secret) }.Run("secret", "mail", "totp").Ends(0);
        var mail = world.Find("Mail");
        mail.Edit.Execute(null);
        world.Loop.Settle();
        var edit = (AccountState)world.App.Dialog!;
        That(edit is { OffersHello: true, CanProtect: true }, "not offered");
        edit.IsProtected = true;
        Save(world, edit);
        That(mail is { IsProtected: true, IsCodeHidden: true, ShowsNoCode: false } && mail.SavedPasswordNote == Texts.AccountPasswordHello, $"not protected: {edit.Problem}");
        world.Hello.Asked.Clear();
        mail.CopyPasswordAlone.Execute(null);
        world.Loop.Settle();
        Same(Password, world.Clipboard.Text, "the password");
        mail.CopyCode.Execute(null);
        world.Loop.Settle();
        Same(Code(Start), world.Clipboard.Text, "the code");
        Asked(world, 1, "two copies within a minute");
        world.Pass(61);
        Says(world, HelloOutcome.Unavailable);
        mail.ShowCode.Execute(null);
        world.Loop.Settle();
        That(mail.Failure is { } card && card.Facts.Any(fact => fact.Link == Texts.TryAgain), "nothing to try again with");
    }

    // MARK: the command line

    private static void Commands()
    {
        var (world, work) = Ready();
        void Asks(int times, string what, Shell shell, bool showsCode = false)
        {
            world.Hello.Asked.Clear();
            shell.Run(what.Split(' ')).Ends(0, what, showsCode);
            Asked(world, times, what);
            Same(times > 0, shell.Errors.Contains("Confirm with Windows Hello"), $"{what}: what it is for: {shell.Errors}");
            IsWiped(world, what);
        }
        foreach (var what in new[] { "list", "list --json", "show work", "show work --json", "log work", "diagnose", "default work", "set work name=Office", "set work username=bob otp_delivery=combined", "set work require_auth=always", "export work -o " + Path.Combine(Folder, "hello.passtunnel") })
            Asks(0, what, new(world));
        var shell = new Shell(world);
        Asks(1, "code work", shell, showsCode: true);
        That(shell.Output.StartsWith(CodeState.Group(Code(Start))) && shell.Errors == "Confirm with Windows Hello to show the code of Office…\n", shell.Errors);
        shell = new(world);
        Asks(1, "copy work code", shell);
        Same(Code(Start), shell.Copied?.Text, "the copied code");
        Asks(1, "secret work password", new(world) { Input = "another"u8.ToArray() });
        Asks(1, "secret work totp", new(world) { Input = "GEZDGNBVGY3TQOJQ"u8.ToArray() }, showsCode: true);
        Same(Code(Start, "GEZDGNBVGY3TQOJQ"), ((string?)new Shell(world).Run("code", "work", "--json").Json(0)["code"]), "the new code");
        // Nobody is asked before the end is certain.
        Asks(0, "rm work --yes", new(world));
        var shown = Shell.Start(world, "help").Ends(0);
        That(shown.Contains("--no-auth-prompt"), "not in the help");

        (world, _) = Ready();
        var row = new Shell(world).Run("list", "--json").Json(0)[0]!;
        Same((true, "always"), ((bool)row["protected"]!, (string?)row["require_auth"]), "the list");
        Shell.Start(world, "set", "work", "require_auth=off").Ends(0);
        That(new Shell(world).Run("list", "--json").Json(0)[0]!["protected"] == null, "a profile that is not protected has something new");
    }

    private static void CommandsRefused()
    {
        var (world, _) = Ready();
        var before = FileOf(world);
        var all = new[] { "code work", "code work -c", "copy work code", "secret work password", "secret work totp", "set work require_auth=off", "set work otp_mode=none", "set work password_mode=ask otp_mode=ask", "connect work" };
        foreach (var what in all)
        {
            void Fails(string code, int exit, string also = "")
            {
                world.Hello.Asked.Clear();
                var shell = new Shell(world) { Input = what.Contains("totp") ? Encoding.UTF8.GetBytes(Secret) : "another"u8.ToArray() };
                if (what.StartsWith("copy")) Same(exit, shell.Run([.. what.Split(' '), .. also.Split(' ', StringSplitOptions.RemoveEmptyEntries)]).Exit, $"{what}: {code}");
                else shell.Run([.. what.Split(' '), "--json", .. also.Split(' ', StringSplitOptions.RemoveEmptyEntries)]).Fails(exit, code, $"{what}{also}");
                That(shell.Copied == null && Sent(world) == 0 && before.AsSpan().SequenceEqual(FileOf(world)), $"{what}: something was done");
                IsWiped(world, what);
            }
            Says(world, HelloOutcome.Cancelled);
            Fails("auth_cancelled", 4);
            Says(world, HelloOutcome.Unavailable);
            Fails("auth_unavailable", 4);
            Says(world, HelloOutcome.Confirmed);
            Fails("auth_unavailable", 4, " --no-auth-prompt");
            Asked(world, 0, $"{what} --no-auth-prompt");
        }
        world.Hello.Replace();
        // Nobody needs the key for what does not stay.
        foreach (var what in all.Where(what => !what.StartsWith("copy") && !what.Contains("password_mode=ask")))
            new Shell(world) { Input = what.Contains("totp") ? Encoding.UTF8.GetBytes(Secret) : "another"u8.ToArray() }.Run([.. what.Split(' '), "--json"]).Fails(1, "keychain_error", what);
        That(before.AsSpan().SequenceEqual(FileOf(world)) && Sent(world) == 0, "something was done with another key");
    }

    private static void ShellConnects()
    {
        var (world, work) = Ready();
        var question = Waits(world);
        var shell = Shell.Start(world, "connect", "work", "--json");
        That(!shell.IsOver && shell.Errors.Contains("Confirm with Windows Hello to send your sign-in to vpn.example.com:1194…"), shell.Errors);
        Same(0, Sent(world), "sent before the answer");
        Answer(world, question);
        Same("connected", (string?)shell.Json(0)["state"], "the state");
        Same(Password + Code(Start), world.Service.Connects.Single().Secret, "the sign-in");
        Asked(world, 1, "a connect, with lines that Windows did not set");
        IsWiped(world, "connected");
        world.Loop.Settle();
        Shell.Start(world, "disconnect", "work").Ends(0);
        // The service is the first to refuse, as over SSH.
        world.Hello.Asked.Clear();
        world.Service.Fail(ServiceState.NoAccess);
        new Shell(world).Run("connect", "work", "--json").Fails(5, "helper_unavailable");
        Asked(world, 0, "without the service");
    }

    private static void ShellConnectEnds()
    {
        foreach (var (what, act, code, exit) in new (string, Action<World, Shell>, string, int)[]
        {
            ("Ctrl-C", (_, shell) => shell.Cancel(), "cancelled", 130),
            ("the time is over", (world, _) => world.Pass(31), "timeout", 7),
            ("changed", (world, _) => world.Files.Contents[Name] = [.. FileOf(world), (byte)' '], "destination_changed", 6),
            ("deleted", (world, _) => world.Files.Contents.Remove(Name), "profile_not_found", 3)
        })
        {
            var (world, _) = Ready();
            var question = Waits(world);
            var shell = Shell.Start(world, "connect", "work", "--timeout", "30", "--json");
            act(world, shell);
            world.Loop.Settle();
            Answer(world, question);
            world.Pass(1);
            shell.Fails(exit, code, what);
            Same(0, Sent(world), $"{what}: sent");
            IsWiped(world, what);
        }
        foreach (var what in new[] { "code work", "set work require_auth=off" })
        {
            var (world, _) = Ready();
            var before = FileOf(world);
            var question = Waits(world);
            var shell = Shell.Start(world, [.. what.Split(' '), "--json"]).Cancel();
            shell.Fails(130, "cancelled", what);
            Answer(world, question);
            That(before.AsSpan().SequenceEqual(FileOf(world)), $"{what}: saved after Ctrl-C");
        }
    }

    private static void Sets()
    {
        var world = new World();
        world.Add();
        var shell = Shell.Start(world, "set", "work", "require_auth=always");
        Same("Saved.", shell.Ends(0), "on");
        Same("make,sign,sign", string.Join(',', world.Hello.Asked), "the questions");
        That(world.Find("Work").IsProtected, "the window does not know of it");
        That(Shell.Start(world, "show", "work").Ends(0).Contains("protected by Windows Hello"), "show");
        // All that it protected goes, and with it the protection.
        world.Hello.Asked.Clear();
        shell = Shell.Start(world, "set", "work", "password_mode=ask", "otp_mode=ask");
        shell.Ends(0);
        That(shell.Errors.Contains("require_auth is off now") && world.Hello.Asked.Count == 1 && !world.Find("Work").IsProtected, shell.Errors);
        That(new Shell(world).Run("set", "work", "require_auth=always", "--json").Fails(2, "invalid_argument").Contains("passtunnel secret"), "nothing to protect");
        new Shell(world).Run("set", "work", "require_auth=connect", "--json").Fails(2, "invalid_argument");
    }

    /// Nobody is asked a second time for that.
    private static void Redacts()
    {
        var (world, _) = Ready();
        var said = FakeService.Connected with { ProfileId = "work", LeftOut = [$"ifconfig-ipv6 {Password}: no IPv6"] };
        world.Service.Connect = _ => Task.FromResult(said);
        var shell = new Shell(world).Run("connect", "work", "--json");
        shell.Json(0);
        Asked(world, 1, "a server that repeats the password");
        Shell.Start(world, "log", "work").Ends(0);
        Asked(world, 1, "the log");
        // Somebody else has begun it, so this command does not know the password. It says at least that there is something, to a program as well.
        foreach (var isJson in new[] { false, true })
        {
            (world, _) = Ready();
            world.Service.Put(new("connecting", ProfileId: "work"));
            shell = new Shell(world).Run(["connect", "work", .. isJson ? ["--json"] : Array.Empty<string>()]);
            world.Service.Put(said);
            world.Pass(4);
            if (isJson) Same("Windows did not set all that the server has sent. PassTunnel shows what.", (string?)shell.Json(0)["not_set"]!.AsArray().Single(), "for a program");
            else shell.Ends(0);
            Same(1, shell.Errors.Split("PassTunnel shows what.").Length - 1, $"for people: {shell.Errors}");
            That(world.Hello.Asked.Count == 0, "it asks");
        }
    }

    // MARK: MCP

    private static void Mcp()
    {
        const string connect = """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"connect","arguments":{"profile_id":"work","timeout_seconds":30}}}""";
        Shell Serve(World world, params string[] also)
        {
            var shell = new Shell(world) { ShowsOutput = false }.Run(["mcp", "--allow-connect", .. also]);
            Send(shell, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"checks","version":"1"}}}""");
            Send(shell, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            return shell;
        }
        void Send(Shell shell, string line) => shell.Give(Encoding.UTF8.GetBytes(line + "\n"));
        string Last(Shell shell) => shell.Raw.TrimEnd('\n').Split('\n')[^1];

        var (world, _) = Ready();
        var server = Serve(world);
        That(server.Raw.Contains("Windows Hello question"), "the instructions say nothing of it");
        Send(server, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_profiles"}}""");
        That(Last(server).Contains("\\\"protected\\\":true"), Last(server));
        var question = Waits(world);
        Send(server, connect);
        That(world.Hello.Asked.Count == 1 && Sent(world) == 0 && !Last(server).Contains("\"id\":7"), "it does not ask, or not wait");
        Answer(world, question);
        That(Last(server).Contains("\"id\":7") && Last(server).Contains("connected"), Last(server));
        Same(1, Sent(world), "connects");

        foreach (var (what, act, word) in new (string, Action<World, Shell>, string?)[]
        {
            ("no", (world, _) => Says(world, HelloOutcome.Cancelled), "auth_cancelled"),
            ("not now", (world, _) => Says(world, HelloOutcome.Unavailable), "auth_unavailable"),
            ("the request is cancelled", (_, shell) => Send(shell, """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}"""), null),
            ("the time is over", (world, _) => world.Pass(31), "timeout"),
            ("the server ends", (_, shell) => shell.Cancel(), null)
        })
        {
            (world, _) = Ready();
            server = Serve(world);
            if (word is "auth_cancelled" or "auth_unavailable") act(world, server);
            else question = Waits(world);
            Send(server, connect);
            if (word is not ("auth_cancelled" or "auth_unavailable"))
            {
                act(world, server);
                world.Loop.Settle();
                Answer(world, question);
            }
            world.Pass(1);
            var isAnswered = server.Raw.Contains("\"id\":7");
            if (what == "the server ends") That(server.IsOver && (!isAnswered || Last(server).Contains("cancelled")), $"{what}: {Last(server)}");
            else That(word == null ? !isAnswered : isAnswered && Last(server).Contains(word), $"{what}: {Last(server)}");
            Same(0, Sent(world), $"{what}: sent");
            That(!world.Find("Work").IsActive, $"{what}: {world.Find("Work").Connection}");
        }
        (world, _) = Ready();
        server = Serve(world, "--no-auth-prompt");
        Send(server, connect);
        That(Last(server).Contains("auth_unavailable") && world.Hello.Asked.Count == 0, Last(server));
    }
}
