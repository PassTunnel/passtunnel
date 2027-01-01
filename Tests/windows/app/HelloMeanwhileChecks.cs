using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// What happens between the answer of the user and its use, and what fails then.
internal static partial class HelloAppChecks
{
    public static IReadOnlyList<(string Name, Action Check)> Meanwhile { get; } =
    [
        ("hello app: after a sleep nothing that was confirmed before is sent", SleepsBefore),
        ("hello app: a sign-in that is out may come up after a sleep, and is not kept", SleepsAfter),
        ("hello app: a try to connect again ends with a sleep", SleepsWhileTrying),
        ("hello shell: after a sleep a connect sends nothing", ShellSleeps),
        ("hello app: only the profile that was confirmed is sent", ChangedBefore),
        ("hello app: a form that saves takes nothing new", TakesNothing),
        ("hello app: a form does not save what it shows protected without protection", Stale),
        ("hello app: a profile of an old version stays the same one when it gets protected", OldProfile),
        ("hello app: a connection that comes back during the question ends as agreed", EndsAgreed),
        ("hello app: a connection that stays is still made again", KeepsOther),
        ("hello app: one secret that cannot be read does not stop the other", OneUnreadable),
        ("hello app: without memory to keep it, the connection stays and is not made again", CannotKeep),
        ("hello app: a password that cannot be copied does not hide the connection", CannotCopy),
        ("hello shell: what was typed for a protected profile is not saved without protection", TypedStale),
        ("hello shell: what the profile has saved does not come out, and nothing of it stays", RedactsSaved)
    ];

    private static void Sleeps(World world, double seconds = 20)
    {
        world.Actions.FallsAsleep();
        world.Time.Set(world.Time.GetUtcNow().AddSeconds(seconds));
        world.Actions.WokeUp();
        world.Loop.Settle();
    }

    /// A connection that is up is lost, and the app does not make it again.
    private static void IsNotKept(World world, ProfileState work, string what)
    {
        world.Pass(600);
        That(work.IsUp, $"{what}: not up, but {work.Connection}");
        world.Hello.Asked.Clear();
        var before = Sent(world);
        ReconnectChecks.Drop(world, work);
        world.Pass(120);
        Same(StopReason.NeedsConfirmation, Failed(work).Stopped, $"{what}: why it stopped");
        That(Sent(world) == before && world.Hello.Asked.Count == 0, $"{what}: it was made again");
    }

    // MARK: sleep

    private static void SleepsBefore()
    {
        foreach (var (what, sleep) in new (string, Action<World>)[]
        {
            ("Windows says so", world => Sleeps(world)),
            ("Windows does not say so", world => world.Sleep(3600)),
            ("it only falls asleep", world => { world.Actions.FallsAsleep(); world.Loop.Settle(); })
        })
        {
            var (world, work) = Ready(reconnects: true);
            world.Connect(work);
            world.Disconnect(work);
            world.Connect(work);
            That(work.Connection is Connection.WaitingForCode, $"{what}: no fresh code: {work.Connection}");
            sleep(world);
            Same((FailureKind.NotConfirmed, (Refusal?)Refusal.Slept), (Failed(work).Kind, Failed(work).Refused), what);
            world.Pass(120);
            Same(1, Sent(world), $"{what}: sent");
            IsWiped(world, what);
            world.Actions.WokeUp();
            world.Hello.Asked.Clear();
            world.Connect(work);
            world.Pass(40);
            That(work.IsUp, $"{what}: once more: {work.Connection}");
            Asked(world, 1, $"{what}: once more");
        }
        // In the last moment, when this thread has nothing more to say.
        var (own, mine) = Ready();
        own.Service.Opening = () => own.Time.Set(own.Time.GetUtcNow().AddSeconds(60));
        own.Connect(mine);
        Same((0, (Refusal?)Refusal.Slept), (Sent(own), Failed(mine).Refused), "slept while the pipe opened");
        // The code was not used.
        own.Connect(mine);
        That(mine.IsUp, $"once more: {mine.Connection}");
        // The answer is from before, and comes after it.
        (own, mine) = Ready();
        var lab = own.Add("Lab", secret: null, text: Overlapping);
        own.Connect(lab);
        var question = Waits(own);
        own.Actions.Connect(mine, instead: [lab]);
        own.Loop.Settle();
        own.Time.Set(own.Time.GetUtcNow().AddSeconds(60));
        Answer(own, question);
        Same((1, (Refusal?)Refusal.Slept), (Sent(own), Failed(mine).Refused), "slept with the answer");
        That(lab.IsUp, "slept with the answer, and the other one was ended");
        // A question that is still open afterwards is a new one.
        question = Waits(own);
        own.Connect(mine);
        own.Sleep(60);
        own.Pass(2);
        Answer(own, question);
        own.Pass(40);
        That(mine.IsUp, $"answered after the sleep: {mine.Connection}");
    }

    private static void SleepsAfter()
    {
        foreach (var isSaid in new[] { true, false })
        {
            var (world, work) = Ready(reconnects: true);
            var (reply, usual) = (new TaskCompletionSource(), world.Service.Connect);
            world.Service.Connect = async request =>
            {
                await reply.Task;
                return await usual(request);
            };
            world.Service.BeginsLate = true;
            world.Connect(work);
            Same((1, true), (Sent(world), work.Connection is Connection.Connecting), $"it is {work.Connection}");
            if (isSaid) Sleeps(world);
            // Too short for what looks at the network, and nobody has said anything.
            else world.Time.Set(world.Time.GetUtcNow().AddSeconds(20));
            reply.SetResult();
            world.Loop.Settle();
            That(work.IsUp, $"the connection is gone: {work.Connection}");
            IsWiped(world, "slept");
            world.Service.Reset();
            IsNotKept(world, work, $"slept, Windows says so: {isSaid}");
        }
        // Without a sleep it is kept.
        var (own, mine) = Up();
        ReconnectChecks.Drop(own, mine);
        own.Pass(60);
        That(mine.IsUp, $"without a sleep: {mine.Connection}");
    }

    private static void SleepsWhileTrying()
    {
        foreach (var isSaid in new[] { true, false })
        {
            // With a code that is good for longer than the app waits after a sleep.
            var (world, work) = Ready(reconnects: true, secret: $"otpauth://totp/Acme:alice?secret={Secret}&issuer=Acme&period=300");
            world.Connect(work);
            That(work.IsUp, $"not connected, but {work.Connection}");
            ReconnectChecks.Drop(world, work);
            world.Pass(10);
            That(work.Connection is Connection.WaitingForCode, $"no wait for a code: {work.Connection}");
            if (isSaid) Sleeps(world);
            else world.Sleep(60);
            Same(StopReason.NeedsConfirmation, Failed(work).Stopped, $"why it stopped, Windows says so: {isSaid}");
            world.Pass(600);
            Same(1, Sent(world), "sent");
            That(world.Desktop.Notices[^1].Connects, "the notification does not offer to connect");
            IsWiped(world, "slept");
        }
    }

    private static void ShellSleeps()
    {
        var (world, _) = Ready();
        Shell.Start(world, "connect", "work").Ends(0);
        Shell.Start(world, "disconnect", "work").Ends(0);
        var shell = Shell.Start(world, "connect", "work", "--json");
        That(!shell.IsOver && shell.Errors.Contains("Waiting for a fresh code"), shell.Errors);
        world.Sleep(60);
        world.Pass(2);
        That(shell.Fails(4, "auth_unavailable").Contains("Your sign-in was not sent."), "what became of the sign-in");
        Same(1, Sent(world), "sent");
        IsWiped(world, "slept");
    }

    // MARK: the profile

    private static void ChangedBefore()
    {
        Action<World> Password(string text) => world => new Shell(world) { Input = Encoding.UTF8.GetBytes(text) }.Run("secret", "work", "password").Ends(0);
        foreach (var (what, act) in new (string, Action<World>)[]
        {
            ("another password", Password("another")),
            ("another name", world => Shell.Start(world, "set", "work", "name=Office").Ends(0)),
            ("one byte", world => world.Files.Contents[Name] = [.. FileOf(world), (byte)' ']),
            ("a file that cannot be read", world => world.Files.Contents[Name] = [1])
        })
        {
            // While it waits for a fresh code.
            var (world, work) = Ready();
            world.Connect(work);
            world.Disconnect(work);
            world.Connect(work);
            That(work.Connection is Connection.WaitingForCode, $"no fresh code: {work.Connection}");
            act(world);
            var wasOpened = false;
            world.Service.Opening = () => wasOpened = true;
            world.Pass(60);
            That(!wasOpened, $"{what}: it opens the pipe for that");
            Same((1, (Refusal?)Refusal.Changed), (Sent(world), Failed(work).Refused), $"{what}, while it waited");
            IsWiped(world, what);

            // While the pipe opens.
            foreach (var isShell in new[] { false, true })
            {
                (world, work) = Ready();
                var content = FileOf(world);
                // As another process does it: this one reads nothing meanwhile.
                world.Service.Opening = () => world.Files.Contents[Name] = [.. content, (byte)' '];
                if (isShell) Shell.Start(world, "connect", "work", "--json").Fails(6, "destination_changed", what);
                else
                {
                    world.Connect(work);
                    Same(Refusal.Changed, Failed(work).Refused, "in the last moment");
                }
                Same(0, Sent(world), "sent in the last moment");
                // Its code was not used. The app looks again when its window is there.
                world.Actions.CheckService();
                world.Connect(world.Find("Work"));
                That(world.Find("Work").IsUp, $"once more: {world.Find("Work").Connection}");
            }
        }
        // A try to connect again.
        foreach (var inPipe in new[] { false, true })
        {
            var (world, work) = Up();
            ReconnectChecks.Drop(world, work);
            var file = JsonNode.Parse(FileOf(world))!;
            file["profile"]!["username"] = "bob";
            void Change() => world.Files.Contents[Name] = Encoding.UTF8.GetBytes(file.ToJsonString());
            if (inPipe) world.Service.Opening = Change;
            else Change();
            world.Pass(60);
            That(work.IsUp, $"only the user name is another one: {work.Connection}");
            Same("bob", world.Service.Connects.Last().UserName, "the user name");
        }
        // What is not protected is as before: a change holds from the next connect on.
        var own = new World();
        var mine = own.Add();
        own.Connect(mine);
        own.Disconnect(mine);
        own.Connect(mine);
        Password("another")(own);
        own.Pass(60);
        That(mine.IsUp, $"not protected: {mine.Connection}");
    }

    private static void TakesNothing()
    {
        var (one, two) = (Write("New.ovpn", Profile.Replace("vpn.example.com", "one.example.com")), Write("New2.ovpn", Profile.Replace("vpn.example.com", "two.example.com")));
        string Saved(World world) => Encoding.UTF8.GetString(Stored(world));
        byte[] Stored(World world)
        {
            var store = new ProfileStore(world.Files, world.Protector, World.Library);
            store.Load();
            return store.Config(store.Find("work")!);
        }
        foreach (var (what, act) in new (string, Action<World, EditState>)[]
        {
            ("another file", (world, edit) => world.Actions.ReplaceFile(edit, two)),
            ("a picture", (world, edit) => world.Actions.ReadPicture(edit.Secret, two)),
            ("something to paste", (world, edit) =>
            {
                world.Clipboard.Put("GEZDGNBVGY3TQOJQ", isSecret: false);
                world.Actions.PasteSecret(edit.Secret);
            }),
            ("another secret", (_, edit) => edit.Secret.Text = "GEZDGNBVGY3TQOJQ"),
            ("no secret", (_, edit) => edit.Secret.Remove.Execute(null)),
            // Nobody does that, but what is being saved does not depend on it.
            ("the form is emptied", (_, edit) =>
            {
                edit.Source!.Dispose();
                edit.Secret.Key!.Dispose();
            })
        })
        {
            var (world, work) = Ready();
            var edit = Edit(world, work);
            world.Actions.ReplaceFile(edit, one);
            world.Loop.Until(() => edit.Source != null, "the first file");
            edit.Secret.Text = Secret;
            var question = Waits(world);
            Save(world, edit);
            That(edit.IsSaving, $"{what}: it does not ask: {edit.Problem}");
            var before = (edit.Source, edit.Secret.Key, edit.File);
            act(world, edit);
            That(!edit.Secret.IsReading, $"{what}: it reads");
            // Long enough for a file to be read.
            for (var i = 0; i < 20; i++)
            {
                Thread.Sleep(10);
                world.Loop.Settle();
            }
            That(before == (edit.Source, edit.Secret.Key, edit.File) && edit.Secret is { IsWrong: false, IsRemoved: false, IsTyped: false }, $"{what}: it came into the form");
            Answer(world, question);
            That(!world.App.HasDialog, $"{what}: not saved: {edit.Problem}");
            That(Saved(world).Contains("one.example.com"), $"{what}: another configuration was saved");
            world.Connect(work);
            Same(Password + Code(Start), world.Service.Connects.SingleOrDefault()?.Secret, $"{what}: the sign-in");
        }
        // The file was still being read when Save was pressed.
        var (own, mine) = Ready();
        var form = Edit(own, mine);
        form.Password = "another";
        var open = Waits(own);
        own.Actions.ReplaceFile(form, two);
        form.Save.Execute(null);
        for (var i = 0; i < 20; i++)
        {
            Thread.Sleep(10);
            own.Loop.Settle();
        }
        That(form is { IsSaving: true, Source: null }, "a file came into a form that saves");
        Answer(own, open);
        That(!own.App.HasDialog && Saved(own).Contains("vpn.example.com"), $"not saved: {form.Problem}");
    }

    private static void Stale()
    {
        foreach (var isAccount in new[] { false, true })
        {
            var world = new World();
            if (isAccount)
            {
                new Shell(world).Run("add", "Work", "--type", "code").Ends(0);
                new Shell(world) { Input = Encoding.UTF8.GetBytes(Password) }.Run("secret", "work", "password").Ends(0);
            }
            else world.Add();
            var work = world.Find("Work");
            FormState Open()
            {
                work.Edit.Execute(null);
                world.Loop.Settle();
                return (FormState)world.App.Dialog!;
            }
            void Type(FormState form, string password)
            {
                if (form is EditState edit) edit.Password = password;
                else ((AccountState)form).Password = password;
            }
            string? ProblemOf(FormState form) => form is EditState edit ? edit.Problem : ((AccountState)form).Problem;
            foreach (var wasOn in new[] { true, false })
            {
                Shell.Start(world, "set", "work", $"require_auth={(wasOn ? "always" : "off")}").Ends(0);
                var what = $"account: {isAccount}, it was on: {wasOn}";
                var form = Open();
                Same(wasOn, form.IsProtected, $"{what}: the switch");
                Shell.Start(world, "set", "work", $"require_auth={(wasOn ? "off" : "always")}").Ends(0);
                var before = FileOf(world);
                world.Hello.Asked.Clear();
                Type(form, "another");
                Save(world, form);
                That(before.AsSpan().SequenceEqual(FileOf(world)), $"{what}: it was saved");
                Asked(world, 0, what);
                // The user sees how it is now, and why.
                That(world.App.Dialog is FormState now && now.IsProtected == !wasOn && ProblemOf(now) == Texts.HelloChanged + " " + Texts.NothingSaved, $"{what}: {(world.App.Dialog is FormState it ? ProblemOf(it) : "no form")}");
                form = (FormState)world.App.Dialog!;
                Type(form, "another");
                Save(world, form);
                That(!world.App.HasDialog && !before.AsSpan().SequenceEqual(FileOf(world)), $"{what}: not saved then: {ProblemOf(form)}");
                Same(!wasOn, work.IsProtected, $"{what}: protected");
            }
            // What is no secret may be saved nevertheless.
            var other = Open();
            Shell.Start(world, "set", "work", "require_auth=off").Ends(0);
            if (other is EditState vpn) vpn.Name = "Office";
            else ((AccountState)other).Name = "Office";
            Save(world, other);
            That(!world.App.HasDialog && work is { Name: "Office", IsProtected: false }, $"a name: {ProblemOf(other)}");
        }
    }

    private static void OldProfile()
    {
        static (World, ProfileState) Old()
        {
            var world = new World();
            world.Add();
            var file = JsonNode.Parse(FileOf(world))!.AsObject();
            file.Remove("mark");
            world.Files.Contents[Name] = Encoding.UTF8.GetBytes(file.ToJsonString());
            world.Restart();
            return (world, world.Find("Work"));
        }
        foreach (var byCommand in new[] { false, true })
        {
            var (world, work) = Old();
            world.Connect(work);
            world.Pass(60);
            var before = work.Activity.Count;
            That(work.IsUp && before > 0, $"not connected, but {work.Connection}");
            if (byCommand) Shell.Start(world, "set", "work", "require_auth=always").Ends(0);
            else
            {
                var edit = Edit(world, work);
                edit.IsProtected = true;
                Save(world, edit);
                That(!world.App.HasDialog, $"not saved: {edit.Problem}");
            }
            world.Pass(5);
            That(work is { IsProtected: true, IsUp: true } && work.Activity.Count >= before && world.App.Page == work, $"by a command: {byCommand}: taken for another one: {work.Connection}, {work.Activity.Count}");
        }

        // While it connects.
        var (own, mine) = Old();
        var reply = new TaskCompletionSource<Reply>();
        var usual = own.Service.Connect;
        own.Service.Connect = async request =>
        {
            await reply.Task;
            return await usual(request);
        };
        own.Service.BeginsLate = true;
        own.Connect(mine);
        Shell.Start(own, "set", "work", "require_auth=always").Ends(0);
        reply.SetResult(FakeService.Connected);
        own.Loop.Settle();
        own.Pass(5);
        That(mine.IsUp, $"protected while it connected: {mine.Connection}");

        // One that was deleted and made again is another one, also when it gets protected.
        (own, mine) = Old();
        own.Connect(mine);
        mine.Edit.Execute(null);
        own.Close();
        Shell.Start(own, "disconnect", "work").Ends(0);
        Shell.Start(own, "rm", "work", "--yes").Ends(0);
        Shell.Start(own, "import", Write("Work.ovpn", Profile)).Ends(0);
        new Shell(own) { Input = Encoding.UTF8.GetBytes(Password) }.Run("secret", "work", "password").Ends(0);
        Shell.Start(own, "set", "work", "require_auth=always").Ends(0);
        var store = new ProfileStore(own.Files, own.Protector, World.Library);
        store.Load();
        var made = store.Find("work")!;
        That(made.IsProtected && store.IsReplaced(made with { Mark = null }), "the new one is taken for the old one");
    }

    // MARK: others

    private static (World, ProfileState Work, ProfileState Lab) WithLab()
    {
        var (world, work) = Ready();
        var lab = world.Add("Lab", secret: null, text: Overlapping);
        var edit = Edit(world, lab);
        edit.Reconnects = true;
        Save(world, edit);
        world.Connect(lab);
        world.Pass(600);
        That(lab.IsUp, $"the other one is not connected: {lab.Connection}");
        return (world, work, lab);
    }

    private static void EndsAgreed()
    {
        foreach (var (what, before, during) in new (string, double?, double?)[]
            { ("it waited for its next try", 0, null), ("it is lost during the question", null, 60), ("it waits for its next try at the end", null, 1) })
        {
            var (world, work, lab) = WithLab();
            if (before != null) ReconnectChecks.Drop(world, lab);
            var question = Waits(world);
            world.Actions.Connect(work, instead: [lab]);
            world.Loop.Settle();
            if (during != null) ReconnectChecks.Drop(world, lab);
            world.Pass(during ?? 60);
            That(work.Connection is Connection.Confirming, $"{what}: it does not wait: {work.Connection}");
            Answer(world, question);
            world.Pass(60);
            That(work.IsUp && !lab.IsActive, $"{what}: {lab.Connection}, {work.Connection}");
            world.Pass(600);
            That(work.IsUp && !lab.IsActive, $"{what}: it came again: {lab.Connection}, {work.Connection}");
        }
        // With a no, all of it goes on.
        var (own, mine, other) = WithLab();
        ReconnectChecks.Drop(own, other);
        var asked = Waits(own);
        own.Actions.Connect(mine, instead: [other]);
        own.Loop.Settle();
        Answer(own, asked, HelloOutcome.Cancelled);
        own.Pass(60);
        That(other.IsUp && !mine.IsActive, $"after a no: {other.Connection}, {mine.Connection}");
    }

    private static void KeepsOther()
    {
        // `lost`: how long ago the new one was lost when the user answers.
        foreach (var byCommand in new[] { true, false })
        foreach (var lost in new double?[] { null, 1, 60 })
        {
            var (world, work, lab) = WithLab();
            var question = Waits(world);
            world.Actions.Connect(work, instead: [lab]);
            world.Loop.Settle();
            if (byCommand)
            {
                Shell.Start(world, "disconnect", "lab").Ends(0);
                Shell.Start(world, "connect", "lab").Ends(0);
            }
            else
            {
                world.Disconnect(lab);
                world.Connect(lab);
            }
            world.Pass(5);
            That(lab.IsUp, $"the other one is not there again: {lab.Connection}");
            if (lost is { } seconds)
            {
                ReconnectChecks.Drop(world, lab);
                world.Pass(seconds);
                That(lab.IsUp == seconds > 30, $"by a command: {byCommand}: {seconds} s after it was lost: {lab.Connection}");
            }
            Answer(world, question);
            world.Pass(600);
            if (lost < 30)
            {
                // It was not there when the other one began. Its own try goes on, and says why both cannot be.
                Same(FailureKind.Conflict, Failed(lab).Kind, $"by a command: {byCommand}: its next try");
                continue;
            }
            That(lab.IsUp, $"by a command: {byCommand}, lost: {lost}: what nobody agreed to was ended: {lab.Connection}");
            ReconnectChecks.Drop(world, lab);
            world.Pass(60);
            That(lab.IsUp, $"by a command: {byCommand}: it is not made again: {lab.Connection}");
        }
    }

    // MARK: what Windows cannot do

    private static void OneUnreadable()
    {
        foreach (var isPassword in new[] { true, false })
        {
            var world = new World();
            new Shell(world).Run("add", "Mail", "--type", "code").Ends(0);
            new Shell(world) { Input = Encoding.UTF8.GetBytes(Password) }.Run("secret", "mail", "password").Ends(0);
            new Shell(world) { Input = Encoding.UTF8.GetBytes(Secret) }.Run("secret", "mail", "totp").Ends(0);
            const string name = "profiles/mail.json";
            var file = JsonNode.Parse(world.Files.Contents[name])!;
            file[isPassword ? "code_secret" : "password"] = Convert.ToBase64String(new FakeProtector("bob").Protect("3132"u8, isPassword ? "code secret" : "password"));
            world.Files.Contents[name] = Encoding.UTF8.GetBytes(file.ToJsonString());
            world.Restart();
            var mail = world.Find("Mail");
            if (isPassword)
            {
                mail.CopyPasswordAlone.Execute(null);
                world.Loop.Settle();
                Same(Password, world.Clipboard.Text, "the password");
                var shell = Shell.Start(world, "copy", "mail", "password");
                Same((0, Password), (shell.Exit, shell.Copied?.Text), $"the password on the command line: {shell.Errors}");
            }
            else
            {
                Same(Code(Start), mail.Code?.Current, "the code");
                Shell.Start(world, "code", "mail").Ends(0, showsCode: true);
            }
        }
    }

    private static void CannotKeep()
    {
        var (world, work) = Ready(reconnects: true);
        world.Protector.FailsToSeal = true;
        world.Connect(work);
        That(work.IsUp, $"the connection is not followed: {work.Connection}");
        world.Protector.FailsToSeal = false;
        IsWiped(world, "nothing was kept");
        IsNotKept(world, work, "it could not be kept");

        (world, work) = Up();
        world.Protector.FailsToUnseal = true;
        IsNotKept(world, work, "it cannot be opened any more");
        IsWiped(world, "it cannot be opened any more");

        // What is shown for a minute.
        (world, work) = Ready();
        world.Protector.FailsToSeal = true;
        work.ShowCode.Execute(null);
        world.Loop.Settle();
        That(!work.HasCode && !work.IsAsking && work.HasFailure, "it shows a code");
        IsWiped(world, "nothing to show");
    }

    private static void CannotCopy()
    {
        foreach (var isAlone in new[] { true, false })
        {
            var (world, work) = Up();
            work.ShowCode.Execute(null);
            world.Loop.Settle();
            That(work.HasCode, "no code is shown");
            world.Protector.FailsToUnseal = true;
            (isAlone ? work.CopyPasswordAlone : work.CopyPassword).Execute(null);
            world.Loop.Settle();
            That(work.IsUp, $"alone: {isAlone}: the connection is not shown any more: {work.Connection}");
            world.Disconnect(work);
            That(!work.IsActive, $"alone: {isAlone}: it cannot be ended: {work.Connection}");
        }
    }

    private static void TypedStale()
    {
        foreach (var isPassword in new[] { true, false })
        {
            var (world, _) = Ready();
            byte[]? before = null;
            var shell = new Shell(world)
            {
                CanAsk = true,
                Answers = { [isPassword ? "Password for Work: " : "TOTP secret or otpauth:// link for Work: "] = isPassword ? "another one" : Secret },
                WhileAsked = () =>
                {
                    Shell.Start(world, "set", "work", "require_auth=off").Ends(0);
                    before = world.Files.Contents["profiles/work.json"];
                }
            }.Run("secret", "work", isPassword ? "password" : "totp");
            shell.Ends(6);
            That(before != null && world.Files.Contents["profiles/work.json"].AsSpan().SequenceEqual(before), "it was saved without protection");
        }
    }

    /// `Echo` has looked for what was sent, which the code secret is not.
    private static void RedactsSaved()
    {
        using var key = World.Library.ReadSecret(Secret);
        var hex = Encoding.UTF8.GetString(key.Hex);
        var (world, _) = Ready();
        world.Service.Connect = _ => Task.FromResult(FakeService.Connected with { ProfileId = "work", LeftOut = [$"ifconfig-ipv6 {hex}: no IPv6"] });
        var shell = new Shell(world).Run("connect", "work", "--json");
        var said = (string?)shell.Json(0)["not_set"]![0];
        That(said!.Contains("<redacted>") && !(said + shell.Errors).Contains(hex), $"the code secret is in it: {said}");
        IsWiped(world, "redacted");

        (world, _) = Ready();
        world.Service.Connect = _ => Task.FromResult(world.Service.Status = new("connect_failed", $"the server knows {hex}", true));
        shell = new Shell(world).Run("connect", "work");
        shell.Ends(6);
        That(shell.Errors.Contains("<redacted>") && !shell.Errors.Contains(hex), $"the code secret is in it: {shell.Errors}");
    }
}
