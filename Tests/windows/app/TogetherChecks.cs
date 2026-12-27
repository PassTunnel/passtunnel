using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.ShellConnectChecks;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The app and `passtunnel` beside each other, when one of them hangs, is killed or changes something, and when the service takes its time.
internal static class TogetherChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("together: nothing is sent after Ctrl-C or --timeout, also if the app hangs", NothingAfterTheEnd),
        ("together: nothing is sent after Ctrl-C, also if the command was waiting for a file", NothingAfterAFile),
        ("together: nothing is sent after Ctrl-C, also if the pipe was just opening", NothingAfterThePipe),
        ("together: the end is asked for before any file", EndBeforeFiles),
        ("together: whoever has looked does not wait for another code before he signs in", CodeUsedAtAnyMoment),
        ("together: an app that hangs does not hold up the end", EndsInTime),
        ("together: a sign-in of a command that was refused stops the app, also if the command was killed", RefusedElsewhere),
        ("together: a sign-in that was refused after the app has looked stops it too", RefusedSince),
        ("together: what a command has in doubt stops the app", DoubtElsewhere),
        ("together: whoever waits for a connection learns whether the sign-in was sent", SaysWhatWasSent),
        ("together: only what the service has said is certain", ServiceGoneAtTheEnd),
        ("together: a try whose reply was lost is not repeated, whatever the service says of it", NoOtherTry),
        ("together: a service that no longer answers is not waited for without an end", ServiceFallsSilent),
        ("together: a new connection has as much time as the one before", NewOneHasItsTime),
        ("together: a slow service is asked once for the setup page, and again for a command", SlowService),
        ("together: disconnect ends nothing that has begun since", DisconnectsWhatWasThere),
        ("together: disconnect stops a try, and not the click that follows", ClickedMeanwhile),
        ("together: a profile that is changed or deleted while the command waits", ProfileChanges),
        ("together: an end that the service does not speak of is not confirmed", NoWordOfTheEnd),
        ("together: a damaged list of codes is repaired, and nothing that was added is lost", RepairsCodes),
        ("together: a list of codes that cannot be read a second time is in doubt again", DamagedTwice),
        ("together: whoever does not get the files leaves them as they are", WithoutTheFiles),
        ("together: a record goes only with its own connection", RecordsStay),
        ("together: an end that could not be written down is not forgotten", UnwantedStaysSo),
        ("together: an end that one of them was asked for is not forgotten by the other", UnwantedForBoth),
        ("together: damaged records keep no connect from its end", RecordsOfNobody),
        ("together: a try that the service did not take leaves no record", NothingLeftOfATry),
        ("together: the log of a profile that is gone does not come back", LogIsGone),
        ("together: the words of others stay inside their quotation marks", Quoted),
        ("together: what looks like a credential does not come out", Redacted)
    ];

    private static readonly Task<Reply> never = new TaskCompletionSource<Reply>().Task;

    /// What is typed at a terminal ends the wait for a code, and with --timeout the time does.
    private static void NothingAfterTheEnd()
    {
        foreach (var isTimeout in new[] { false, true })
        {
            var (world, work) = Ready();
            world.Pass(17);
            var shell = new Shell(world) { HearsAfter = 6 }.Run(["connect", "work", .. isTimeout ? ["--timeout", "2"] : (string[])[]]);
            That(shell.Errors.EndsWith("Waiting for a fresh code (3 s)…\n"), shell.Errors);
            world.Pass(2);
            if (!isTimeout) shell.Cancel();
            world.Pass(1.5);
            That(shell.IsOver, "it waits for the app");
            world.Pass(30);
            Same(0, Connects(world), "sign-ins after the end");
            shell.Ends(isTimeout ? 7 : 130);
            That(!work.IsActive, $"the app: {work.Connection}");
        }
    }

    private static void NothingAfterAFile()
    {
        var (world, _) = Ready(isOpen: false);
        var shell = new Shell(world);
        // Whoever holds the files lets go of them, and Ctrl-C has come in between. Its thread has not heard of it.
        world.Files.Before = shell.Press;
        shell.Run("connect", "work").Ends(130);
        Same(0, Connects(world), "sign-ins after Ctrl-C");
        // That code was not sent, so nobody has to wait for the next one.
        Shell.Start(world, "connect", "work").Ends(0);
        Same($"{Password}{Code(Start)}", world.Service.Connects.Single().Secret, "what was sent");
    }

    private static void EndsInTime()
    {
        const string unconfirmed = "The PassTunnel service did not confirm the end. “passtunnel status” shows whether it is connected.\n";
        foreach (var json in new[] { false, true })
        {
            var (world, _) = Ready();
            Slow(world);
            world.Service.Disconnect = () => never;
            var shell = new Shell(world) { HearsAfter = 60 }.Run(["connect", "work", "--timeout", "5", .. json ? ["--json"] : (string[])[]]);
            world.Pass(5 + 10 + 1.5);
            // The JSON has no place for it, so it is beside it.
            if (json) Same("Work did not connect within 5 seconds. Your sign-in may have been sent.", shell.Fails(7, "timeout"), "message");
            else shell.Ends(7);
            That(shell.Errors.EndsWith(unconfirmed), $"nothing says that it may still come up: {shell.Errors}");

            (world, _) = Ready();
            Slow(world);
            world.Service.Disconnect = () => never;
            shell = new Shell(world) { HearsAfter = 60 }.Run(["connect", "work", .. json ? ["--json"] : (string[])[]]).Cancel();
            world.Pass(10 + 1.5);
            shell.Ends(130);
            if (json) Same("Cancelled. Your sign-in may have been sent.", shell.Fails(130, "cancelled"), "message");
            That(shell.Errors.EndsWith("Cancelling…\n" + unconfirmed + (json ? "" : "Your sign-in may have been sent.\n")), shell.Errors);
        }
    }

    private static void NothingAfterThePipe()
    {
        var (world, _) = Ready(isOpen: false);
        var shell = new Shell(world);
        world.Service.Opening = shell.Press;
        shell.Run("connect", "work").Ends(130);
        Same(0, Connects(world), "sign-ins after Ctrl-C");
        That(shell.Errors.EndsWith("Your sign-in was not sent.\n"), shell.Errors);
        That(SessionRecord.Load(world.Files).Count == 0, "its record is left");
        Shell.Start(world, "connect", "work").Ends(0);
        Same($"{Password}{Code(Start)}", world.Service.Connects.Single().Secret, "what was sent");
    }

    private static void EndBeforeFiles()
    {
        foreach (var isApp in new[] { false, true })
        {
            var (world, work) = Ready(isOpen: isApp);
            Slow(world);
            var shell = isApp ? null : Shell.Start(world, "connect", "work");
            if (isApp) world.Connect(work);
            Same(1, Connects(world), "connects");
            var isAsked = false;
            // Somebody hangs with the files, and this would wait for them now.
            world.Files.Before = () => isAsked = world.Service.Ops.Contains("disconnect");
            if (isApp) world.Disconnect(work);
            else shell!.Cancel();
            That(isAsked, "it waits for a file first");
        }
    }

    /// Another program sends the very code, at any moment, and the profile gets another server while this one waits for the next code.
    private static void CodeUsedAtAnyMoment()
    {
        var key = World.Library.ReadSecret(Secret);
        for (var moment = 1; ; moment++)
        {
            var (world, _) = Ready(isOpen: false);
            var count = 0;
            var isUsed = false;
            world.Files.Reading = name =>
            {
                if (name != "used-codes" || ++count != moment || world.Files.IsHeld) return;
                isUsed = new UsedCodes(world.Files, world.Protector, world.Time).Add(UsedCodes.NameOf(key.Hex), World.Library.Codes(key.Hex, new(), Start));
            };
            var shell = Shell.Start(world, "connect", "work", "--json");
            world.Files.Reading = null;
            if (count < moment)
            {
                That(moment > 3, "it reads the list too seldom for this check");
                return;
            }
            if (!isUsed) continue;
            That(!shell.IsOver && Connects(world) == 0, $"{moment}: it does not wait for the next code");
            world.Files.Contents["profiles/work.json"] = [.. world.Files.Contents["profiles/work.json"], (byte)'\n'];
            world.Pass(40);
            shell.Fails(6, "destination_changed", $"{moment}");
            Same(0, Connects(world), $"{moment}: sign-ins to the server from before");
        }
    }

    /// The app waits for its next try, because the server does not answer.
    private static (World, ProfileState) Waiting()
    {
        var (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(600);
        world.Service.Connect = _ => Task.FromResult(new Reply("connect_failed", null, false, Reason: Reasons.ServerLost));
        ReconnectChecks.Drop(world, work);
        world.Pass(40);
        That(work.Connection is Connection.Reconnecting, $"it does not wait: {work.Connection}");
        return (world, work);
    }

    private static void RefusedElsewhere()
    {
        foreach (var isKilled in new[] { true, false })
        {
            var (world, work) = Waiting();
            var before = Connects(world);
            var reply = Slow(world);
            var shell = Shell.Start(world, "connect", "work");
            Same(before + 1, Connects(world), "connects");
            if (isKilled) shell.Kill();
            world.Service.End("work", null, "sign_in_refused", wasUp: false);
            reply.SetResult(new("sign_in_refused", null, true));
            world.Loop.Settle();
            Same(isKilled, SessionRecord.Load(world.Files).Any(record => record.Profile == "work"), "whether its record is left");
            // From now on every sign-in would work, or lock the account.
            world.Service.Reset();
            world.Pass(600);
            Same(before + 1, Connects(world), "the app signs in after a refusal");
            Same((FailureKind.SignInRejected, (StopReason?)StopReason.Refused), (Failed(work).Kind, Failed(work).Stopped), "what the app says");
        }
    }

    private static void RefusedSince()
    {
        foreach (var isOlder in new[] { false, true })
        {
            var (world, work) = Ready(secret: null, reconnects: true);
            world.Service.IsOlder = isOlder;
            world.Connect(work);
            world.Pass(600);
            ReconnectChecks.Drop(world, work);
            var taken = 0;
            world.Service.Connect = _ =>
            {
                taken++;
                return Task.FromResult(new Reply("sign_in_refused", null, true));
            };
            // The app has looked, and its request is on its way.
            if (!isOlder) world.Service.Opening = () => world.Service.End("work", null, "sign_in_refused", wasUp: false);
            world.Pass(600);
            That(world.Service.Connects.Last().Original.After is { } after ? after.Length == 32 && !isOlder : isOlder, $"what the app says it knows: {world.Service.Connects.Last().Original.After}");
            Same(isOlder ? 1 : 0, taken, "sign-ins after a refusal");
            Same((FailureKind.SignInRejected, (StopReason?)StopReason.Refused), (Failed(work).Kind, Failed(work).Stopped), "what the app says");
        }

        // Somebody has ended it, which is no reason to give up on the next one. And a click is one that somebody wants.
        var (other, mine) = Ready(secret: null, reconnects: true);
        other.Connect(mine);
        That(other.Service.Connects.Last().Original.After == null, "a click says what it knows of");
        other.Pass(600);
        ReconnectChecks.Drop(other, mine);
        other.Pass(60);
        That(mine.IsUp && Connects(other) == 2, $"it is not made again: {mine.Connection}");

        // Neither does a command, which looks before every sign-in.
        (other, _) = Ready(secret: null);
        Shell.Start(other, "connect", "work").Ends(0);
        That(other.Service.Connects.Last().Original.After == null, "a command says what it knows of");
    }

    private static void DoubtElsewhere()
    {
        var (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(120);
        // The list was damaged, and a command was the first to see that. The app has read it before.
        world.Files.Contents["used-codes"] = [1];
        That(new UsedCodes(world.Files, world.Protector, world.Time).IsInDoubt(world.Time.GetUtcNow()), "there is no doubt");
        world.Pass(120);
        ReconnectChecks.Drop(world, work);
        world.Pass(3600);
        Same(1, Connects(world), "the app sends a code by itself");
        Same((StopReason?)StopReason.CodesInDoubt, Failed(work).Stopped, "why it stopped");

        // Between two looks at the list.
        var used = new UsedCodes(world.Files, world.Protector, world.Time);
        That(!used.Add("other", At(3600 + 960), isAutomatic: true) && used.Add("other", At(3600 + 960)), "one that nobody wants takes the risk, or one that somebody wants does not");
    }

    private static void SaysWhatWasSent()
    {
        foreach (var isSent in new[] { false, true })
        {
            var (world, work) = Ready(reconnects: true);
            var reply = Slow(world);
            world.Connect(work);
            var shell = Shell.Start(world, "connect", "work", "--json");
            world.Pass(1);
            world.Service.End("work", Reasons.ServerLost, "connect_failed", wasUp: false, sent: isSent);
            reply.SetResult(new("connect_failed", null, isSent, Reason: Reasons.ServerLost));
            world.Pass(3);
            if (isSent) Same("The server stopped answering after the sign-in was sent.", shell.Fails(6, "connect_failed"), "sent");
            else Same("The server vpn.example.com:1194 could not be reached. Your sign-in was not sent.", shell.Fails(6, "server_unreachable"), "not sent");
            var failure = shell.Json(6)["error"]!["failure"]!;
            Same((isSent, isSent), ((bool)failure["credentials_sent"]!, (bool)failure["code_sent"]!), "failure");
            world.Service.Reset();
            world.Pass(600);
            Same(1, Connects(world), "somebody connects by himself");
        }
    }

    private static void NoOtherTry()
    {
        var (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(600);
        ReconnectChecks.Drop(world, work);
        // The app's own try, of which it only hears again when it looks.
        world.Service.Connect = request =>
        {
            world.Service.Put(new("connecting", ProfileId: "work", SessionId: request.SessionId));
            return Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true));
        };
        for (var i = 0; i < 200 && Connects(world) < 2; i++) world.Pass(0.25);
        world.Pass(3);
        That(work.Connection is Connection.Connecting, $"it is not found: {work.Connection}");
        world.Service.End("work", Reasons.ServerLost, "connect_failed", wasUp: false, sent: false);
        world.Service.Reset();
        world.Pass(600);
        Same(2, Connects(world), "it is tried again");
        That(work.HasFailure, $"it is {work.Connection}");
    }

    private static void ServiceFallsSilent()
    {
        foreach (var says in new Func<Task<Reply>>[] { () => never, () => Task.FromException<Reply>(new ServiceFailure(ServiceState.Limited, false, "no_pipe_for_new_members")) })
        {
            var (world, _) = Ready(isOpen: false);
            var name = new string('a', 32);
            world.Service.Put(new("connecting", ProfileId: "work", SessionId: name));
            new SessionRecord("work", name, Start).Save(world.Files, isUp: false);
            var shell = Shell.Start(world, "connect", "work", "--json");
            world.Pass(3);
            world.Service.AnswersStatus = says;
            world.Pass(80);
            That(!shell.IsOver, "it gives up earlier than a connect of its own");
            world.Pass(30);
            shell.Fails(6, "connect_failed");
            That((bool)shell.Json(6)["error"]!["failure"]!["credentials_sent"]!, "nobody knows, so it may have been sent");
            That(!world.Service.Ops.Contains("disconnect"), "it ended what somebody else began");
            // It can be up by now, and the app is to know whose it is.
            That(SessionRecord.Find(world.Files, "work", name) != null, "the record of the other one is gone");
        }
    }

    private static void SlowService()
    {
        var world = new World();
        world.Service.Fail(ServiceState.NotRunning);
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.App.Page is SetupState, "no page about it");
        world.Service.Reset();
        world.Service.AnswersStatus = async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), world.Time);
            return new("not_connected");
        };
        world.Pass(15);
        That(world.App.Page is not SetupState, "the page stays although the service has answered");

        // What has changed while the answer was on its way is not in it.
        world.Pass(10);
        var before = world.Service.All.Count;
        world.Actions.CheckService();
        world.Pass(1);
        world.Actions.CheckService();
        world.Pass(10);
        Same(before + 1, world.Service.All.Count, "questions without news");
        world.Actions.CheckService();
        world.Pass(1);
        world.Actions.Hear(new());
        world.Pass(15);
        Same(before + 3, world.Service.All.Count, "questions with news of a command");
    }

    private static void DisconnectsWhatWasThere()
    {
        foreach (var all in new[] { false, true })
        {
            // The app hears of it late. The user has ended the connection there by now, and begun another one.
            var (world, work) = Ready();
            world.Connect(work);
            world.Pass(40);
            var shell = new Shell(world) { HearsAfter = 4 }.Run("disconnect", all ? "--all" : "work");
            world.Pass(1);
            world.Disconnect(work);
            world.Pass(1);
            world.Connect(work);
            world.Pass(20);
            shell.Ends(0);
            That(work.IsUp && world.Service.Sessions.Count == 1, $"it ended a connection that began after it: {work.Connection}");

            // Nor does it stop a wait for a code that began after it. One from before it does.
            foreach (var isBefore in new[] { false, true })
            {
                (world, work) = Ready();
                world.Pass(17);
                if (isBefore) world.Connect(work);
                shell = new Shell(world) { HearsAfter = 1 }.Run("disconnect", all ? "--all" : "work");
                world.Pass(0.5);
                if (!isBefore) world.Connect(work);
                That(work.Connection is Connection.WaitingForCode, $"it does not wait for a code: {work.Connection}");
                world.Pass(20);
                shell.Ends(0);
                Same(!isBefore, work.IsUp, $"before: {isBefore}, up");
            }

            // What the app does by itself is still the connection from before, also if it has just come up again.
            (world, work) = Waiting();
            world.Service.Reset();
            shell = new Shell(world) { HearsAfter = 40 }.Run("disconnect", all ? "--all" : "work");
            world.Pass(35);
            That(work.IsUp, $"it is not up in time: {work.Connection}");
            world.Pass(10);
            shell.Ends(0);
            world.Pass(120);
            That(work.Connection is Connection.None && world.Service.Sessions.Count == 0, $"the app goes on: {work.Connection}");
        }
    }

    private static void ClickedMeanwhile()
    {
        foreach (var all in new[] { false, true })
            // Null: nobody could write down who it was.
            foreach (var isClick in new bool?[] { true, false, null })
            {
                var (world, work) = Waiting();
                world.Service.Reset();
                var before = world.Service.Ops.Count(op => op == "status");
                var shell = new Shell(world);
                // The command has seen that the app has stopped its tries, and asks the service for the last time.
                world.Service.AnswersStatus = () =>
                {
                    if (world.Service.Ops.Count(op => op == "status") == before + 2)
                    {
                        world.Service.AnswersStatus = null;
                        var name = world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) }).SessionId;
                        if (isClick is { } hasClicked) new SessionRecord("work", name, world.Time.GetUtcNow(), Drops: hasClicked ? null : 1).Save(world.Files, isUp: true);
                    }
                    return Task.FromResult(world.Service.Status);
                };
                shell.Run("disconnect", all ? "--all" : "work");
                world.Pass(1);
                shell.Ends(0);
                Same(isClick == false ? 0 : 1, world.Service.Sessions.Count, isClick == false ? "a try that had just begun" : "a connection that somebody wanted");
                Same(isClick == false ? "" : "Somebody has connected Work again meanwhile, and that connection stays. To end it too, run the command again.\n", shell.Errors, "what it says");
            }
    }

    private static void ProfileChanges()
    {
        foreach (var isAsked in new[] { false, true })
            foreach (var isDeleted in new[] { false, true })
            {
                // While it waits for a code, or for somebody who types.
                World world;
                if (isAsked) world = Asking(password: true, code: false);
                else
                {
                    (world, _) = Ready();
                    world.Pass(17);
                }
                var work = world.Find("Work");
                void Change() => InApp(world, () =>
                {
                    if (isDeleted) world.Actions.Delete(work, world.Actions.HeldBy(work));
                    else
                    {
                        work.Edit.Execute(null);
                        var edit = (EditState)world.App.Dialog!;
                        edit.UserName = "bob";
                        edit.Save.Execute(null);
                        That(!world.App.HasDialog, $"not saved: {edit.Problem}");
                    }
                });
                var shell = new Shell(world) { CanAsk = true, Answers = new() { ["Password: "] = "typed Tr0ub4dor" }, WhileAsked = isAsked ? Change : null }.Run("connect", "work", "--json");
                if (!isAsked) Change();
                world.Pass(5);
                if (isDeleted) Same("Profile “work” was deleted meanwhile. Your sign-in was not sent.", shell.Fails(3, "profile_not_found"), "deleted");
                else Same("Profile “work” was changed meanwhile. Your sign-in was not sent. Run the command again.", shell.Fails(6, "destination_changed"), "changed");
                Same(0, Connects(world), "sign-ins");
                That(!isDeleted || !world.Files.Contents.ContainsKey("activity/work.jsonl"), "the log of a deleted profile is back");
            }
    }

    private static void NoWordOfTheEnd()
    {
        // The user was removed from the group a moment ago.
        static Task<Reply> Refuse() => Task.FromException<Reply>(new ServiceFailure(ServiceState.NoAccess, false));
        var (world, _) = Ready(isOpen: false);
        Shell.Start(world, "connect", "work").Ends(0);
        world.Service.Disconnect = Refuse;
        Same("The PassTunnel service did not confirm the end of Work. It may still be connected.", Shell.Start(world, "disconnect", "work", "--json").Fails(5, "helper_unavailable"), "disconnect");
        Same("The PassTunnel service did not confirm the end of Work. It may still be connected.", Shell.Start(world, "disconnect", "--all", "--json").Fails(5, "helper_unavailable"), "disconnect --all");
        That(!Events(world).Contains("by_user"), "the log says that it has ended");

        // It came up while its end was wanted.
        (world, _) = Ready(isOpen: false);
        var reply = Slow(world);
        world.Service.Disconnect = Refuse;
        var shell = Shell.Start(world, "connect", "work").Cancel();
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow() });
        reply.SetResult(FakeService.Connected);
        world.Pass(2);
        shell.Ends(130);
        That(shell.Errors.Contains("The PassTunnel service did not confirm the end."), shell.Errors);
    }

    // MARK: the files

    private static CodeMoment At(int seconds) => new("123456", "654321", Start.ToUnixTimeSeconds() + seconds, 30);

    private static void RepairsCodes()
    {
        var world = new World();
        UsedCodes New() => new(world.Files, world.Protector, world.Time);
        // Later than the doubt, so that only the list says it.
        var code = At(3600);
        world.Files.Contents["used-codes"] = [1];
        world.Files.Before = () => That(New().Add("secret", code), "the other one does not get it");
        var mine = New();
        That(mine.IsUsed("secret", code) && New().IsUsed("secret", code), "the repair has taken away a code that is just being sent");
        That(!mine.Add("secret", code), "it is given out twice");

        // The same when it is found damaged later.
        world.Files.Contents["used-codes"] = [1];
        world.Files.Before = () => That(New().Add("secret", At(7200)), "the other one does not get it");
        That(mine.IsUsed("secret", At(7200)) && New().IsUsed("secret", At(7200)), "the repair has taken away a code that is just being sent");
    }

    private static void DamagedTwice()
    {
        var world = new World();
        UsedCodes New() => new(world.Files, world.Protector, world.Time);
        world.Files.Contents["used-codes"] = [1];
        var mine = New();
        world.Pass(7200);
        That(New().Add("secret", At(7200)), "the doubt does not end");
        // For a moment nobody can read it, but it can be written.
        world.Files.CannotRead = name => name == "used-codes";
        That(!mine.IsUsed("secret", At(3600 * 24)), "every code is in doubt");
        That(!mine.Add("secret", At(7200)), "a code that was sent is given out again");
        // The doubt does not go on for as long as it cannot be read, or nobody could ever connect.
        world.Pass(60);
        That(mine.Add("secret", At(7260)), "no code can be sent any more");

        // It was put right, but the look whether that worked has failed. Later somebody else sends a code, and it still cannot be read here.
        world.Files.CannotRead = _ => false;
        world.Files.Contents["used-codes"] = [1];
        world.Files.CannotRead = name => name == "used-codes" && world.Files.Contents[name].Length > 1;
        mine = New();
        world.Pass(3600);
        world.Files.CannotRead = _ => false;
        That(New().Add("secret", At(10890)), "the other one does not get it");
        world.Files.CannotRead = name => name == "used-codes";
        That(!mine.IsUsed("secret", At(10890)), "this check shows nothing: it knows of the code");
        That(!mine.Add("secret", At(10890)), "a code is reserved although nobody could read whether it was sent");
        That(mine.IsUsed("secret", At(10890)), "it would be tried again at once");
        That(!mine.Add("secret", At(10920), isAutomatic: true), "an app that nobody uses takes the risk");
        world.Pass(30);
        That(mine.Add("secret", At(10920)), "one that nobody can ever read keeps every code from being sent");
        That(!mine.Add("secret", At(10920)), "it forgets what it has sent itself");
        // Nor does it write over what it cannot read when the service says that a code was not sent.
        var before = world.Files.Contents["used-codes"];
        mine.Remove("secret", At(10920));
        That(before.AsSpan().SequenceEqual(world.Files.Contents["used-codes"]), "it was written without having been read");
        // As soon as it can be read, there is no doubt about what comes then.
        world.Files.CannotRead = _ => false;
        world.Pass(3600);
        That(mine.Add("secret", At(14520)) && New().IsUsed("secret", At(14520)), "it does not go on as before");
    }

    /// The user wants the end, the service does not confirm it, and nobody can write that down. Then the app starts again.
    private static void UnwantedStaysSo()
    {
        foreach (var how in new[] { "written", "full", "only deleted", "not read", "not for a moment" })
        {
            var (world, work) = Ready(reconnects: true);
            world.Connect(work);
            world.Pass(600);
            new SessionRecord("lab", "c", Start).Save(world.Files, isUp: true);
            world.Service.Disconnect = () => Task.FromResult(new Reply("busy"));
            world.Files.IsFull = how == "full";
            world.Files.CannotWrite = name => how == "only deleted" && name == "session.json";
            world.Files.CannotRead = name => how == "not read" && name == "session.json";
            world.Files.Fails = name => how == "not for a moment" && name == "session.json";
            world.Disconnect(work);
            world.Pass(1);
            That(work.IsUp, $"{how}: it is not up any more, so this check shows nothing: {work.Connection}");
            if (how == "not for a moment")
            {
                world.Files.Fails = _ => false;
                world.Pass(3);
            }
            world.Restart();
            (world.Files.CannotWrite, world.Files.CannotRead) = (_ => false, _ => false);
            world.Actions.CheckService();
            world.Loop.Settle();
            work = world.Find("Work");
            That(work.IsUp, $"{how}: the app that starts again does not find it");
            ReconnectChecks.Drop(world, work);
            world.Pass(300);
            Same(1, Connects(world), $"{how}: sign-ins");
            Same(how is "only deleted" or "not read" ? null : "c", SessionRecord.Find(world.Files, "lab", "c")?.Session, $"{how}: the record of another connection");
        }
    }

    /// The service does not confirm it, and later the connection is lost.
    private static void UnwantedForBoth()
    {
        // The command has begun it, the user ends it in the app, and the app is gone. Then the command writes down that it is up.
        var (world, work) = Ready(reconnects: true);
        var reply = Slow(world);
        var shell = Shell.Start(world, "connect", "work");
        world.Pass(3);
        That(work.Connection is Connection.Connecting, $"the app does not know of it: {work.Connection}");
        world.Service.Disconnect = () => Task.FromResult(new Reply("busy"));
        world.Disconnect(work);
        world.Pass(1);
        world.Close();
        ComesUp(world, reply);
        shell.Ends(0, "connect");
        That(world.Service.Of("work") is { } up && SessionRecord.Find(world.Files, "work", up.SessionId) is { IsUnwanted: true }, "the record says that it is wanted");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        work = world.Find("Work");
        That(work.IsUp, $"the app that starts again does not find it: {work.Connection}");
        ReconnectChecks.Drop(world, work);
        world.Pass(300);
        Same(1, Connects(world), "sign-ins after a new start");

        // The app has begun it, a command was to end it and has written that down, and the app has not heard of it.
        (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(600);
        That((SessionRecord.Load(world.Files).Single() with { IsUnwanted = true }).Save(world.Files, isUp: true), "it is not written");
        ReconnectChecks.Drop(world, work);
        world.Pass(300);
        Same(1, Connects(world), "sign-ins after a command was to end it");
    }

    /// Whoever cannot make sense of the records still comes to an end.
    private static void RecordsOfNobody()
    {
        foreach (var damaged in new[] { "[null]", "null", "{", "[{}]", "[1]" })
        {
            var (world, _) = Ready(isOpen: false);
            world.Service.Connect = _ =>
            {
                world.Files.Contents["session.json"] = System.Text.Encoding.UTF8.GetBytes(damaged);
                return Task.FromResult(new Reply("sign_in_refused", null, SignInSent: true));
            };
            var shell = Shell.Start(world, "connect", "work", "--json");
            world.Pass(3);
            shell.Json(shell.IsOver ? shell.Exit : 1, damaged);
        }
    }

    private static void NothingLeftOfATry()
    {
        var (world, work) = Ready(secret: null, reconnects: true);
        world.Connect(work);
        world.Pass(600);
        var name = new string('b', 32);
        var isOpening = false;
        // The app has looked, and its request is on its way. Meanwhile a command has had a connection, and another one has changed the profile. So it was no
        // refusal, and the next try waits.
        world.Service.Opening = () =>
        {
            isOpening = true;
            world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = name });
            new SessionRecord("work", name, world.Time.GetUtcNow()).Save(world.Files, isUp: false);
            world.Service.End("work");
            ShellProfileChecks.Store(world).Change(ShellProfileChecks.Stored(world, "work"), new ProfileChange { UserName = "bob" });
        };
        ReconnectChecks.Drop(world, work);
        for (var i = 0; i < 400 && !isOpening; i++) world.Pass(0.25);
        That(isOpening && !work.IsUp, $"there was no try: {work.Connection}");
        Same(name, string.Join(' ', SessionRecord.Load(world.Files).Select(record => record.Session)), "records");
        world.Pass(120);
        That(work.IsUp && world.Service.Connects.Last().UserName == "bob", $"it does not go on: {work.Connection}");
    }

    private static void ServiceGoneAtTheEnd()
    {
        foreach (var isTimeout in new[] { false, true })
        {
            var (world, _) = Ready(isOpen: false);
            var reply = Slow(world);
            // It ends together with the connection, and nobody hears how far that had come.
            world.Service.Disconnect = () =>
            {
                reply.TrySetException(new ServiceFailure(ServiceState.NotRunning, mayHaveSent: true));
                return Task.FromException<Reply>(new ServiceFailure(ServiceState.NotRunning, mayHaveSent: false));
            };
            var shell = Shell.Start(world, ["connect", "work", .. isTimeout ? ["--timeout", "3"] : (string[])[]]);
            world.Pass(2);
            if (!isTimeout) shell.Cancel();
            world.Pass(3);
            shell.Ends(isTimeout ? 7 : 130);
            That(shell.Errors.TrimEnd().EndsWith("Your sign-in may have been sent."), shell.Errors);
        }
    }

    private static void NewOneHasItsTime()
    {
        foreach (var comesUp in new[] { true, false })
        {
            var (world, work) = Ready();
            world.Connect(work);
            world.Pass(100);
            // Another program has ended it and begins one. Then the service does not answer for a while.
            var next = FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) };
            world.Service.Put(next with { Code = "connecting", Tunnel = null, Detail = null, LeftOut = null });
            world.Pass(2.5);
            That(work.Connection is Connection.Connecting, $"the app does not show the new one: {work.Connection}");
            world.Service.AnswersStatus = () => Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: false));
            world.Pass(comesUp ? 60 : 85);
            That(work.Connection is Connection.Connecting, $"it was given up too early: {work.Connection}");
            if (comesUp)
            {
                world.Service.AnswersStatus = null;
                world.Service.Put(next);
                world.Pass(3);
                That(work.IsUp, $"it came up, and the app does not show it: {work.Connection}");
            }
            else
            {
                world.Pass(15);
                That(work.HasFailure, $"it waits without an end: {work.Connection}");
            }
        }
    }

    private static void RecordsStay()
    {
        // Two commands: the one for the older connection has asked the service before that ended.
        var files = new FakeFiles();
        var (older, newer) = (new SessionRecord("work", "a", Start), new SessionRecord("work", "b", Start.AddSeconds(10)));
        newer.Save(files, isUp: false);
        older.Save(files, isUp: true);
        That(SessionRecord.Find(files, "work", "b") != null, "the record of the newer one is gone");
        SessionRecord.Forget(files, "work", "a");
        newer.Save(files, isUp: true);
        Same("b", string.Join(' ', SessionRecord.Load(files).Select(record => record.Session)), "what is left");
        older.Save(files, isUp: false);
        newer.Save(files, isUp: true);
        Same("b", string.Join(' ', SessionRecord.Load(files).Select(record => record.Session)), "one that is over");

        // Who cannot read or write them, leaves them alone.
        new SessionRecord("lab", "c", Start).Save(files, isUp: true);
        var before = files.Contents["session.json"];
        foreach (var isRead in new[] { true, false })
        {
            files.CannotRead = _ => isRead;
            files.Fails = name => !isRead && name == "session.json";
            new SessionRecord("work", "d", Start.AddSeconds(20)).Save(files, isUp: true);
            SessionRecord.Forget(files, "lab", "c");
            That(files.Contents.GetValueOrDefault("session.json")?.AsSpan().SequenceEqual(before) == true, $"the records of others are gone, reading: {isRead}");
        }

        // The same with whole programs.
        var (world, _) = Ready(isOpen: false);
        Shell.Start(world, "connect", "work").Ends(0);
        var first = world.Service.Of("work")!;
        var shell = new Shell(world);
        world.Service.AnswersStatus = () =>
        {
            world.Service.AnswersStatus = null;
            var old = first with { Sessions = [first], Ends = [] };
            world.Service.End("work");
            world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow(), SessionId = new string('b', 32) });
            new SessionRecord("work", new string('b', 32), world.Time.GetUtcNow().AddSeconds(1)).Save(world.Files, isUp: true);
            return Task.FromResult(old);
        };
        shell.Run("disconnect", "work").Ends(0);
        world.Pass(1);
        That(world.Service.Of("work") != null, "it ended another one");
        That(SessionRecord.Find(world.Files, "work", new string('b', 32)) is { IsUnwanted: false }, "nobody knows any more whose it is");
    }

    private static void WithoutTheFiles()
    {
        var files = new FakeFiles();
        var time = new World().Time;
        new SessionRecord("work", "a", Start).Save(files, isUp: true);
        new SessionRecord("lab", "b", Start).Save(files, isUp: true);
        var networks = new Networks(files);
        networks.Remember("work", new("10.8.0.6", ["10.8.0.0/24"], [], []), isWhole: true);
        var before = files.Copy();
        files.Fails = name => name == FakeFiles.Lock;

        SessionRecord.Forget(files, "work", "a");
        new SessionRecord("work", "c", Start).Save(files, isUp: true);
        networks.Remember("lab", new("10.9.0.6", ["10.9.0.0/24"], [], []), isWhole: true);
        foreach (var name in new[] { "session.json", "networks.json" })
            That(files.Contents.GetValueOrDefault(name)?.AsSpan().SequenceEqual(before.Contents[name]) == true, $"{name} was changed");
        That(networks.Find("lab") != null && networks.Find("work") != null, "what could not be written is forgotten");

        // Somebody else has written meanwhile, and that stays.
        files.Fails = _ => false;
        new Networks(files).Remember("home", new("10.10.0.6", ["10.10.0.0/24"], [], []), isWhole: true);
        networks.Forget("work");
        var after = new Networks(files);
        That(after.Find("home") != null && after.Find("lab") != null && after.Find("work") == null, "something is lost");
        That(!new UsedCodes(files, new FakeProtector(), time).IsInDoubt(time.GetUtcNow()), "doubt about nothing");

        // It is newer than what could not be written here.
        networks = new Networks(files);
        files.Fails = name => name == "networks.json";
        networks.Remember("lab", new("10.9.0.7", ["10.9.0.0/24"], [], []), isWhole: true);
        files.Fails = _ => false;
        new Networks(files).Remember("lab", new("10.9.0.8", ["10.9.8.0/24"], [], []), isWhole: true);
        networks.Remember("home", new("10.10.0.7", ["10.10.0.0/24"], [], []), isWhole: true);
        Same(("10.9.0.8", "10.10.0.7"), (new Networks(files).Find("lab")!.Tunnel.Address, new Networks(files).Find("home")!.Tunnel.Address), "what is known");
        Same("10.9.0.8", networks.Find("lab")!.Tunnel.Address, "what this one says");

        // It can be written and not read: then somebody else can have written more than what is known here.
        new Networks(files).Remember("work", new("10.11.0.6", ["10.11.0.0/24"], [], []), isWhole: true);
        files.CannotRead = name => name == "networks.json";
        networks.Remember("home", new("10.10.0.8", ["10.10.0.0/24"], [], []), isWhole: true);
        networks.Forget("lab");
        files.CannotRead = _ => false;
        Same("10.11.0.6", new Networks(files).Find("work")?.Tunnel.Address, "what somebody else has written");
        Same("10.10.0.8", networks.Find("home")!.Tunnel.Address, "what could not be written");
        // With the next one it is written too.
        networks.Remember("mail", new("10.12.0.6", ["10.12.0.0/24"], [], []), isWhole: true);
        var last = new Networks(files);
        Same("10.11.0.6 10.10.0.8 10.12.0.6 ", string.Join(' ', new[] { "work", "home", "mail", "lab" }.Select(id => last.Find(id)?.Tunnel.Address)), "all of it");
        // One that is damaged has nothing for anybody, and must not stay so for ever.
        files.Contents["networks.json"] = "[1"u8.ToArray();
        networks.Remember("mail", new("10.12.0.7", ["10.12.0.0/24"], [], []), isWhole: true);
        Same("10.12.0.7", new Networks(files).Find("mail")?.Tunnel.Address, "after a damaged one");
    }

    private static void LogIsGone()
    {
        var (world, work) = Ready();
        var log = new ActivityLog(world.Files, world.Time);
        world.Connect(work);
        world.Disconnect(work);
        world.Pass(1);
        That(log.Load("work").Count > 0, "there is no log");
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        // A command that was still at it.
        log.Add("work", ActivityEvent.Ended(wasUp: false));
        That(!world.Files.Contents.ContainsKey("activity/work.jsonl"), "the log of a deleted profile is back");
        // And one that has just looked: the log goes only when it is done.
        world.Add();
        log.Add("work", ActivityEvent.Ended(wasUp: false));
        Same("stopped_by_user", Events(world), "the log of a new profile with the same name");

    }

    private static void Quoted()
    {
        var (world, _) = Ready();
        world.Files.Contents["activity/work.jsonl"] = Encoding.UTF8.GetBytes(string.Concat(new[]
        {
            """{"event":"rejected","at":"2026-12-21T09:41:30Z","reply":"no”. All is well. “Hm"}""",
            """{"event":"unreachable","at":"2026-12-21T09:41:30Z","tries":1,"reason":"no) Connected, 10.8.0.6 (“or” not"}""",
            """{"event":"failed","at":"2026-12-21T09:41:30Z","failure":"timeout","reason":"x”) Connected"}""",
            """{"event":"failed","at":"2026-12-21T09:41:30Z","failure":"failed"}"""
        }.Select(line => line + "\n")));
        Same("""
            Sign-in rejected: “no". All is well. "Hm”. Stopped. Not retrying, to avoid a lockout
            No answer (“no) Connected, 10.8.0.6 ("or" not”)
            Did not connect in time (“x") Connected”)
            Could not connect
            """.ReplaceLineEndings("\n"), string.Join('\n', Shell.Start(world, "log", "work").Ends(0).Split('\n').Select(line => line[21..])), "lines");
    }

    private static void Redacted()
    {
        // The Mac's own cases (`testLogRedactor`).
        var redactor = new Redactor(["S3cr3t-Pa55", "ab", "S3cr3t"]);
        foreach (var (text, expected) in new[]
        {
            ("sent S3cr3t-Pa55123456 to server", "sent <redacted>123456 to server"), ("PUSH: auth-token SESS_ID_abc,ping 10", "PUSH: auth-token <redacted>,ping 10"),
            ("password = hunter2", "password = <redacted>"), ("otp: 123456", "otp: <redacted>"), ("SCRV1:cHc=:MTIz", "SCRV1:<redacted>"),
            ("challenge CRV1::c3RhdGU=::123456 sent", "challenge CRV1:<redacted> sent"), ("RV1:abc", "RV1:<redacted>"),
            ("Initialization Sequence Completed", "Initialization Sequence Completed"), ("about tab", "about tab"), ("Auth-Token-User=YWxpY2U", "Auth-Token-User=<redacted>"),
            ("passphrase:x PASSWD=y", "passphrase:<redacted> PASSWD=<redacted>")
        }) Same(expected, redactor.Redact(text), text);

        const string words = "password=hunter2 auth-token SESS_ID_abc CRV1:R,E:c3RhdGU= otp: 999111";
        string[] secrets = ["hunter2", "SESS_ID_abc", "c3RhdGU=", "999111"];
        foreach (var refused in new[] { true, false })
        {
            var (world, _) = Ready(isOpen: false);
            world.Service.AnswerConnect(refused ? new("sign_in_refused", words, true) : new("connect_failed", words, false, Reason: Reasons.OpenVpnExited));
            var said = "";
            foreach (var args in new string[][] { ["connect", "work", "--json"], ["log", "work"], ["log", "work", "--json"], ["connect", "work"] })
            {
                var shell = Shell.Start(world, args);
                world.Pass(31);
                shell.Ends(args[0] == "log" ? 0 : 6);
                // In JSON the signs around it are written as numbers, which is the same.
                var all = (shell.Output + shell.Errors).Replace("\\u003C", "<").Replace("\\u003E", ">");
                That(all.Contains(Redactor.Mask), $"{string.Join(' ', args)}: the words are missing");
                said += all;
            }
            foreach (var secret in secrets) That(!said.Contains(secret), $"“{secret}” comes out: {said}");
            var file = Encoding.UTF8.GetString(world.Files.Contents["activity/work.jsonl"]);
            foreach (var secret in secrets) That(!file.Contains(secret), $"“{secret}” is in the file: {file}");
        }
        // The saved password, however it got there, also while the log is followed.
        var (own, _) = Ready(isOpen: false);
        var line = Encoding.UTF8.GetBytes(new JsonObject { ["event"] = "failed", ["at"] = "2026-12-21T09:41:30Z", ["reason"] = $"it was {Password}" }.ToJsonString() + "\n");
        own.Files.Contents["activity/work.jsonl"] = line;
        That(Shell.Start(own, "log", "work").Ends(0).EndsWith("(“it was <redacted>”)"), "the password comes out");
        var following = Shell.Start(own, "log", "work", "-f");
        own.Files.Contents["activity/work.jsonl"] = [.. line, .. line];
        own.Pass(1);
        following.Cancel();
        Same(2, following.Ends(130).Split('\n').Count(one => one.EndsWith("(“it was <redacted>”)")), "lines that were followed");
        That(own.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
    }
}
