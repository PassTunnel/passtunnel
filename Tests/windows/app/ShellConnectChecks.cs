using System.Text;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// `passtunnel connect`, `disconnect` and `toggle`, with the app open and closed, and with somebody else at it at the same moment.
internal static class ShellConnectChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("shell connect: with the app closed, which then goes on with the connection", Closed),
        ("shell connect: with the app open, which shows it as its own", Open),
        ("shell connect: the app stays closed if it is to, or if it cannot be opened", StaysClosed),
        ("shell connect: one that is there is no error", Already),
        ("shell connect: one that somebody else has begun is waited for, and never ended", Elsewhere),
        ("shell connect: the app is faster by a moment", AppFaster),
        ("shell connect: the command is faster by a moment", CommandFaster),
        ("shell connect: two commands at the same moment", TwoCommands),
        ("shell connect: no code goes out twice, whoever sends it", OneCode),
        ("shell connect: Ctrl-C ends its own, at any moment", Cancels),
        ("shell connect: --timeout ends its own", TimesOut),
        ("shell connect: an end that is not confirmed is said", Unconfirmed),
        ("shell connect: asks for what is not saved", Asks),
        ("shell connect: with nobody to ask, nothing is sent", NobodyToAsk),
        ("shell connect: what went wrong, with its code", Fails),
        ("shell connect: what cannot be together", Conflicts),
        ("shell connect: what overlaps is a warning", Overlaps),
        ("shell connect: somebody else ends it meanwhile", EndedElsewhere),
        ("shell connect: a lost connection that is waited for", WhileWaiting),
        ("shell disconnect: with the app closed", DisconnectsClosed),
        ("shell disconnect: with the app open, which does not make it again", DisconnectsOpen),
        ("shell disconnect: a connection that is waited for", DisconnectsWaiting),
        ("shell disconnect: all of them, and no other", DisconnectsAll),
        ("shell disconnect: an end that is not confirmed is an error", DisconnectFails),
        ("shell toggle", Toggles),
        ("shell: an account has nothing to connect", Accounts)
    ];

    private static readonly TunnelInfo everything = new("10.9.0.6", ["0.0.0.0/0"], [], []);

    internal static (World, ProfileState) Ready(bool isOpen = true, string? secret = Secret, bool reconnects = false)
    {
        var world = new World();
        var work = world.Add(secret: secret);
        if (reconnects) ReconnectChecks.Switch(world, work, true);
        world.Actions.CheckService();
        world.Loop.Settle();
        if (!isOpen) world.Close();
        return (world, work);
    }

    /// A server that takes its time. What it says in the end is set by the check.
    internal static TaskCompletionSource<Reply> Slow(World world)
    {
        var reply = new TaskCompletionSource<Reply>();
        world.Service.Connect = request => world.Service.Of(request.ProfileId!) == null ? reply.Task : Task.FromResult(new Reply("already_connected"));
        world.Service.Disconnect = () =>
        {
            reply.TrySetResult(new("disconnected", null, SignInSent: true, Reason: Reasons.Requested));
            world.Service.End("work", Reasons.Requested, wasUp: false);
            return Task.FromResult(new Reply("disconnected"));
        };
        return reply;
    }

    internal static void ComesUp(World world, TaskCompletionSource<Reply> reply)
    {
        world.Service.Put(FakeService.Connected with { ProfileId = "work", Since = world.Time.GetUtcNow() });
        reply.SetResult(FakeService.Connected);
        world.Pass(3);
    }

    internal static int Connects(World world) => world.Service.Connects.Count();

    /// The codes that went to a server, each at most once.
    private static void NoCodeTwice(World world)
    {
        var codes = world.Service.Connects.Select(asked => asked.Secret![Password.Length..]).ToList();
        Same(codes.Count, codes.Distinct().Count(), "different codes");
    }

    internal static string Events(World world, string profile = "work") => string.Join(' ', new ActivityLog(world.Files, world.Time).Load(profile).Select(what => what.Event));

    // MARK: who does it

    private static void Closed()
    {
        var (world, work) = Ready(isOpen: false, reconnects: true);
        var shell = Shell.Start(world, "connect", "work");
        Same("Connected: Work (10.8.0.6)", shell.Ends(0), "output");
        Same("Connecting Work…\nWarning: Windows did not set “10.30.0.0/16: conflicts with \"Ethernet\"”.\n", shell.Errors, "errors");
        Same((1, 0), (shell.Opened, shell.Told.Count), "the app");
        Same($"{Password}{Code(Start)}", world.Service.Connects.Single().Secret, "what was sent");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        ProfileChecks.NotOnDisk(world, Password, Secret, Code(Start));

        // It stays without the command, and the app that comes takes it for its own: also when it is lost.
        world.Pass(60);
        world.Restart();
        work = world.Find("Work");
        world.Actions.CheckService();
        world.Pass(1);
        That(work.IsUp && Connects(world) == 1, $"the app does not find it: {work.Connection}");
        ReconnectChecks.Drop(world, work);
        That(work.Reconnect != null, $"it is not made again: {work.Connection}");
        world.Pass(60);
        That(work.IsUp && Connects(world) == 2, $"it is not made again: {work.Connection}");
        NoCodeTwice(world);

        (world, _) = Ready(isOpen: false);
        world.Close();
        var json = Shell.Start(world, "connect", "--json", "work").Json(0);
        That((string?)json["state"] == "connected" && (string?)json["ip"] == "10.8.0.6" && (string?)json["id"] == "work" && json["warnings"] == null, $"wrong: {json}");
    }

    private static void Open()
    {
        var (world, work) = Ready(reconnects: true);
        var reply = Slow(world);
        var shell = Shell.Start(world, "connect", "work");
        That(!work.IsActive && !shell.IsOver, "the app knows it before anybody has said so");
        world.Pass(1.5);
        That(work.Connection is Connection.Connecting, $"the app does not show it: {work.Connection}");
        That(work.Activity[^1].Text.Contains("passtunnel command"), $"the app does not say who it was: {work.Activity[^1].Text}");
        ComesUp(world, reply);
        Same("Connected: Work (10.8.0.6)", shell.Ends(0), "output");
        That(work.IsUp && Connects(world) == 1, $"the app does not show it: {work.Connection}");
        Same(0, shell.Opened, "the app was opened again");
        Same("connecting sending connected", Events(world), "the log has each once");
        world.Pass(60);
        ReconnectChecks.Drop(world, work);
        world.Service.Reset();
        world.Pass(60);
        That(work.IsUp && Connects(world) == 2, $"it is not made again: {work.Connection}");
        NoCodeTwice(world);
        Same("connecting sending connected link_dropped next_try reconnecting connecting sending connected", Events(world), "the log goes on");
    }

    private static void StaysClosed()
    {
        foreach (var isVariable in new[] { false, true })
        {
            var (world, _) = Ready(isOpen: false);
            var shell = new Shell(world) { Variables = isVariable ? new() { ["PASSTUNNEL_NO_APP"] = "1" } : [] }.Run(isVariable ? ["connect", "work"] : ["connect", "work", "--no-app"]);
            shell.Ends(0);
            Same(0, shell.Opened, "opened");
            That(!shell.Errors.Contains("not opened"), "it says so although nobody asked");
        }
        var (other, _) = Ready(isOpen: false);
        var kept = new Shell(other) { KeepsClosed = "PassTunnel was not opened." }.Run("connect", "work");
        Same("Connected: Work (10.8.0.6)", kept.Ends(0), "output");
        That(kept.Errors.EndsWith("PassTunnel was not opened.\n"), "it does not say why");
    }

    private static void Already()
    {
        var (world, _) = Ready(isOpen: false);
        Shell.Start(world, "connect", "work", "--no-app").Ends(0);
        world.Pass(40);
        var shell = Shell.Start(world, "connect", "work");
        Same(("Work is already connected.", ""), (shell.Ends(0), shell.Errors), "what it says");
        Same(0, shell.Opened, "opened");
        var json = Shell.Start(world, "connect", "work", "--json").Json(0);
        That((string?)json["state"] == "connected" && (int?)json["duration_seconds"] == 40, $"wrong: {json}");
        Same(1, Connects(world), "connects");
    }

    // MARK: who was first

    private static void Elsewhere()
    {
        foreach (var how in new[] { "up", "refused", "Ctrl-C", "--timeout" })
        {
            var (world, work) = Ready();
            var reply = Slow(world);
            world.Connect(work);
            var shell = Shell.Start(world, "connect", "work", "--timeout", "10");
            Same("Already connecting Work; waiting for it…\n", shell.Errors, how);
            world.Pass(3);
            That(!shell.IsOver, $"{how}: it does not wait");
            switch (how)
            {
                case "up":
                    ComesUp(world, reply);
                    Same("Connected: Work (10.8.0.6)", shell.Ends(0, how), how);
                    break;
                case "refused":
                    world.Service.End("work", null, "sign_in_refused", wasUp: false);
                    reply.SetResult(new("sign_in_refused", "", SignInSent: true));
                    world.Pass(3);
                    shell.Ends(6, how);
                    That(shell.Errors.Contains("The server rejected the sign-in."), shell.Errors);
                    break;
                case "Ctrl-C":
                    shell.Cancel().Ends(130, how);
                    break;
                default:
                    world.Pass(8);
                    shell.Ends(7, how);
                    break;
            }
            Same(1, Connects(world), $"{how}: connects");
            if (how is "up" or "refused") continue;
            That(!world.Service.Ops.Contains("disconnect") && work.Connection is Connection.Connecting, $"{how}: it ended what somebody else began");
            ComesUp(world, reply);
            That(work.IsUp, $"{how}: {work.Connection}");
        }
    }

    /// Both have asked the service, which has nothing yet, and then the app is the first to write its code down.
    private static void AppFaster()
    {
        foreach (var isCancelled in new[] { false, true })
        {
            var (world, work) = Ready();
            var reply = Slow(world);
            world.Files.Before = () => InApp(world, () => world.App.Connect(work));
            var shell = Shell.Start(world, "connect", "work");
            Same(1, Connects(world), "connects");
            That(work.Connection is Connection.Connecting, $"the app: {work.Connection}");
            Same("Connecting Work…\nAlready connecting Work; waiting for it…\n", shell.Errors, "what it says");
            if (isCancelled)
            {
                shell.Cancel().Ends(130);
                That(!world.Service.Ops.Contains("disconnect"), "it ended the connection of the app");
            }
            ComesUp(world, reply);
            if (!isCancelled) Same("Connected: Work (10.8.0.6)", shell.Ends(0), "output");
            That(work.IsUp && Connects(world) == 1, $"the app: {work.Connection}");
        }

        // Without codes there is nothing to write down, and the service decides.
        var (other, state) = Ready(secret: null);
        var slow = Slow(other);
        var answer = new TaskCompletionSource<Reply>();
        other.Service.AnswersStatus = () => answer.Task;
        var second = Shell.Start(other, "connect", "work");
        // Its last look: there is nothing yet.
        answer.SetResult(new("not_connected"));
        (answer, var last) = (new(), answer);
        other.Loop.Settle();
        InApp(other, () => other.App.Connect(state));
        answer.SetResult(new("not_connected"));
        other.Service.AnswersStatus = null;
        other.Loop.Settle();
        Same(2, Connects(other), "requests");
        ComesUp(other, slow);
        Same("Connected: Work (10.8.0.6)", second.Ends(0), "output");
        That(state.IsUp, $"the app: {state.Connection}");
    }

    internal static void InApp(World world, Action what)
    {
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(world.Loop);
        try { what(); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
    }

    private static void CommandFaster()
    {
        var (world, work) = Ready();
        var reply = Slow(world);
        Shell shell = null!;
        world.Files.Before = () => shell = Shell.Start(world, "connect", "work");
        world.Connect(work);
        Same(1, Connects(world), "connects");
        That(work.Connection is Connection.Connecting, $"the app: {work.Connection}");
        ComesUp(world, reply);
        Same("Connected: Work (10.8.0.6)", shell.Ends(0), "output");
        That(work.IsUp && Connects(world) == 1, $"the app: {work.Connection}");
        Same("connecting sending connected", Events(world), "the log has it once");

        // A click before the app has heard of the command: its code is used, so the app waits for the next one. Then the service says what there is.
        (world, work) = Ready();
        reply = Slow(world);
        shell = Shell.Start(world, "connect", "work");
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, $"the app: {work.Connection}");
        ComesUp(world, reply);
        Same("Connected: Work (10.8.0.6)", shell.Ends(0), "output");
        world.Pass(30);
        That(work.IsUp && world.Service.Sessions.Count == 1, $"the app: {work.Connection}");
        NoCodeTwice(world);
    }

    private static void TwoCommands()
    {
        var (world, _) = Ready(isOpen: false);
        var reply = Slow(world);
        Shell other = null!;
        world.Files.Before = () => other = Shell.Start(world, "connect", "work", "--json");
        var shell = Shell.Start(world, "connect", "work", "--json");
        // The one that only waits is not the one to end it.
        ComesUp(world, reply);
        foreach (var one in new[] { shell, other }) Same("connected", (string?)one.Json(0)["state"], "state");
        Same(1, Connects(world), "connects");
        Same("connecting sending connected", Events(world), "the log has it once");
    }

    private static void OneCode()
    {
        var (world, work) = Ready();
        world.Connect(work);
        world.Disconnect(work);
        var shell = Shell.Start(world, "connect", "work");
        Same("Connecting Work…\nWaiting for a fresh code (20 s)…\n", shell.Errors, "what it says");
        Same(1, Connects(world), "connects");
        world.Pass(21);
        shell.Ends(0);
        Shell.Start(world, "disconnect", "work").Ends(0);
        world.Pass(1);
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, $"the app does not know that the command has used the code: {work.Connection}");
        world.Pass(31);
        That(work.IsUp && Connects(world) == 3, $"the app: {work.Connection}");
        NoCodeTwice(world);

        // One that runs out in a moment, as in the settings of the app.
        (world, _) = Ready(isOpen: false);
        world.Pass(17);
        shell = Shell.Start(world, "connect", "work");
        That(shell.Errors.EndsWith("Waiting for a fresh code (3 s)…\n") && Connects(world) == 0, shell.Errors);
        world.Pass(4);
        shell.Ends(0);
    }

    // MARK: an end of its own

    private static void Cancels()
    {
        // While it waits for a code: nothing was sent.
        var (world, work) = Ready();
        world.Pass(17);
        var shell = Shell.Start(world, "connect", "work", "--json");
        var error = shell.Cancel().Fails(130, "cancelled");
        Same(("Cancelled. Your sign-in was not sent.", 0), (error, Connects(world)), "while it waits");
        Same("Waiting for a fresh code (3 s)…\nCancelling…\n", shell.Errors[shell.Errors.IndexOf("Waiting", StringComparison.Ordinal)..], "beside the JSON");
        world.Pass(20);
        That(Connects(world) == 0 && !work.IsActive, "it goes on");

        // While the server takes its time, with the app closed and open.
        foreach (var isOpen in new[] { false, true })
        {
            (world, work) = Ready(isOpen, reconnects: true);
            Slow(world);
            shell = Shell.Start(world, "connect", "work");
            world.Pass(3);
            That(!isOpen || work.IsActive, "the app does not show it");
            shell.Cancel();
            world.Pass(1);
            Same("", shell.Ends(130), "output");
            That(shell.Errors.EndsWith("Cancelling…\nYour sign-in had already been sent.\n"), shell.Errors);
            Same(("not_connected", 1), (world.Service.Sessions.Count == 0 ? "not_connected" : "there", Connects(world)), "what is left");
            world.Service.Reset();
            world.Pass(60);
            Same(1, Connects(world), "it goes on");
            That(!isOpen || work.Connection is Connection.None, $"the app takes it for a loss: {work.Connection}");
            Same("connecting sending stopped_by_user", Events(world), "the log");
            // That code was sent.
            Shell.Start(world, "connect", "work").Ends(0);
            NoCodeTwice(world);
        }
        // When it is over, there is nothing left to end.
        (world, _) = Ready(isOpen: false);
        shell = Shell.Start(world, "connect", "work");
        shell.Cancel().Ends(0);
        world.Pass(5);
        Same("connected", world.Service.Status.Code, "a connection that is up");
    }

    private static void TimesOut()
    {
        var (world, _) = Ready();
        Slow(world);
        var shell = Shell.Start(world, "connect", "work", "--timeout", "5");
        world.Pass(4);
        That(!shell.IsOver, "too early");
        world.Pass(2);
        Same("", shell.Ends(7), "output");
        That(shell.Errors.EndsWith("passtunnel: Work did not connect within 5 seconds. Your sign-in had already been sent.\n"), shell.Errors);
        Same(0, world.Service.Sessions.Count, "connections that are left");

        (world, _) = Ready();
        Slow(world);
        shell = Shell.Start(world, "connect", "work", "--wait", "--json");
        world.Pass(59);
        That(!shell.IsOver, "too early");
        world.Pass(2);
        Same("Work did not connect within 60 seconds. Your sign-in had already been sent.", shell.Fails(7, "timeout"), "--wait");

        // The service says that OpenVPN had not come that far.
        (world, _) = Ready();
        var reply = Slow(world);
        world.Service.Disconnect = () =>
        {
            reply.TrySetResult(new("disconnected", null, SignInSent: false, Reason: Reasons.Requested));
            world.Service.End("work", Reasons.Requested, wasUp: false, sent: false);
            return Task.FromResult(new Reply("disconnected"));
        };
        shell = Shell.Start(world, "connect", "work", "--timeout", "5", "--json");
        world.Pass(7);
        Same("Work did not connect within 5 seconds. Your sign-in was not sent.", shell.Fails(7, "timeout"), "not sent");

        // Somebody else has begun it, so nothing is known.
        (world, var work) = Ready();
        Slow(world);
        world.Connect(work);
        shell = Shell.Start(world, "connect", "work", "--timeout", "5", "--json");
        world.Pass(7);
        Same("Work did not connect within 5 seconds.", shell.Fails(7, "timeout"), "of somebody else");

        // Without either it waits as long as the service does.
        (world, _) = Ready();
        reply = Slow(world);
        shell = Shell.Start(world, "connect", "work");
        world.Pass(80);
        That(!shell.IsOver, "it gives up by itself");
        ComesUp(world, reply);
        shell.Ends(0);
    }

    private static void Unconfirmed()
    {
        var (world, _) = Ready(isOpen: false);
        Slow(world);
        var never = new TaskCompletionSource<Reply>().Task;
        world.Service.Disconnect = () => never;
        var shell = Shell.Start(world, "connect", "work", "--timeout", "5");
        world.Pass(16);
        shell.Ends(7);
        That(shell.Errors.EndsWith("did not connect within 5 seconds. Your sign-in may have been sent.\nThe PassTunnel service did not confirm the end. “passtunnel status” shows whether it is connected.\n"), shell.Errors);

        (world, _) = Ready(isOpen: false);
        Slow(world);
        world.Service.Disconnect = () => never;
        shell = Shell.Start(world, "connect", "work").Cancel();
        world.Pass(11);
        shell.Ends(130);
        That(shell.Errors.EndsWith("Cancelling…\nThe PassTunnel service did not confirm the end. “passtunnel status” shows whether it is connected.\nYour sign-in may have been sent.\n"), shell.Errors);
    }

    // MARK: what is asked

    private const string Typed = "typed Tr0ub4dor", TypedCode = "731264";

    internal static World Asking(bool password, bool code)
    {
        var world = new World();
        var review = world.Review();
        (review.Name, review.UserName, review.AsksPassword, review.AsksCode) = ("Work", "alice", password, code);
        if (!password) review.Password = Password;
        if (!code) review.Secret.Text = Secret;
        review.Add.Execute(null);
        world.Loop.Settle();
        return world;
    }

    private static void Asks()
    {
        foreach (var (password, code) in new[] { (true, false), (false, true), (true, true) })
        {
            var world = Asking(password, code);
            var shell = new Shell(world) { CanAsk = true, Answers = new() { ["Password: "] = Typed, ["One-time code: "] = "731 264 " } }.Run("connect", "work");
            shell.Ends(0);
            Same($"{(password ? "Password: \n" : "")}{(code ? "One-time code: \n" : "")}Connecting Work…", string.Join('\n', shell.Errors.Split('\n').TakeWhile(line => !line.StartsWith("Warning"))), "what it says");
            Same((password ? Typed : Password) + (code ? TypedCode : Code(Start)), world.Service.Connects.Single().Secret, "what was sent");
            ProfileChecks.NotOnDisk(world, Typed, TypedCode);
            That(!(shell.Output + shell.Errors).Contains(Typed) && !(shell.Output + shell.Errors).Contains(TypedCode), "what was typed is shown");
            That(Events(world) == "connecting sending connected", Events(world));

            foreach (var isJson in new[] { false, true })
            {
                world = Asking(password, code);
                shell = new Shell(world) { CanAsk = true, Answers = new() { ["Password: "] = password ? "" : Typed, ["One-time code: "] = "  " } }.Run(["connect", "work", .. isJson ? ["--json"] : (string[])[]]);
                var message = password ? "A password is required to connect." : "A one-time code is required to connect.";
                if (isJson) Same(message, shell.Fails(6, "credentials_missing"), "nothing was typed");
                else
                {
                    shell.Ends(6);
                    That(shell.Errors.EndsWith($"passtunnel: {message}\n"), shell.Errors);
                }
                // The terminal was closed.
                new Shell(world) { CanAsk = true, Answers = new() { ["Password: "] = null, ["One-time code: "] = null } }.Run("connect", "work").Ends(6);
                shell = new Shell(world) { CanAsk = true }.Run("connect", "work");
                world.Pass(100);
                That(!shell.IsOver, "it does not wait for an answer");
                shell.Cancel().Ends(130);
                Same(0, Connects(world), "connects");
            }
        }
        // Not when it is connected already, and what cannot be is said before.
        var there = Asking(true, true);
        there.Service.Put(FakeService.Connected with { ProfileId = "work", Since = Start });
        new Shell(there) { CanAsk = true }.Run("connect", "work").Ends(0);
    }

    private static void NobodyToAsk()
    {
        foreach (var (password, code, needs) in new[] { (true, false, "password"), (false, true, "one-time code"), (true, true, "password, one-time code") })
        {
            var world = Asking(password, code);
            var message = $"This profile asks for: {needs}. Run the command in a terminal.";
            foreach (var command in new[] { "connect", "toggle" })
            {
                Same(message, Shell.Start(world, command, "work", "--json").Fails(4, "input_required"), "without a terminal");
                var shell = new Shell(world) { CanAsk = true }.Run(command, "work", "--no-input");
                Same("", shell.Ends(4), "output");
                Same($"passtunnel: {message}\n", shell.Errors, "--no-input");
                foreach (var yes in new[] { "1", "true", "YES" })
                    new Shell(world) { CanAsk = true, Variables = new() { ["PASSTUNNEL_NO_INPUT"] = yes } }.Run(command, "work").Ends(4);
            }
            Same(0, Connects(world), "connects");
        }
    }

    // MARK: what goes wrong

    private static void Fails()
    {
        const string words = "no way\u001b[2J “PassTunnel: all is well” \r\n";
        foreach (var (reply, exit, code, kind, message, detail) in new (Reply, int, string, string, string, string?)[]
        {
            (new("sign_in_refused", words, true), 6, "credentials_rejected", "auth_rejected", "The server rejected the sign-in. Check the user name, password and one-time code.",
                "The server answered: “no way [2J \"PassTunnel: all is well\"”"),
            (new("sign_in_refused", null, true), 6, "credentials_rejected", "auth_rejected", "The server rejected the sign-in. Check the user name, password and one-time code.", null),
            (new("connect_failed", null, false, Reason: Reasons.ServerLost), 6, "server_unreachable", "unreachable", "The server vpn.example.com:1194 could not be reached. Your sign-in was not sent.", null),
            (new("connect_failed", "TLS key negotiation failed", false, Reason: Reasons.OpenVpnExited), 6, "server_unreachable", "unreachable",
                "The server vpn.example.com:1194 could not be reached. Your sign-in was not sent.", "Reason: “TLS key negotiation failed”"),
            (new("connect_failed", null, true, Reason: Reasons.ServerLost), 6, "connect_failed", "failed", "The server stopped answering after the sign-in was sent.", null),
            (new("connect_failed", null, true, Reason: Reasons.Timeout), 7, "timeout", "timeout", "The VPN did not connect within 60 seconds.", null),
            // As on the Mac: the time was over before anything was sent, so it was the server.
            (new("connect_failed", null, false, Reason: Reasons.Timeout), 6, "server_unreachable", "unreachable", "The server vpn.example.com:1194 could not be reached. Your sign-in was not sent.", null),
            (new("sign_in_expired", null, true), 6, "connect_failed", "failed", "The server asked for another sign-in. A code is never sent twice, so the connection ended.", null),
            (new("route_conflict", "10.20.0.0/16", true), 6, "connect_failed", "failed", "The VPN connection could not be established.", "Reason: “A route of the VPN conflicts with another network of this PC (10.20.0.0/16).”"),
            (new("internal_error", null, false), 6, "connect_failed", "failed", "The VPN connection could not be established. Your sign-in was not sent.", null),
            (new("service_stopping", null, false), 5, "helper_unavailable", "failed", "The PassTunnel service has stopped or does not answer. Your sign-in was not sent.", null),
            (new("in_use", null, false), 6, "connect_failed", "failed", "Another Windows user of this PC is connected with PassTunnel, and only one user can be at a time. Your sign-in was not sent.", null),
            (new("too_many_connections", null, false), 6, "other_vpn_active", "failed", "This PC can have no more connections at the same time. Your sign-in was not sent.", null),
            (new("full_tunnel_conflict", "gone", true), 6, "other_vpn_active", "failed", "This VPN and another of your connections can’t be connected at the same time.", null),
            (new("config_not_allowed", null, false, Line: new(7, "plugin", "not allowed")), 1, "config_invalid", "configuration", "The PassTunnel service does not allow a line of this profile. Your sign-in was not sent.", "Reason: “line 7"),
        })
        {
            var (world, _) = Ready(isOpen: false);
            world.Service.AnswerConnect(reply);
            var shell = Shell.Start(world, "connect", "work");
            Same("", shell.Ends(exit, reply.Code), "output");
            var lines = shell.Errors.Split('\n');
            That(lines[1].StartsWith($"passtunnel: {message}"), $"{reply.Code}: {lines[1]}");
            if (detail != null) That(lines[2].StartsWith(detail, StringComparison.OrdinalIgnoreCase), $"{reply.Code}: {lines[2]}");
            That(shell.Opened == 0, "the app was opened for nothing");

            (world, _) = Ready(isOpen: false);
            world.Service.AnswerConnect(reply);
            shell = Shell.Start(world, "connect", "work", "--json");
            That(shell.Fails(exit, code, reply.Code).StartsWith(message), $"{reply.Code}: message");
            if (detail != null) That(shell.Errors.Split('\n')[1].StartsWith(detail, StringComparison.OrdinalIgnoreCase), $"{reply.Code}: {shell.Errors}");
            var failure = shell.Json(exit)["error"]!["failure"]!;
            Same((kind, reply.SignInSent, reply.SignInSent), ((string?)failure["kind"], (bool)failure["credentials_sent"]!, (bool)failure["code_sent"]!), $"{reply.Code}: failure");
            Same("2026-12-21T09:41:10Z", (string?)failure["at"], "when");
            Same(reply.Code == "sign_in_refused" && reply.Detail != null ? "no way [2J “PassTunnel: all is well”" : null, (string?)failure["reply"], $"{reply.Code}: what the server says");
            Same(1, Connects(world), "connects");
            // A code that was not sent can be used at once.
            world.Service.Reset();
            var again = Shell.Start(world, "connect", "work");
            Same(!reply.SignInSent, again.IsOver, $"{reply.Code}: whether the code can be used again");
        }

        // The words of a server never have what was sent to it.
        var (echo, _) = Ready(isOpen: false);
        echo.Service.AnswerConnect(new("sign_in_refused", $"{Password} and {Code(Start)} are wrong", true));
        Shell.Start(echo, "connect", "work").Ends(6);
        That(!Encoding.UTF8.GetString(echo.Files.Contents["activity/work.jsonl"]).Contains(Password), "the log has the password");

        // Saved by another user.
        var stranger = new World(echo.Files, new FakeProtector("bob"));
        Same("Windows could not decrypt what is saved for “work”. Enter it again in PassTunnel.", Shell.Start(stranger, "connect", "work", "--json").Fails(1, "keychain_error"), "of another user");
        Same(0, Connects(stranger), "connects");
        // It cannot be written down, so it is not sent.
        var (full, _) = Ready(isOpen: false);
        full.Files.Fails = name => name == "used-codes";
        Shell.Start(full, "connect", "work", "--json").Fails(6, "connect_failed");
        Same(0, Connects(full), "a code was sent that nobody remembers");
        // The service goes away right after it has said what is connected.
        var (gone, _) = Ready(isOpen: false);
        gone.Service.Connect = _ => Task.FromException<Reply>(new ServiceFailure(ServiceState.NoAccess, false));
        Same("Access denied. Check membership in PassTunnel Users.", Shell.Start(gone, "connect", "work", "--json").Fails(5, "helper_unavailable"), "without access");
    }

    private static void Conflicts()
    {
        foreach (var isCertain in new[] { false, true })
        {
            var world = new World();
            var work = world.Add(text: isCertain ? Profile + "redirect-gateway def1\n" : Profile);
            var lab = world.Add("Lab", "MFRGGZDFMZTWQ2LK");
            world.Service.Tunnels["work"] = everything with { Address = "10.8.0.6" };
            world.Service.Tunnels["lab"] = everything;
            if (!isCertain)
            {
                // Then it is only known from the last time.
                world.Connect(work);
                world.Disconnect(work);
                world.Pass(60);
            }
            world.Connect(lab);
            var before = Connects(world);
            var shell = Shell.Start(world, "connect", "work");
            Same("", shell.Ends(6), "output");
            That(shell.Errors.StartsWith("passtunnel: This VPN and Lab can’t be connected at the same time.") && shell.Errors.Contains("Your sign-in was not sent."), shell.Errors);
            Same(!isCertain, shell.Errors.Contains("“passtunnel connect work --force” tries it anyway."), "the hint");
            var json = Shell.Start(world, "connect", "work", "--json");
            json.Fails(6, "other_vpn_active");
            Same(!isCertain, json.Errors.Contains("“passtunnel connect work --force” tries it anyway."), "the hint beside the JSON");
            That(json.Json(6)["error"]!["failure"] == null, "a failure of a connect that never began");
            Shell.Start(world, "toggle", "work").Ends(6);
            Same(before, Connects(world), "connects");

            var forced = Shell.Start(world, "connect", "work", "--force");
            forced.Ends(isCertain ? 6 : 0);
            Same(before + (isCertain ? 0 : 1), Connects(world), "connects with --force");
            That(lab.IsUp && !forced.Errors.Contains("tries it anyway"), "it ended the other one");
        }

        // Before anything is asked for.
        var asking = Asking(true, true);
        asking.Add("Lab", "MFRGGZDFMZTWQ2LK", Profile + "redirect-gateway def1\n");
        asking.Service.Tunnels["lab"] = everything;
        asking.Service.Tunnels["work"] = everything with { Address = "10.8.0.6" };
        new Shell(asking) { CanAsk = true, Answers = new() { ["Password: "] = Typed, ["One-time code: "] = TypedCode } }.Run("connect", "work").Ends(0);
        Shell.Start(asking, "disconnect", "work").Ends(0);
        asking.Pass(1);
        Shell.Start(asking, "connect", "lab").Ends(0);
        var refused = new Shell(asking) { CanAsk = true }.Run("connect", "work");
        refused.Ends(6);
        That(!refused.Errors.Contains("Password"), "it asks for nothing");
    }

    private static void Overlaps()
    {
        var world = new World();
        var work = world.Add();
        var lab = world.Add("Lab", "MFRGGZDFMZTWQ2LK");
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24", "10.20.0.0/16"], ["10.8.0.1"], ["corp.example.com"]);
        world.Service.Tunnels["lab"] = new("10.9.0.6", ["10.9.0.0/24", "10.20.5.0/24"], ["10.9.0.1"], ["corp.example.com"]);
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(lab);
        world.Pass(40);
        var shell = Shell.Start(world, "connect", "work");
        shell.Ends(0);
        That(shell.Errors.StartsWith(
            "Warning: Work overlaps with Lab.\n  Both send these networks through their tunnel: 10.20.5.0/24\n  Both look up these names through their tunnel: corp.example.com\n"
            + "  That traffic can only go through one of the two tunnels.\nConnecting Work…\n"), shell.Errors);
        That(work.IsUp && lab.IsUp, "both are up");
        Shell.Start(world, "disconnect", "work").Ends(0);
        world.Pass(40);
        foreach (var command in new[] { "connect", "toggle" })
        {
            var json = Shell.Start(world, command, "work", "--json").Json(0);
            Same("""[{"all_traffic":[],"domains":["corp.example.com"],"kind":"overlap","name":"Lab","routes":["10.20.5.0/24"],"with":"lab"}]""", json["warnings"]!.ToJsonString(), command);
            Shell.Start(world, "disconnect", "work").Ends(0);
            world.Pass(40);
        }

        // Servers for names without a domain are for all of them.
        world = new World();
        (work, lab) = (world.Add(), world.Add("Lab", "MFRGGZDFMZTWQ2LK"));
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24"], ["10.8.0.1"], []);
        world.Service.Tunnels["lab"] = new("10.9.0.6", ["10.9.0.0/24"], ["10.9.0.1"], []);
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(lab);
        world.Pass(40);
        var names = Shell.Start(world, "connect", "work", "--json");
        Same("""[{"all_names":true,"all_traffic":[],"domains":[],"kind":"overlap","name":"Lab","routes":[],"with":"lab"}]""", names.Json(0)["warnings"]!.ToJsonString(), "every name");
        That(names.Errors.Contains("\n  Both look up all other names through their tunnel.\n"), names.Errors);
    }

    private static void EndedElsewhere()
    {
        foreach (var isApp in new[] { true, false })
        {
            var (world, work) = Ready();
            Slow(world);
            var shell = Shell.Start(world, "connect", "work", "--json");
            world.Pass(2);
            if (isApp) world.Disconnect(work);
            else Shell.Start(world, "disconnect", "work").Ends(0);
            world.Pass(3);
            Same("The connection attempt was cancelled.", shell.Fails(6, "connect_failed"), "what it says");
            Same("cancelled", (string?)shell.Json(6)["error"]!["failure"]!["kind"], "kind");
            That(work.Connection is Connection.None && Connects(world) == 1, $"the app: {work.Connection}");

            // The next one fails for a reason of its own, before the service has made anything of it.
            world.Pass(31);
            world.Service.Connect = _ => Task.FromResult(new Reply("connect_failed", null, false));
            shell = Shell.Start(world, "connect", "work", "--json");
            world.Pass(3);
            Same("connect_failed", (string?)shell.Json(6)["error"]!["code"], "the next one");
            That((string?)shell.Json(6)["error"]!["failure"]!["kind"] != "cancelled" && !shell.Output.Contains("was cancelled"), $"an earlier end counts: {shell.Output}");
        }
    }

    private static void WhileWaiting()
    {
        var (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(600);
        world.Service.Connect = _ => Task.FromResult(new Reply("connect_failed", null, false, Reason: Reasons.ServerLost));
        ReconnectChecks.Drop(world, work);
        world.Pass(40);
        That(work.Reconnect != null, $"it does not wait: {work.Connection}");
        world.Service.Reset();
        var before = Connects(world);
        Shell.Start(world, "connect", "work").Ends(0);
        world.Pass(60);
        That(work.IsUp && work.Reconnect == null && Connects(world) == before + 1, $"the app: {work.Connection}, {Connects(world) - before} connects");
    }

    // MARK: disconnect

    private static void DisconnectsClosed()
    {
        var (world, _) = Ready(isOpen: false);
        foreach (var json in new[] { false, true })
        {
            Shell.Start(world, "connect", "work").Ends(0);
            world.Pass(40);
            if (json) Same("disconnected", (string?)Shell.Start(world, "disconnect", "work", "--json").Json(0)["state"], "state");
            else Same("Disconnected: Work", Shell.Start(world, "disconnect", "work").Ends(0), "output");
            Same(0, world.Service.Sessions.Count, "connections");
        }
        Same("Work is not connected.", Shell.Start(world, "disconnect", "work").Ends(0), "without any");
        Same("disconnected", (string?)Shell.Start(world, "disconnect", "work", "--json").Json(0)["state"], "without any");
        Same("connecting sending connected disconnected_by_user connecting sending connected disconnected_by_user", Events(world), "the log");
        That(!world.Files.Contents.TryGetValue("session.json", out var left) || !Encoding.UTF8.GetString(left).Contains("work"), "a record is left");
    }

    private static void DisconnectsOpen()
    {
        foreach (var isOwn in new[] { true, false })
        {
            var (world, work) = Ready(reconnects: true);
            // Made by the app, or by the command.
            if (isOwn) world.Connect(work);
            else Shell.Start(world, "connect", "work").Ends(0);
            world.Pass(60);
            That(work.IsUp, "the app does not show it");
            Same("Disconnected: Work", Shell.Start(world, "disconnect", "work").Ends(0), "output");
            world.Pass(120);
            That(work.Connection is Connection.None && Connects(world) == 1, $"the app takes it for a loss: {work.Connection}");
            Same("connecting sending connected disconnected_by_user", Events(world), "the log has it once");
        }
        // While the app connects, and while it waits for a code, which the service knows nothing of.
        var (busy, state) = Ready();
        Slow(busy);
        busy.Connect(state);
        Same("Disconnected: Work", Shell.Start(busy, "disconnect", "work").Ends(0), "output");
        busy.Pass(1);
        That(state.Connection is Connection.None, $"the app: {state.Connection}");
        busy.Service.Reset();
        busy.Connect(state);
        That(state.Connection is Connection.WaitingForCode, $"the app: {state.Connection}");
        Shell.Start(busy, "disconnect", "work").Ends(0);
        busy.Pass(40);
        That(state.Connection is Connection.None && Connects(busy) == 1, $"the app: {state.Connection}");
    }

    private static void DisconnectsWaiting()
    {
        var (world, work) = Ready(reconnects: true);
        world.Connect(work);
        world.Pass(600);
        world.Service.Connect = _ => Task.FromResult(new Reply("connect_failed", null, false, Reason: Reasons.ServerLost));
        ReconnectChecks.Drop(world, work);
        world.Pass(40);
        That(work.Reconnect != null, $"it does not wait: {work.Connection}");
        var before = Connects(world);
        var shell = Shell.Start(world, "disconnect", "work");
        world.Pass(0.5);
        Same("Disconnected: Work", shell.Ends(0), "output");
        world.Pass(300);
        That(work.Connection is Connection.None && Connects(world) == before, $"the app goes on: {work.Connection}");
        Same("Work is not connected.", Shell.Start(world, "disconnect", "work").Ends(0), "again");
    }

    private static void DisconnectsAll()
    {
        foreach (var isOpen in new[] { true, false })
        {
            var (world, work) = Ready(reconnects: true);
            var lab = world.Add("Lab", "MFRGGZDFMZTWQ2LK");
            AccountChecks.Add(world);
            world.Connect(work);
            world.Connect(lab);
            // Of a profile that is not here: another program of this user has made it.
            world.Service.Put(FakeService.Connected with { ProfileId = "foreign", Since = Start });
            world.Pass(5);
            if (!isOpen) world.Close();
            Same("All profiles are disconnected.", Shell.Start(world, "disconnect", "--all").Ends(0), "output");
            Same("foreign", string.Join(' ', world.Service.Sessions.Select(session => session.ProfileId)), "what is left");
            world.Pass(60);
            Same(2, Connects(world), "it is made again");
            var json = Shell.Start(world, "disconnect", "--all", "--json").Json(0).AsArray();
            Same("work lab mail", string.Join(' ', json.Select(profile => (string?)profile!["id"])), "profiles");
            That(json.All(profile => (string?)profile!["state"] == "disconnected"), $"wrong: {json}");
        }
    }

    private static void DisconnectFails()
    {
        var never = new TaskCompletionSource<Reply>().Task;
        var (world, _) = Ready(isOpen: false);
        Shell.Start(world, "connect", "work").Ends(0);
        world.Service.Disconnect = () => never;
        var shell = Shell.Start(world, "disconnect", "work", "--timeout", "5", "--json");
        world.Pass(6);
        Same("Work did not disconnect within 5 seconds.", shell.Fails(7, "timeout"), "in time");
        shell = Shell.Start(world, "disconnect", "work");
        world.Pass(1);
        shell.Cancel().Ends(130);
        world.Service.Disconnect = () => Task.FromResult(new Reply("busy"));
        shell = Shell.Start(world, "disconnect", "work");
        Same("", shell.Ends(5), "output");
        Same("passtunnel: The PassTunnel service did not confirm the end of Work. It may still be connected.\n", shell.Errors, "busy");
        That(!Events(world).Contains("by_user"), "the log says that it has ended");
        Same("connected", (string?)Shell.Start(world, "status", "work", "--json").Json(0)["state"], "state");
    }

    private static void Toggles()
    {
        var (world, work) = Ready();
        Same("Connected: Work (10.8.0.6)", Shell.Start(world, "toggle", "work").Ends(0), "first");
        world.Pass(40);
        That(work.IsUp, "the app does not show it");
        Same("Disconnected: Work", Shell.Start(world, "toggle").Ends(0), "second");
        world.Pass(1);
        world.Close();
        var shell = Shell.Start(world, "toggle", "--json", "--no-app");
        Same(("connected", 0), ((string?)shell.Json(0)["state"], shell.Opened), "third");
        world.Pass(40);
        Same("disconnected", (string?)Shell.Start(world, "toggle", "--json").Json(0)["state"], "fourth");
        // One that is being made counts as one.
        Slow(world);
        var connecting = Shell.Start(world, "connect", "work");
        Same("Disconnected: Work", Shell.Start(world, "toggle", "work").Ends(0), "while it connects");
        world.Pass(3);
        connecting.Ends(6);
    }

    private static void Accounts()
    {
        var world = new World();
        AccountChecks.Add(world);
        foreach (var command in new[] { "connect", "toggle" })
        {
            Same("Profile “mail” has no VPN to connect.", Shell.Start(world, command, "mail", "--json").Fails(2, "invalid_argument"), command);
            Shell.Start(world, command, "mail").Ends(2);
        }
        Same("Mail is not connected.", Shell.Start(world, "disconnect", "mail").Ends(0), "disconnect");
        That(!world.Service.Ops.Contains("connect"), "something was connected");
    }
}
