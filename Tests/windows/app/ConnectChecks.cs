using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Connecting, the codes that are sent, and what comes back.
internal static class ConnectChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a connect sends the sign-in and shows what came of it", Connects),
        ("a reply without the tunnel says that nothing is known of it", NoTunnel),
        ("a code is never sent twice", NeverTwice),
        ("a code is never sent twice, also after a restart", NeverTwiceAfterRestart),
        ("a code that may have been sent counts as sent", InDoubt),
        ("a code that was not sent can be sent", NotSent),
        ("two profiles with one secret do not send its code twice", SharedSecret),
        ("a period that is put right does not wait for a code that was never sent", PeriodPutRight),
        ("a lost list of used codes makes the codes until now used", LostList),
        ("the doubt about a lost list outlives restarts", DoubtStays),
        ("a damage while the clock was far ahead does not stop the codes", DoubtEnds),
        ("a clock that is set back brings no code again", ClockBack),
        ("the list of used codes does not grow for ever", ListIsShort),
        ("a switch that fails leaves the record of the connection", RecordStays),
        ("a code that cannot be written down is not sent", NotWrittenDown),
        ("a code that is about to end is not sent, if the user wants it so", Ending),
        ("a password without a code can be sent again at once", OnlyPassword),
        ("nothing is retried by itself", NoRetry),
        ("a connection that drops is not made again by itself", NoReconnect),
        ("a switch ends the one before", Switches),
        ("a connection that may be up blocks another", StillUp),
        ("a wait for a code can be cancelled", CancelWait),
        ("a connect can be cancelled", CancelConnect),
        ("a connect that is cancelled too late is ended", CancelTooLate),
        ("a cancelled connect does not use up a code that was not sent", CancelNotSent),
        ("a connection the app has lost is taken as it is", AlreadyConnected),
        ("a service that never answers does not hold up the app", NeverAnswers),
        ("a disconnect that is not confirmed is said", DisconnectUnconfirmed),
        ("a service that goes away ends the connection", ServiceGone),
        ("a service that is only slow does not", ServiceSlow),
        ("a user who is removed from the group loses the connection", Removed),
        ("a connection is found again after a restart", Adopted),
        ("a connection that belongs to no profile is shown, and only ended if the app made it", Unknown),
        ("each reply is explained", Explained),
        ("a reply with anything in it is survived", AnyReply),
        ("each failure of the pipe is explained", PipeFailures)
    ];

    private static (World, ProfileState) Ready(string? secret = Secret)
    {
        var world = new World();
        return (world, world.Add(secret: secret));
    }

    /// The codes that were sent, in order.
    private static List<string> Sent(World world) => [.. world.Service.Connects.Select(asked => asked.Secret![Password.Length..])];

    private static void Connects()
    {
        var (world, work) = Ready();
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Connect(work);
        That(work.Connection is Connection.Connecting, "connecting is shown");
        var asked = world.Service.Connects.Single();
        Same(("alice", Password + Code(Start), true), (asked.UserName, asked.Secret, asked.OneTime), "sign-in");
        world.Pass(3);
        reply.SetResult(world.Service.Status = FakeService.Connected);
        world.Loop.Settle();
        That(work.IsUp, "connected is shown");
        Same(("10.8.0.6", "10.8.0.0/24", "10.8.0.1 for corp.example.com"), (work.Address, string.Join(' ', work.Routes), work.Dns), "tunnel");
        Same("10.30.0.0/16: conflicts with “Ethernet”", work.NotSet.Single(), "what was left out");
        world.Pass(3700);
        Same("Connected · 1h 1m", work.RowStatus, "time");
        world.Disconnect(work);
        That(work.Connection is Connection.None && work.NotSet.Count == 0, "disconnected is shown");
        Same("disconnect", world.Service.Ops.Last(), "the service was asked");
    }

    private static void NoTunnel()
    {
        var (world, work) = Ready();
        world.Service.AnswerConnect(world.Service.Status = FakeService.Connected with { Tunnel = null, LeftOut = null });
        world.Connect(work);
        Same((Texts.NotReported, Texts.NotReported, Texts.NotReported), (work.Address, work.Routes.Single(), work.Dns), "tunnel");
        world.Disconnect(work);
        world.Pass(30);
        world.Service.AnswerConnect(FakeService.Connected with { Tunnel = new("10.8.0.6", ["0.0.0.0/0"], [], []) });
        world.Connect(work);
        Same((Texts.AllTraffic, Texts.DnsUnchanged), (work.Routes.Single(), work.Dns), "all traffic");
    }

    private static void NeverTwice()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(work);
        Same(20, (work.Connection as Connection.WaitingForCode)?.Seconds, "seconds to wait");
        Same(1, world.Service.Connects.Count(), "connects before the next code");
        world.Pass(8);
        Same(12, (work.Connection as Connection.WaitingForCode)?.Seconds, "seconds to wait a little later");
        world.Pass(13);
        That(work.IsUp, "it goes on by itself with the next code");
        Same($"{Code(Start)} {Code(Start.AddSeconds(21))}", string.Join(' ', Sent(world)), "codes");
    }

    private static void NeverTwiceAfterRestart()
    {
        var (world, work) = Ready();
        // The app ends in the middle of it.
        world.Service.Connect = _ => new TaskCompletionSource<Reply>().Task;
        world.Connect(work);
        world.Service.Reset();
        world.Restart();
        world.Connect(world.Find("Work"));
        That(world.Find("Work").Connection is Connection.WaitingForCode, "it does not wait");
        world.Pass(21);
        Same($"{Code(Start)} {Code(Start.AddSeconds(21))}", string.Join(' ', Sent(world)), "codes");
    }

    private static void InDoubt()
    {
        foreach (var answer in new Func<Task<Reply>>[]
        {
            () => Task.FromException<Reply>(new ServiceFailure(null, mayHaveSent: true)),
            () => Task.FromException<Reply>(new IOException("the pipe is broken")),
            () => Task.FromResult(new Reply("connect_failed", SignInSent: true, Reason: Reasons.Timeout)),
            () => Task.FromResult(new Reply("sign_in_refused", null, SignInSent: true)),
            // It was sent, whatever the reply says of it.
            () => Task.FromResult(new Reply("connected", "10.8.0.6/24", SignInSent: false))
        })
        {
            var (world, work) = Ready();
            world.Service.Connect = _ => answer();
            world.Connect(work);
            That(work.IsUp || Failed(work).SignInSent, "the page says that it was not sent");
            world.Disconnect(work);
            world.Service.Reset();
            world.Connect(work);
            Same(1, world.Service.Connects.Count(), "connects with the same code");
            world.Pass(21);
            Same(2, Sent(world).Distinct().Count(), "codes");
        }
    }

    private static void NotSent()
    {
        foreach (var answer in new Func<Task<Reply>>[]
        {
            () => Task.FromResult(new Reply("connect_failed", SignInSent: false, Reason: Reasons.Timeout)),
            () => Task.FromResult(new Reply("in_use")),
            () => Task.FromException<Reply>(new ServiceFailure(ServiceState.NotRunning, mayHaveSent: false))
        })
        {
            var (world, work) = Ready();
            world.Service.Connect = _ => answer();
            world.Connect(work);
            That(!Failed(work).SignInSent, "the page says that it was sent");
            world.Service.Reset();
            world.Connect(work);
            That(work.IsUp, "the user has to wait for no reason");
            Same($"{Code(Start)} {Code(Start)}", string.Join(' ', Sent(world)), "codes");
        }
    }

    private static void SharedSecret()
    {
        var (world, work) = Ready();
        // As another app shows it.
        var lab = world.Add("Lab", secret: "jbsw y3dp ehpk 3pxp");
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(lab);
        Same(1, world.Service.Connects.Count(), "connects with the same code");
        world.Pass(21);
        That(lab.IsUp, "it goes on with the next code");
    }

    private static void PeriodPutRight()
    {
        var (world, work) = Ready();
        void Change(string period)
        {
            work.Edit.Execute(null);
            var edit = (EditState)world.App.Dialog!;
            edit.Secret.Period = period;
            edit.Save.Execute(null);
        }
        // From here to 9:42:00 the codes of 30 and of 60 seconds end together.
        world.Pass(25);
        var slow = Code(world.Time.GetUtcNow(), $"otpauth://totp/a?secret={Secret}&period=60");
        var fast = Code(world.Time.GetUtcNow());
        world.Service.AnswerConnect(new("sign_in_refused", "AUTH_FAILED", true));
        world.Connect(work);
        Change("60");
        world.Service.Reset();
        world.Connect(work);
        That(work.IsUp, "it waits although this code was not sent");
        Same($"{fast} {slow}", string.Join(' ', Sent(world)), "codes");
        world.Disconnect(work);

        // Both were sent now, whatever the period is changed to and also after a restart.
        world.Restart();
        work = world.Find("Work");
        foreach (var period in new[] { "30", "60" })
        {
            Change(period);
            world.Connect(work);
            That(work.Connection is Connection.WaitingForCode, $"the code of {period} s is sent again");
            world.Disconnect(work);
        }
        Same(2, Sent(world).Count, "codes");
    }

    private static void LostList()
    {
        var (world, _) = Ready();
        world.Files.Contents["used-codes"] = [1, 2, 3];
        world.Restart();
        world.Connect(world.Find("Work"));
        Same(0, world.Service.Connects.Count(), "connects with a code that may have been sent");
        world.Pass(21);
        That(world.Find("Work").IsUp, "it goes on with the next code");
    }

    private static void DoubtStays()
    {
        var world = new World();
        var slow = world.Add("Slow", secret: "otpauth://totp/a?secret=JBSWY3DPEHPK3PXP&period=60");
        world.Add("Fast", secret: "otpauth://totp/b?secret=GEZDGNBVGY3TQOJQ&period=15");
        world.App.Settings.WaitForFreshCode = false;
        world.Connect(slow);
        world.Disconnect(slow);
        world.Files.Contents["used-codes"] = [1];
        world.Restart();
        // The other one writes a new list.
        world.Connect(world.Find("Fast"));
        world.Pass(12);
        That(world.Find("Fast").IsUp, "the other one waits too long");
        world.Disconnect(world.Find("Fast"));
        world.Restart();
        world.Connect(world.Find("Slow"));
        That(world.Find("Slow").Connection is Connection.WaitingForCode, "the code is sent again");

        // Two starts, and the clock is set back in between.
        (world, _) = Ready();
        world.Files.Contents["used-codes"] = [1];
        world.Restart();
        world.Time.Set(Start.AddMinutes(-10));
        world.Restart();
        world.Pass(570);
        world.Connect(world.Find("Work"));
        That(world.Find("Work").Connection is Connection.WaitingForCode, "a code from before the damage is sent");
    }

    private static void DoubtEnds()
    {
        var (world, _) = Ready();
        world.Files.Contents["used-codes"] = [1];
        world.Time.Set(Start.AddYears(10));
        world.Restart();
        world.Time.Set(Start);
        world.Restart();
        world.Connect(world.Find("Work"));
        That(world.Find("Work").IsUp, "no code can be sent for ten years");
    }

    private static void ClockBack()
    {
        var (world, work) = Ready();
        world.Connect(work);
        That(world.Files.Contents.ContainsKey("session.json"), "there is no record of the connection");
        world.Disconnect(work);
        That(!world.Files.Contents.ContainsKey("session.json"), "the record outlives the connection");
        for (var i = 0; i < 40; i++)
        {
            world.Pass(30);
            world.Connect(work);
            world.Disconnect(work);
        }
        Same(41, Sent(world).Count, "codes");
        world.Time.Set(Start);
        world.Pass(0.25);
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, "the first code is sent again");
        Same(41, Sent(world).Distinct().Count(), "different codes");
    }

    private static void ListIsShort()
    {
        var files = new FakeFiles();
        var used = new UsedCodes(files, new FakeProtector(), new World().Time);
        CodeMoment At(int i) => new("", "", Start.ToUnixTimeSeconds() + i * 3600L, 30);
        for (var i = 0; i < 1000; i++) used.Add("a", At(i));
        // Encrypted, it has nothing but the length to look at.
        That(files.Contents["used-codes"].Length < 2000, $"{files.Contents["used-codes"].Length} bytes");
        That(used.IsUsed("a", At(999)) && used.IsUsed("a", At(930)) && !used.IsUsed("a", At(900)), "it keeps the wrong ones");

        // With days between them, the last ones stay all the same.
        for (var i = 0; i < 100; i++) used.Add("b", At(i * 24 * 10));
        That(used.IsUsed("b", At(99 * 24 * 10)) && used.IsUsed("b", At(70 * 24 * 10)) && !used.IsUsed("b", At(60 * 24 * 10)), "it keeps the wrong ones of a profile that is seldom used");
    }

    private static void RecordStays()
    {
        var (world, work) = Ready();
        var lab = world.Add("Lab", secret: null);
        world.Connect(work);
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Actions.Connect(lab, instead: [work]);
        world.Loop.Settle();
        That(work.IsUp && lab.HasFailure, "the switch worked");
        world.Service.Reset();
        world.Service.Status = FakeService.Connected;
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.Find("Work").IsUp, "the next start does not know the connection and ends it");

        // A record that could not be written takes no other with it. Nobody takes that one for the new connection.
        world.Disconnect(world.Find("Work"));
        (world, work) = Ready();
        lab = world.Add("Lab", secret: null);
        world.Connect(work);
        world.Restart();
        world.Service.Status = new("not_connected");
        var before = world.Files.Contents["session.json"];
        world.Files.Fails = name => name == "session.json";
        world.Connect(world.Find("Lab"));
        That(world.Files.Contents["session.json"].AsSpan().SequenceEqual(before), "the record of another profile is gone");
        world.Files.Fails = _ => false;
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.Find("Lab").IsUp && !world.Find("Work").IsActive, "it is taken for another one");
    }

    private static void NotWrittenDown()
    {
        var (world, work) = Ready();
        world.Files.Fails = name => name == "used-codes";
        world.Connect(work);
        Same(0, world.Service.Connects.Count(), "connects");
        Same(Texts.ReasonCannotRemember, Failed(work).Reason, "reason");
    }

    private static void Ending()
    {
        var (world, work) = Ready();
        world.Pass(16);
        world.Connect(work);
        Same(4, (work.Connection as Connection.WaitingForCode)?.Seconds, "seconds to wait");
        world.Pass(5);
        Same(Code(Start.AddSeconds(21)), Sent(world).Single(), "code");

        (world, work) = Ready();
        world.App.Settings.WaitForFreshCode = false;
        world.Pass(16);
        world.Connect(work);
        Same(Code(Start), Sent(world).Single(), "code without the setting");
    }

    private static void OnlyPassword()
    {
        var (world, work) = Ready(secret: null);
        for (var i = 0; i < 2; i++)
        {
            world.Connect(work);
            That(work.IsUp, "it is not connected");
            Same((Password, false), (world.Service.Connects.Last().Secret, world.Service.Connects.Last().OneTime), "sign-in");
            world.Disconnect(work);
        }
    }

    private static void NoRetry()
    {
        foreach (var code in new[] { "sign_in_refused", "sign_in_expired", "sign_in_unavailable", "connect_failed", "busy", "internal_error" })
        {
            var (world, work) = Ready();
            world.Service.AnswerConnect(new(code, null, SignInSent: true));
            world.Connect(work);
            world.Pass(900);
            Same(1, world.Service.Connects.Count(), $"connects after {code}");
            That(work.HasFailure, "the reason is no longer shown");
        }
    }

    private static void NoReconnect()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Service.Status = new("disconnected", "ping-exit", Reason: Reasons.ServerLost);
        world.Pass(900);
        Same(1, world.Service.Connects.Count(), "connects");
        Same(FailureKind.Dropped, Failed(work).Kind, "failure");
        Same(("the server no longer answers", "ping-exit"), (Failed(work).Reason, Failed(work).Word), "the reason, and OpenVPN's word");

        (world, work) = Ready();
        world.Connect(work);
        world.Service.Status = new("sign_in_expired", null, true);
        world.Pass(900);
        Same((1, FailureKind.SignInExpired), (world.Service.Connects.Count(), Failed(work).Kind), "the server asks again");
    }

    private static void Switches()
    {
        var (world, work) = Ready();
        var lab = world.Add("Lab", secret: null, text: Overlapping);
        world.Connect(work);
        world.Connect(lab);
        That(world.App.Dialog is OverlapQuestion && work.IsUp && !lab.IsActive, "the user is not asked");
        ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
        world.Loop.Settle();
        That(!work.IsActive && lab.IsUp, "it does not switch");
        Same("connect disconnect connect", string.Join(' ', world.Service.Ops.Where(op => op != "status")), "requests");

        world.Disconnect(lab);
        world.Connect(work);
        world.Pass(31);
        That(work.IsUp, "the first one does not come back");

        // Twice the same.
        world.Actions.Connect(work);
        world.Loop.Settle();
        Same(3, world.Service.Connects.Count(), "connects after a second click");
    }

    private static void StillUp()
    {
        var (world, work) = Ready();
        var lab = world.Add("Lab", secret: null);
        world.Connect(work);
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Actions.Connect(lab, instead: [work]);
        world.Loop.Settle();
        That(work.IsUp && Failed(lab).Kind == FailureKind.Other, "the other one goes on");
        Same(1, world.Service.Connects.Count(), "connects");
    }

    private static void CancelWait()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(work);
        world.Pass(5);
        world.Disconnect(work);
        That(work.Connection is Connection.None, "it still waits");
        world.Pass(60);
        Same(1, world.Service.Connects.Count(), "connects");
    }

    private static void CancelConnect()
    {
        var (world, work) = Ready();
        var reply = new TaskCompletionSource<Reply>();
        var asked = 0;
        world.Service.Connect = _ => reply.Task;
        world.Service.BeginsLate = true;
        world.Service.Disconnect = () =>
        {
            asked++;
            reply.TrySetResult(new("disconnected", null, SignInSent: true));
            return Task.FromResult(new Reply("disconnected"));
        };
        world.Connect(work);
        world.Pass(2);
        world.Disconnect(work);
        That(work.IsDisconnecting && !work.CanAct, "disconnecting is shown");
        world.Pass(2);
        That(work.IsDisconnecting && asked == 0, "there was nothing to end yet");
        world.Service.Put(new("connecting", ProfileId: work.Id));
        world.Pass(1);
        That(work.Connection is Connection.None && asked == 1, $"it is {work.Connection} after {asked} requests");
        world.Service.Reset();
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, "the code was sent, and is sent again");
    }

    private static void CancelTooLate()
    {
        var (world, work) = Ready();
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Connect(work);
        world.Disconnect(work);
        world.Pass(1);
        world.Service.Status = FakeService.Connected;
        reply.SetResult(FakeService.Connected);
        world.Pass(5);
        That(work.Connection is Connection.None, $"it is {work.Connection}");
        Same("not_connected", world.Service.Status.Code, "what the service has");
        That(world.Desktop.Notices.Count == 0, "a notification for what nobody wants any more");
    }

    private static void CancelNotSent()
    {
        var (world, work) = Ready();
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = _ => reply.Task;
        world.Service.Disconnect = () =>
        {
            reply.TrySetResult(new("disconnected", null, SignInSent: false));
            return Task.FromResult(new Reply("disconnected"));
        };
        world.Connect(work);
        world.Disconnect(work);
        world.Service.Reset();
        world.Connect(work);
        That(work.IsUp, $"it is {work.Connection}");
    }

    private static void AlreadyConnected()
    {
        var (world, work) = Ready();
        world.Service.Put(FakeService.Connected with { ProfileId = "other", Since = Start });
        world.Service.Put(FakeService.Connected with { ProfileId = work.Id, Since = Start });
        world.Connect(work);
        That(work is { IsUp: true, Up: { CodeSentAt: null } up } && up.Since == Start, "it is not shown");
        That(world.Service.Of("other") != null, "the connection of another profile was ended");
        Same("connect", string.Join(' ', world.Service.Ops.Where(op => op != "status")), "requests");

        // It ends before the app has seen it, and the service may say how.
        foreach (var isTold in new[] { true, false })
        {
            (world, work) = Ready();
            world.Service.Connect = _ =>
            {
                if (isTold)
                {
                    world.Service.Put(FakeService.Connected with { ProfileId = work.Id, SessionId = "of another", Since = Start });
                    world.Service.End(work.Id);
                }
                return Task.FromResult(new Reply("already_connected"));
            };
            world.Connect(work);
            world.Pass(60);
            Same(1, world.Service.Connects.Count(), $"told: {isTold}, sign-ins without a click");
            Same((isTold ? FailureKind.Dropped : FailureKind.Other, (StopReason?)null), (Failed(work).Kind, Failed(work).Stopped), $"told: {isTold}");
            That(!isTold || work.Failure!.Message.Contains("the server no longer answers"), work.Failure!.Message);
        }
    }

    private static void NeverAnswers()
    {
        var (world, work) = Ready();
        world.Service.Connect = _ => new TaskCompletionSource<Reply>().Task;
        world.Connect(work);
        world.Pass(90);
        That(work.IsActive, "it gives up before the service does");
        world.Pass(10);
        That(Failed(work).SignInSent, "the code may have been sent");
        Same("disconnect", world.Service.Ops.Last(), "nothing may be left that nobody knows of");
    }

    private static void DisconnectUnconfirmed()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Service.Disconnect = () => new TaskCompletionSource<Reply>().Task;
        world.Disconnect(work);
        That(work.IsDisconnecting, "disconnecting is shown");
        world.Pass(32);
        That(work.IsUp, $"it says {work.Connection}, but the connection may be there");
        That(work.Activity.Any(entry => entry.Text == Texts.ActivityStillUp), "it is not said");
        world.Service.Disconnect = () => Task.FromResult(new Reply("unidentified_client"));
        world.Disconnect(work);
        That(work.IsUp, "a reply that does not speak of the end is taken for it");
        world.Service.Reset();
        world.Service.Status = FakeService.Connected;
        world.Disconnect(work);
        That(work.Connection is Connection.None, "another try does not end it");
    }

    private static void ServiceGone()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Service.Fail(ServiceState.NotRunning);
        world.Pass(2);
        That(work.IsUp, "once is not enough");
        world.Pass(2.5);
        Same(FailureKind.Dropped, Failed(work).Kind, "failure");
        Same(ServiceState.NotRunning, world.App.Settings.Service, "what the settings say");
    }

    private static void ServiceSlow()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
        world.Pass(120);
        That(work.IsUp, "it is no longer shown");
        world.Service.AnswersStatus = null;
        world.Pass(15);
        world.Service.Status = new("disconnected", Reason: Reasons.OpenVpnExited);
        world.Pass(5);
        Same(FailureKind.Dropped, Failed(work).Kind, "failure");
    }

    private static void Removed()
    {
        var (world, work) = Ready();
        world.Connect(work);
        // The service refuses, but cannot say why. The connection may be there.
        world.Service.AnswersStatus = () => Task.FromException<Reply>(new ServiceFailure(null, false, "membership_unknown"));
        world.Pass(10);
        That(work.IsUp, "a doubt ends it");
        world.Service.Fail(ServiceState.NoAccess);
        world.Pass(3);
        Same((FailureKind.Dropped, Texts.Detail_not_a_member), (Failed(work).Kind, Failed(work).Reason), "failure");
        Same(ServiceState.NoAccess, world.App.Settings.Service, "what the settings say");

        (world, work) = Ready();
        world.Connect(work);
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(ServiceState.NoAccess, false));
        world.Disconnect(work);
        That(work.Connection is Connection.None, $"a disconnect of a removed user leaves {work.Connection}");
    }

    private static void Adopted()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Pass(600);
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        work = world.Find("Work");
        That(work.IsUp, $"it is {work.Connection}");
        Same(Start, work.Up!.Since, "since when");
        Same("10.8.0.6", work.Address, "address");
        world.Disconnect(work);
        Same("not_connected", world.Service.Status.Code, "it can be ended");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(!world.Find("Work").IsActive, "it is shown again");
    }

    private static void Unknown()
    {
        var world = new World();
        var work = world.Add("Work");
        world.Service.Put(FakeService.Connected with { ProfileId = "gone", Since = Start });
        world.Service.Put(FakeService.Connected with { ProfileId = work.Id, Since = Start });
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.Service.Of("gone") != null && work.IsUp && world.Service.Of(work.Id) != null, "one of another program was ended");
        Same((true, "Connected, but not one of your VPNs here: gone (10.8.0.6)", "Disconnect"), (world.App.HasStrangers, world.App.StrangersText, world.App.EndStrangersText), "what is shown");
        // The click is for the one on the screen, and not for one that came in its place.
        world.Service.End("gone");
        world.Service.Put(FakeService.Connected with { ProfileId = "gone", Since = Start.AddMinutes(1) });
        world.App.EndStrangers.Execute(null);
        world.Loop.Settle();
        That(world.Service.Of("gone") != null && world.App.HasStrangers, "the next one was ended");
        world.App.EndStrangers.Execute(null);
        world.Loop.Settle();
        That(world.Service.Of("gone") == null && !world.App.HasStrangers && work.IsUp && world.Service.Of(work.Id) != null, "it was not ended, or more than that");

        // One that the app has made itself goes with its profile.
        world = new World();
        work = world.Add("Work");
        world.Connect(work);
        world.Files.Contents.Remove("profiles/work.json");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.Service.Of("work") == null && !world.App.HasStrangers, "its own stays without a profile");
    }

    private static void Explained()
    {
        foreach (var (reply, sent, kind, part) in new (Reply, bool, FailureKind, string?)[]
        {
            (new("sign_in_refused", "AUTH_FAILED", true), true, FailureKind.SignInRejected, "AUTH_FAILED"),
            (new("sign_in_expired", null, true), true, FailureKind.SignInExpired, null),
            (new("sign_in_unavailable", null, true), true, FailureKind.Other, "could not check"),
            (new("connect_failed", Reason: Reasons.Timeout), false, FailureKind.Unreachable, "60 s"),
            (new("connect_failed", "signing in", Reason: Reasons.Timeout), true, FailureKind.Unreachable, "60 s"),
            (new("connect_failed", "ping-restart", Reason: Reasons.ServerLost), true, FailureKind.Unreachable, "ping-restart"),
            (new("connect_failed", "server_poll", Reason: Reasons.OpenVpnExited), false, FailureKind.Unreachable, "server_poll"),
            // It had the sign-in, so a server did answer.
            (new("connect_failed", "tls-error", Reason: Reasons.OpenVpnExited), true, FailureKind.Other, "tls-error"),
            (new("connect_failed", "openvpn.exe ended with 0xC0000135", Reason: Reasons.OpenVpnNotStarted), false, FailureKind.Other, "0xC0000135"),
            (new("connect_failed", Reason: Reasons.RouteLost), true, FailureKind.Other, "changed the routes"),
            // The detail is for people and decides nothing.
            (new("connect_failed", "timeout"), false, FailureKind.Other, "timeout"),
            (new("config_not_allowed", "line 17: cryptoapicert: the service must not use it"), false, FailureKind.ProfileRefused, "line 17"),
            (new("config_too_large"), false, FailureKind.ProfileRefused, null),
            (new("in_use"), false, FailureKind.InUse, null),
            (new("service_stopping"), false, FailureKind.ServiceNotRunning, null),
            (new("route_conflict", "10.0.0.0/8"), false, FailureKind.Other, "conflicts with another network"),
            (new("something_new", "words"), false, FailureKind.Other, "something_new"),
            (new("server_not_trusted"), false, FailureKind.Other, "taken the place")
        })
        {
            var failure = Failures.Explain(reply, sent, wasUp: false);
            Same((kind, sent), (failure.Kind, failure.SignInSent), $"{reply.Code} {reply.Detail}");
            That(part == null || failure.Reason!.Contains(part), $"{reply.Code}: {failure.Reason}");
        }
        var refused = Failures.Explain(new("config_not_allowed", "for people", Line: new(17, "cryptoapicert", "the service must not use it")), false, false);
        Same((17, "cryptoapicert", "the service must not use it"), (refused.Line!.Number, refused.Line.Text, refused.Reason), "the line of a refused profile");
        foreach (var reason in typeof(Reasons).GetFields().Select(field => (string)field.GetValue(null)!).Where(reason => reason != Reasons.Timeout))
        {
            var said = Failures.Explain(new("disconnected", Reason: reason), true, wasUp: true).Reason!;
            That(said.Contains(' ') && !said.Contains('_'), $"{reason} has no words: {said}");
        }
        foreach (var code in new[] { "disconnected", "connect_failed", "in_use", "internal_error" })
            Same(FailureKind.Dropped, Failures.Explain(new(code), true, wasUp: true).Kind, $"{code} of a connection that was up");
    }

    private static void AnyReply()
    {
        var random = new Random(396);
        string?[] details = [null, "", " ", "line : :", "line 99999999999999: a: b", new string('x', 60_000), "{0} {1}", "\0\n\r"];
        foreach (var code in new[] { "", "connected", "config_not_allowed", "connect_failed", "sign_in_refused", "{0}", "disconnected", "not_connected", new string('y', 9_000) })
        {
            foreach (var detail in details)
            {
                var (world, work) = Ready(secret: null);
                world.Service.AnswerConnect(new(code, detail, random.Next(2) == 0, random.Next(2) == 0 ? null : [""], null, detail,
                    random.Next(2) == 0 ? null : new(random.Next(-1, 9), detail ?? "", detail ?? "")));
                world.Service.Status = new(code, detail, Reason: detail);
                world.Connect(work);
                world.Pass(5);
                world.Actions.CopyDetails(work);
                That(code == "connected" ? work.IsUp : work.HasFailure, $"{code}: {work.Connection}");
                That(work.Failure?.Message.Contains("defect: ") != true, $"{code}: {work.Failure?.Message}");
            }
        }
    }

    private static void PipeFailures()
    {
        foreach (var (error, isInstalled, state, sent) in new (Exception, bool, ServiceState?, bool)[]
        {
            (new System.ComponentModel.Win32Exception(2), true, ServiceState.NotRunning, false),
            (new System.ComponentModel.Win32Exception(2), false, ServiceState.NotInstalled, false),
            (new System.ComponentModel.Win32Exception(5), true, ServiceState.NoAccess, false),
            (new System.ComponentModel.Win32Exception(231), true, null, false),
            (new RefusedException("server_not_trusted", "the pipe belongs to somebody"), true, null, false),
            (new RefusedException("no_pipe_for_new_members"), true, ServiceState.Limited, false),
            (new RefusedException("message_too_large"), true, null, true),
            (new IOException("the pipe is broken"), true, null, true),
            (new OperationCanceledException(), true, null, true)
        })
        {
            var failure = PipeService.Explain(error, () => isInstalled);
            Same((state, sent), (failure.State, failure.MayHaveSent), $"{error.GetType().Name} {error.Message}");
        }
        foreach (var (code, state) in new (string, ServiceState?)[] { ("not_a_member", ServiceState.NoAccess), ("membership_unknown", null), ("restricted_client", null) })
        {
            var refusal = PipeService.Refusal(new(code))!;
            Same((state, false), (refusal.State, refusal.MayHaveSent), code);
            Same(state == null ? FailureKind.Other : FailureKind.NoAccess, Failures.Explain(refusal, false).Kind, $"failure of {code}");
        }
        foreach (var code in new[] { "connected", "disconnected", "in_use", "unidentified_client" }) That(PipeService.Refusal(new(code)) == null, $"{code} is taken for a refusal");
        SecondPipe();
    }

    /// What Windows says at the two pipes, and what it means. 0: it can be opened.
    private static void SecondPipe()
    {
        foreach (var (first, second, expected) in new[]
        {
            (0, 0, "first"), (5, 0, "second"), (2, 0, "2"), (231, 0, "231"), (5, 5, "5"), (5, 231, "231"), (5, 2, "no_pipe_for_new_members")
        })
        {
            string result;
            try
            {
                result = PipeClient.OpenEither(name =>
                {
                    var error = name == PipeClient.PipeName ? first : second;
                    return error == 0 ? name == PipeClient.PipeName ? "first" : "second" : throw new System.ComponentModel.Win32Exception(error);
                });
            }
            catch (System.ComponentModel.Win32Exception e) { result = $"{e.NativeErrorCode}"; }
            catch (RefusedException e) { result = e.Reply.Code; }
            Same(expected, result, $"error {first} at the first pipe and {second} at the second");
        }
        var failure = PipeService.Explain(new RefusedException("no_pipe_for_new_members"), () => true);
        var said = Failures.Explain(failure, false);
        Same(ServiceState.Limited, failure.State, "state");
        That(said.Kind == FailureKind.Other && said.Reason!.Contains("service is running") && said.Reason.Contains("again"), $"it says: {said.Reason}");
    }
}
