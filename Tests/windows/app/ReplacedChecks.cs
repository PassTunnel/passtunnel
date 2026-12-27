using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.ShellConnectChecks;
using static PassTunnel.App.Checks.ShellProfileChecks;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// A profile is deleted and another one gets its id, while somebody is about to do something with the first. And one that is deleted in the last moment before
/// its sign-in goes out.
internal static class ReplacedChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("replaced: a password or secret goes into the profile that it was typed for, or into none", Secrets),
        ("replaced: a setting goes into the profile that was read", Sets),
        ("replaced: rm deletes the profile that it asked about, or none", Removes),
        ("replaced: whatever belongs to a profile goes in one step, and nothing of the next one", InOneStep),
        ("replaced: an open editor of the app saves nothing into another profile", Editors),
        ("replaced: the app deletes the profile that was shown, or none", AppDeletes),
        ("replaced: the app shows the other one, without anything of the first", AppHears),
        ("replaced: nobody signs in with a profile that is gone", SignsIn),
        ("replaced: an app that waits for the next try does not begin one", Reconnects),
        ("replaced: nothing is sent for a profile that went while the pipe was just opening", InTheLastMoment),
        ("replaced: a connection that comes up after its profile is gone is ended", AfterTheLastMoment),
        ("replaced: a profile from before there were marks", WithoutMark)
    ];

    private const string Password2 = "Tr0ub4dor & 3", IsAnother = "Profile “work” was deleted meanwhile, and another one has its id now.";

    /// Nobody is told.
    private static void Delete(World world) => Store(world).Delete(Stored(world, "work"), new Networks(world.Files), new ActivityLog(world.Files, world.Time));

    /// Another VPN with the same name, and so with the same id.
    private static void Add(World world, bool reconnects = false)
    {
        using var report = ProfileFile.Read(World.Library, Write("other.ovpn", Profile.Replace("vpn.example.com", "other.example.com")));
        Same("work", Store(world).Add(new() { Report = report, FileName = "other.ovpn", Name = "Work", UserName = "carol", Password = Password2, Reconnects = reconnects }).Id, "the id");
    }

    private static void Replace(World world, bool reconnects = false)
    {
        Delete(world);
        Add(world, reconnects);
    }

    /// Whether that one is as it was made.
    private static void Stays(World world, string what)
    {
        var there = Stored(world, "work");
        Same(("carol", "other.example.com:1194", Password2, false), (there.UserName, there.Server, Encoding.UTF8.GetString(Store(world).Password(there)!), there.HasCodes), $"{what}: the other one");
    }

    // MARK: the commands

    private static void Secrets()
    {
        foreach (var field in new[] { "password", "totp" })
            foreach (var isOpen in new[] { true, false })
            {
                var question = field == "password" ? "Password for Work: " : "TOTP secret or otpauth:// link for Work: ";
                var (world, work) = Ready(isOpen);
                var shell = new Shell(world) { CanAsk = true, Answers = { [question] = field == "password" ? Password : Secret }, WhileAsked = () => Replace(world) }.Run("secret", "work", field, "--json");
                Same($"{IsAnother} Nothing was saved.", shell.Fails(3, "profile_not_found"), field);
                Stays(world, field);

                // It is gone, and there is none.
                (world, work) = Ready(isOpen);
                shell = new Shell(world) { CanAsk = true, Answers = { [question] = field == "password" ? Password : Secret }, WhileAsked = () => Delete(world) }.Run("secret", "work", field, "--json");
                Same("Profile “work” was deleted meanwhile. Nothing was saved.", shell.Fails(3, "profile_not_found"), field);
                That(!world.Files.Contents.ContainsKey("profiles/work.json"), $"{field}: it came back");

                // It is still the same one, whatever somebody has changed of it.
                (world, work) = Ready(isOpen);
                shell = new Shell(world)
                {
                    CanAsk = true, Answers = { [question] = field == "password" ? Password2 : Secret },
                    WhileAsked = () => Shell.Start(world, "set", "work", "username=bob", "name=Office").Ends(0)
                }.Run("secret", "work", field, "--json");
                shell.Json(0, field);
                Same(("Office", "bob"), (Stored(world, "work").Name, Stored(world, "work").UserName), $"{field}: what was changed meanwhile");
                if (field == "password") Same(Password2, Encoding.UTF8.GetString(Store(world).Password(Stored(world, "work"))!), "the password");
            }
    }

    private static void Sets()
    {
        var (world, _) = Ready(isOpen: false);
        world.Files.Before = () => Replace(world);
        Same($"{IsAnother} Nothing was saved.", Shell.Start(world, "set", "work", "username=bob", "--json").Fails(3, "profile_not_found"), "set");
        Stays(world, "set");
    }

    private const string Question = "Delete “Work” and its saved password and secret? [y/N] ";

    private static void Removes()
    {
        foreach (var isOpen in new[] { true, false })
        {
            var (world, _) = Ready(isOpen);
            var shell = new Shell(world)
            {
                CanAsk = true, Answers = { [Question] = "y" }, WhileAsked = () =>
                {
                    Replace(world);
                    // And somebody uses it already.
                    world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) });
                }
            }.Run("rm", "work", "--json");
            Same($"{IsAnother} Nothing was deleted.", shell.Fails(3, "profile_not_found"), "rm");
            Stays(world, "rm");
            That(world.Service.Of("work") != null && !world.Service.Ops.Contains("disconnect"), "its connection was ended");

            // While the connection of the first one ends.
            (world, _) = Ready(isOpen);
            world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('a', 32) });
            var end = world.Service.Disconnect;
            world.Service.Disconnect = () =>
            {
                Replace(world);
                world.Service.Disconnect = end;
                return end();
            };
            shell = Shell.Start(world, "rm", "work", "-y", "--json");
            world.Pass(2);
            Same($"{IsAnother} Nothing was deleted.", shell.Fails(3, "profile_not_found"), "while it ends");
            Stays(world, "while it ends");

            // Between the last look at the file and the first at the service.
            (world, _) = Ready(isOpen);
            var isReplaced = false;
            world.Service.AnswersStatus = () =>
            {
                if (!isReplaced)
                {
                    isReplaced = true;
                    Delete(world);
                    Made(world);
                }
                return Task.FromResult(world.Service.Status);
            };
            shell = Shell.Start(world, "rm", "work", "-y", "--json");
            world.Service.AnswersStatus = null;
            world.Pass(2);
            Same($"{IsAnother} Nothing was deleted.", shell.Fails(3, "profile_not_found"), "before it asks");
            Stays(world, "before it asks");
            That(isReplaced && world.Service.Of("work") != null && !world.Service.Ops.Contains("disconnect"), "before it asks: the connection of the other one was ended");
        }

        // Somebody makes another one right after the first is gone, and connects it. The last look at the service is not about that one, whether that was before
        // the last look at the file or after it.
        foreach (var (isOpen, isBefore) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            var (world, _) = Ready(isOpen);
            var isMade = false;
            world.Service.AnswersStatus = () =>
            {
                if (!isMade && !world.Files.Contents.ContainsKey("profiles/work.json") && !world.Files.IsHeld) (isMade, _) = (true, Made(world));
                return Task.FromResult(world.Service.Status);
            };
            world.Files.Reading = name =>
            {
                if (!isBefore || name != "profiles/work.json" || isMade || world.Files.IsHeld || world.Files.Contents.ContainsKey(name)) return;
                (isMade, _) = (true, Made(world));
            };
            var shell = Shell.Start(world, "rm", "work", "-y");
            world.Files.Reading = null;
            world.Service.AnswersStatus = null;
            world.Pass(2);
            Same("Deleted “Work”.", shell.Ends(0), "right after");
            That(isMade, "nobody has made another one, so this check shows nothing");
            Stays(world, "right after");
            That(world.Service.Of("work") != null, "the connection of the next one was ended");
        }

        foreach (var isOpen in new[] { true, false })
        {
            // What somebody changes meanwhile is still the same profile.
            var (world, _) = Ready(isOpen);
            var shell = new Shell(world) { CanAsk = true, Answers = { [Question] = "y" }, WhileAsked = () => Shell.Start(world, "set", "work", "username=bob").Ends(0) }.Run("rm", "work");
            Same("Deleted “Work”.", shell.Ends(0), "after a change");
            That(!world.Files.Contents.ContainsKey("profiles/work.json"), "it is still there");
        }

        static bool Made(World world)
        {
            Add(world);
            world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) });
            return true;
        }
    }

    private static void InOneStep()
    {
        var (world, _) = Ready(isOpen: false);
        var log = new ActivityLog(world.Files, world.Time);
        var networks = new Networks(world.Files);
        void Fill()
        {
            log.Add("work", ActivityEvent.Ended(wasUp: true));
            networks.Remember("work", new("10.8.0.6", ["10.8.0.0/24"], [], []), isWhole: true);
            DefaultProfile.Set(world.Files, "work");
        }
        Fill();
        var (count, store, first) = (0, Store(world), Stored(world, "work"));
        void Count()
        {
            count++;
            world.Files.Before = Count;
        }
        world.Files.Before = Count;
        store.Delete(first, networks, log);
        world.Files.Before = null;
        // Whoever makes a new one needs the files too, so nobody can while this one has them.
        Same(1, count, "how often it takes the files");
        That(new Networks(world.Files).Find("work") == null && log.Load("work").Count == 0 && DefaultProfile.Read(world.Files) == null, "something of it is left");

        // Whoever comes too late takes nothing from the next one.
        Add(world);
        Fill();
        var before = world.Files.Copy().Contents;
        try
        {
            store.Delete(first, networks, log);
            That(false, "it says nothing");
        }
        catch (ProfileGone e) { That(e.IsReplaced, "it does not say that there is another one"); }
        Same(string.Join(' ', before.Keys.Order()), string.Join(' ', world.Files.Contents.Keys.Order()), "files");
        foreach (var (name, content) in before) That(content.AsSpan().SequenceEqual(world.Files.Contents[name]), $"{name} was changed");
        Same("work", DefaultProfile.Read(world.Files), "the default");
    }

    // MARK: the app

    private static void Editors()
    {
        var (world, work) = Ready();
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        (edit.UserName, edit.Password) = ("bob", Password);
        Replace(world);
        edit.Save.Execute(null);
        world.Loop.Settle();
        Same(Texts.ProfileReplaced, edit.Problem, "what the editor says");
        Stays(world, "an editor");
        // From here on whatever the user does is about the one that the window shows, and he knows why nothing was saved.
        That(world.App.Dialog is EditState now && now != edit && now is { UserName: "carol", Password: "", Problem: var said } && said == Texts.ProfileReplaced, "the editor is not that of the other one");
        Same(("carol", "other.example.com:1194", true), (world.Find("Work").UserName, world.Find("Work").Server, world.Find("Work").HasNoFailure), "what the app shows");

        // An account, and a new secret.
        world = new();
        var mail = AccountChecks.Add(world);
        world.App.StartEdit(mail);
        var account = (AccountState)world.App.Dialog!;
        account.Password = Password;
        var store = Store(world);
        store.Delete(Stored(world, "mail"), new Networks(world.Files), new ActivityLog(world.Files, world.Time));
        store.Add(new() { IsAccount = true, Name = "Mail", UserName = "carol" });
        account.Save.Execute(null);
        world.Loop.Settle();
        Same(Texts.ProfileReplaced, account.Problem, "what the form says");
        Same(("carol", true), (Stored(world, "mail").UserName, Stored(world, "mail").Password == null), "the other account");
        That(world.App.Dialog is AccountState other && other != account && other is { UserName: "carol", Password: "", Problem: var why } && why == Texts.ProfileReplaced, "the form is not that of the other one");
        // A card about a connection would hide its password and code.
        That(world.Find("Mail") is { UserName: "carol", HasNoFailure: true }, "the page of the other account");

        // It is to be deleted, and there is another one already.
        world.App.Dialog = null;
        mail = world.Find("Mail");
        mail.Delete.Execute(null);
        store.Delete(Stored(world, "mail"), new Networks(world.Files), new ActivityLog(world.Files, world.Time));
        store.Add(new() { IsAccount = true, Name = "Mail", UserName = "dave" });
        ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
        world.Loop.Settle();
        Same("dave", Stored(world, "mail").UserName, "the third account");
        That(world.App.Dialog is AccountState { UserName: "dave", Problem: var reason } && reason == Texts.ProfileReplaced && world.Find("Mail").HasNoFailure, "what the app says of the third account");
    }

    private static void AppDeletes()
    {
        // While the question is open.
        var (world, work) = Ready();
        work.Delete.Execute(null);
        var question = (DeleteQuestion)world.App.Dialog!;
        Replace(world);
        question.Delete.Execute(null);
        world.Loop.Settle();
        Stays(world, "while it is asked");
        Same(("carol", Texts.ProfileReplaced), (world.Find("Work").UserName, Failed(world.Find("Work")).Reason), "what the app shows");

        // The other one is connected already, and the app has not heard of either.
        (world, work) = Ready();
        work.Delete.Execute(null);
        question = (DeleteQuestion)world.App.Dialog!;
        Replace(world);
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) });
        question.Delete.Execute(null);
        world.Pass(3);
        Stays(world, "connected");
        That(world.Service.Of("work") != null, "its connection was ended");

        // Or the app has followed a connection of the first, and takes that of the other one for the next.
        (world, work) = Ready();
        world.Connect(work);
        world.Pass(3);
        Replace(world);
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) });
        world.Pass(5);
        Same((true, "alice", new string('b', 32)), (work.IsUp, work.UserName, world.Actions.HeldBy(work)), "what the app knows");
        work.Delete.Execute(null);
        ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
        world.Pass(3);
        Stays(world, "seen");
        Same((true, true, "carol"), (world.Service.Of("work") != null, work.IsUp, work.UserName), "its connection, and what the app shows");

        // While the connection ends.
        (world, work) = Ready();
        world.Connect(work);
        world.Pass(3);
        var end = world.Service.Disconnect;
        world.Service.Disconnect = () =>
        {
            Replace(world);
            world.Service.Disconnect = end;
            return end();
        };
        work.Delete.Execute(null);
        ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
        world.Pass(2);
        Stays(world, "while it ends");
        Same(Texts.ProfileReplaced, Failed(world.Find("Work")).Reason, "what the app says");

        // Changed is not replaced.
        (world, work) = Ready();
        Store(world).Change(Stored(world, "work"), new ProfileChange { UserName = "bob" });
        work.Delete.Execute(null);
        ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
        world.Loop.Settle();
        That(!world.Files.Contents.ContainsKey("profiles/work.json") && world.App.Profiles.Count == 0, "it is still there");

        // Nor is one that somebody has damaged. It can only be deleted.
        (world, work) = Ready();
        world.Files.Contents["profiles/work.json"] = "{"u8.ToArray();
        work.Delete.Execute(null);
        ((DeleteQuestion)world.App.Dialog!).Delete.Execute(null);
        world.Loop.Settle();
        That(!world.Files.Contents.ContainsKey("profiles/work.json") && world.App.Profiles.Count == 0, "a damaged one is still there");
    }

    private static void AppHears()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Pass(3);
        world.Disconnect(work);
        That(work.Activity.Count > 0, "there is no activity");
        work.Edit.Execute(null);
        That(world.App.Dialog is EditState, "no editor");
        Replace(world);
        // Of the other one, by a command that has connected it.
        new Networks(world.Files).Remember("work", new("10.9.0.6", ["10.9.0.0/24"], [], []), isWhole: true);
        world.Actions.Hear(new());
        world.Loop.Settle();
        var other = world.Find("Work");
        That(world.App.Dialog == null, "the editor of the first one is open");
        Same(("carol", "other.example.com:1194", 0), (other.UserName, other.Server, other.Activity.Count), "what the app shows");
        Same("10.9.0.6", new Networks(world.Files).Find("work")?.Tunnel.Address, "what is known of its networks");
        // It can be used and changed like any other.
        other.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Name = "Office";
        edit.Save.Execute(null);
        Same(("Office", null), (Stored(world, "work").Name, edit.Problem), "the editor of the other one");
    }

    // MARK: signing in

    private static void SignsIn()
    {
        // Somebody types the password of the first one.
        var world = new World();
        Shell.Start(world, "import", Write("Work.ovpn", Profile)).Ends(0);
        Shell.Start(world, "set", "work", "username=alice").Ends(0);
        world.Close();
        var shell = new Shell(world) { CanAsk = true, Answers = { ["Password: "] = Password }, WhileAsked = () => Replace(world) }.Run("connect", "work", "--json");
        Same($"{IsAnother} Your sign-in was not sent.", shell.Fails(3, "profile_not_found"), "the command");
        Same(0, Connects(world), "sign-ins");

        // The app waits for the next code.
        (world, var work) = Ready();
        world.Connect(work);
        world.Pass(1);
        world.Disconnect(work);
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, $"it does not wait: {work.Connection}");
        Replace(world);
        world.Pass(60);
        Same(1, Connects(world), "sign-ins of the app");
        Same(Texts.ProfileGone, Failed(work).Reason, "why");
    }

    private static void Reconnects()
    {
        // The other one reconnects too, but nobody has connected it. The app hears of it, or reads it because it saves another profile, or knows nothing yet.
        foreach (var how in new[] { "nothing", "hears", "adds", "saves", "cannot save", "cannot add" })
        {
            var (world, work) = Ready(reconnects: true);
            world.Connect(work);
            world.Pass(31);
            world.Service.End("work");
            world.Pass(1.5);
            That(work.Reconnect != null, $"it does not wait for the next try: {work.Connection}");
            var mail = how is "saves" or "cannot save" ? AccountChecks.Add(world) : null;
            Replace(world, reconnects: true);
            if (how == "hears") world.Actions.Hear(new());
            if (how == "adds") AccountChecks.Add(world);
            if (mail != null)
            {
                world.App.StartEdit(mail);
                var form = (AccountState)world.App.Dialog!;
                form.Name = "Post";
                world.Files.IsFull = how == "cannot save";
                form.Save.Execute(null);
                Same(how == "cannot save" ? Texts.CannotSave : null, form.Problem, $"{how}: what the form says");
                Same(how == "cannot save" ? form : null, world.App.Dialog, $"{how}: the form");
            }
            if (how == "cannot add")
            {
                world.App.StartAdd();
                world.App.StartAccount();
                var form = (AccountState)world.App.Dialog!;
                form.Name = "Post";
                world.Files.IsFull = true;
                form.Save.Execute(null);
                Same(Texts.CannotSave, form.Problem, $"{how}: what the form says");
            }
            world.Files.IsFull = false;
            if (how != "nothing") Same(("carol", "other.example.com:1194"), (world.Find("Work").UserName, world.Find("Work").Server), $"{how}: what the app shows");
            world.Pass(300);
            Same(1, Connects(world), $"{how}: sign-ins");
            That(world.Find("Work").Reconnect == null, $"{how}: it goes on");
        }
    }

    private static void InTheLastMoment()
    {
        var used = World.Library.ReadSecret(Secret);
        foreach (var isReplaced in new[] { false, true })
        {
            // `rm` has found no connection and is done, and only then the pipe of the other terminal is open.
            var (world, _) = Ready(isOpen: false);
            Shell? remove = null;
            world.Service.Opening = () =>
            {
                if (isReplaced) Replace(world);
                else remove = Shell.Start(world, "rm", "work", "-y");
            };
            var shell = Shell.Start(world, "connect", "work", "--json");
            Same((isReplaced ? IsAnother : "Profile “work” was deleted meanwhile.") + " Your sign-in was not sent.", shell.Fails(3, "profile_not_found"), "the command");
            remove?.Ends(0);
            Same(0, Connects(world), "sign-ins");
            That(!new UsedCodes(world.Files, world.Protector, world.Time).IsUsed(UsedCodes.NameOf(used.Hex), World.Library.Codes(used.Hex, new(), Start)), "the code counts as used");
            That(SessionRecord.Load(world.Files).Count == 0, "its record is left");

            // The app, which has not heard of it.
            (world, var work) = Ready();
            world.Service.Opening = () =>
            {
                if (isReplaced) Replace(world);
                else Delete(world);
            };
            world.Connect(work);
            Same(0, Connects(world), "sign-ins of the app");
            Same((Texts.ProfileGone, false), (Failed(work).Reason, Failed(work).SignInSent), "why");
        }

        // What was only changed is sent as it was: that holds from the next connect on.
        var (same, _) = Ready(isOpen: false);
        same.Service.Opening = () => Shell.Start(same, "set", "work", "username=bob").Ends(0);
        Shell.Start(same, "connect", "work").Ends(0);
        Same("alice", same.Service.Connects.Single().UserName, "who signs in");
    }

    /// The service has the sign-in, and is still looking at the adapters and the file. It says nothing of a connection then.
    private static void AfterTheLastMoment()
    {
        foreach (var isReplaced in new[] { false, true })
            foreach (var isOpen in new[] { false, true })
            {
                var what = $"{(isReplaced ? "replaced" : "deleted")}, {(isOpen ? "the app" : "the command")}";
                var (world, work) = Ready(isOpen);
                world.Service.BeginsLate = true;
                var (connect, end) = (world.Service.Connect, world.Service.Disconnect);
                // It does not have to work at once.
                world.Service.Disconnect = () =>
                {
                    world.Service.Disconnect = end;
                    return Task.FromResult(new Reply("busy"));
                };
                Shell? remove = null;
                world.Service.Connect = request =>
                {
                    if (isReplaced) Replace(world);
                    else if (isOpen) Delete(world);
                    else remove = Shell.Start(world, "rm", "work", "-y");
                    return connect(request);
                };
                if (isOpen) world.Connect(work);
                var shell = isOpen ? null : Shell.Start(world, "connect", "work", "--json");
                world.Pass(3);
                remove?.Ends(0, what);
                Same(1, Connects(world), $"{what}: sign-ins");
                That(world.Service.Of("work") == null, $"{what}: a connection without its profile is left");
                That(SessionRecord.Load(world.Files).Count == 0, $"{what}: its record is left");
                if (shell == null) Same((Texts.ProfileGoneEnded, true), (Failed(work).Reason, Failed(work).SignInSent), what);
                else Same((isReplaced ? IsAnother : "Profile “work” was deleted meanwhile.") + " The new connection was ended.", shell.Fails(3, "profile_not_found"), what);
                if (isReplaced) Stays(world, what);
            }

        // The service does not end it. So it is there, and the app says so, but it does not make it again.
        var (stays, still) = Ready(reconnects: true);
        stays.Service.BeginsLate = true;
        var begin = stays.Service.Connect;
        stays.Service.Disconnect = () => Task.FromResult(new Reply("busy"));
        stays.Service.Connect = request =>
        {
            Delete(stays);
            return begin(request);
        };
        stays.Connect(still);
        stays.Pass(20);
        That(still.IsUp && SessionRecord.Load(stays.Files) is [{ IsUnwanted: true }], $"it is not shown, or wanted: {still.Connection}");

        // One that was only changed goes on.
        var (same, _) = Ready(isOpen: false);
        same.Service.Opening = () => Shell.Start(same, "set", "work", "username=bob").Ends(0);
        Shell.Start(same, "connect", "work").Ends(0);
        That(same.Service.Of("work") != null, "a change has ended it");
    }

    // MARK: files of before

    private static void WithoutMark()
    {
        var (world, _) = Ready(isOpen: false);
        void Old()
        {
            var file = JsonNode.Parse(world.Files.Contents["profiles/work.json"])!.AsObject();
            That(file.Remove("mark"), "there is no mark");
            world.Files.Contents["profiles/work.json"] = JsonSerializer.SerializeToUtf8Bytes(file);
        }
        Old();
        // A change does not make another one of it.
        var shell = new Shell(world) { CanAsk = true, Answers = { ["Password for Work: "] = Password2 }, WhileAsked = () => Shell.Start(world, "set", "work", "username=bob").Ends(0) }.Run("secret", "work", "password");
        shell.Ends(0);
        Same("bob", Stored(world, "work").UserName, "what was changed meanwhile");
        shell = new Shell(world) { CanAsk = true, Answers = { ["Password for Work: "] = Password }, WhileAsked = () => Replace(world) }.Run("secret", "work", "password", "--json");
        Same($"{IsAnother} Nothing was saved.", shell.Fails(3, "profile_not_found"), "secret");
        Stays(world, "secret");
        // The mark is no secret, and in no answer and no exported file: it means nothing on another PC.
        var mark = Stored(world, "work").Mark!;
        var path = Path.Combine(Folder, "marked.passtunnel");
        Shell.Start(world, "export", "work", "-o", path).Ends(0);
        That(!File.ReadAllText(path).Contains(mark) && !Shell.Start(world, "show", "work", "--json").Json(0).ToJsonString().Contains(mark), "the mark goes out");
        Same(32, mark.Length, "its length");
        Shell.Start(world, "import", path, "--name", "Lab").Ends(0);
        That(Stored(world, "lab").Mark is { } lab && lab != mark, "the copy has the same one");
        Shell.Start(world, "rm", "lab", "-y").Ends(0);
    }
}
