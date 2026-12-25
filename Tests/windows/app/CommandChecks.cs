using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

internal static class CommandChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("command line and window use the same tunnel after restart", Connected),
        ("command line lists only local metadata even without the service", Listed),
        ("command line reports the last end without server text", Ended),
        ("the window says in words how the last connection ended", InWords),
        ("command line gives up on a service that does not answer", Silent)
    ];

    internal static string Run(World world, int expected, params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var before = world.Protector.GivenOut.Count;
        var exit = CommandLine.Run(args, () => new(world.Files, world.Protector, World.Library),
            world.Service, world.Time, output, errors, () => ReconnectRecord.Load(world.Files), () => SignInRecord.Load(world.Files)).GetAwaiter().GetResult();
        Same(expected, exit, "exit");
        Same(before, world.Protector.GivenOut.Count, "secrets opened");
        var all = output.ToString() + errors;
        foreach (var part in new[] { Password[..8], Secret, Code(Start), KeyText, "auth-user-pass", "untrusted" })
            That(!all.Contains(part), "private text in command output");
        if (args.Contains("--json")) That(errors.ToString() == "", "unexpected diagnostic");
        return output.ToString();
    }

    internal static JsonNode Json(World world, string command = "status", int expected = 0) =>
        JsonNode.Parse(Run(world, expected, command, "--json"))!;

    private static void Connected()
    {
        var world = new World();
        var first = world.Add();
        var second = world.Add("Other");
        world.Connect(first);
        Same(first.Id, world.Service.Connects.Single().Original.ProfileId, "label");
        world.Service.Status = FakeService.Connected with
        {
            ProfileId = second.Id, Since = Start.AddSeconds(-12).AddMilliseconds(123), ConnectMilliseconds = 357,
            Detail = Password, LeftOut = [Secret]
        };
        // The old session file still says the first profile.
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(!world.Find("Work").IsActive && world.Find("Other").Up?.Since == Start.AddSeconds(-12).AddMilliseconds(123), "wrong profile or time");
        var rows = Json(world);
        That((string?)rows[0]!["state"] == "disconnected" && rows[0]!["since"] == null, "stale connection");
        var row = rows[1]!;
        That((string?)row["state"] == "connected" && (string?)row["ip"] == "10.8.0.6"
            && (string?)row["since"] == "2026-12-21T09:40:58Z" && (int?)row["duration_seconds"] == 11
            && (int?)row["connect_milliseconds"] == 357, "wrong connection fields");
        That(world.Find("Other").Since!.EndsWith($"took {0.4:0.0} s") && Run(world, 0, "status").Contains("357 ms"), "missing setup time");
        world.Service.Status = new("connecting", ProfileId: first.Id);
        That((string?)Json(world)[0]!["state"] == "connecting", "missing attempt");
        world.Service.Status = new("connected", ProfileId: "missing");
        Json(world, expected: 5);
    }

    private static void Listed()
    {
        var world = new World();
        That(Json(world, "list").AsArray().Count == 0, "not empty");
        world.Add();
        AccountChecks.Add(world, userName: "person");
        world.Service.Fail(ServiceState.NoAccess);
        var list = Json(world, "list");
        That((string?)list[0]!["password_mode"] == "keychain" && (string?)list[0]!["otp_mode"] == "totp"
            && list[0]!["state"] == null && (string?)list[1]!["type"] == "code", "profile metadata");
        That(Run(world, 0, "list").Contains("Work") && !world.Service.All.Any(), "list asked the service");
        That((string?)Json(world, expected: 5)["error"]!["code"] == "helper_unavailable", "access error");
        world.Service.Fail(ServiceState.NotRunning);
        Json(world, expected: 5);
        world.Service.Fail(ServiceState.NotInstalled);
        That((string?)Json(world, expected: 5)["error"]!["code"] == "helper_not_installed", "missing service");
        Json(world, "untrusted", 2);
    }

    private static void Ended()
    {
        var world = new World();
        var work = world.Add();
        world.Service.Status = new("connect_failed", "untrusted", LastEnd: new(work.Id, Start, "connect_failed", Reasons.Timeout, null, true));
        world.Actions.CheckService();
        world.Loop.Settle();
        var row = Json(world)[0]!;
        That((string?)row["state"] == "disconnected" && row["since"] == null && row["duration_seconds"] == null
            && (string?)row["failure"]!["kind"] == "timeout" && (bool?)row["failure"]!["credentials_sent"] == true
            && (string?)row["last_end"]!["at"] == "2026-12-21T09:41:10Z"
            && (string?)row["last_end"]!["code"] == "connect_failed", "missing last end");
        That(Run(world, 0, "status").Contains(Reasons.Timeout), "missing reason");
        world.Service.Status = new("disconnected");
        world.Service.Status = new("disconnected", LastEnd: new("gone", Start, "disconnected", Reasons.Requested, 777, true));
        That(Json(world)[0]!["last_end"] == null, "unrelated history");

        foreach (var (end, kind, error) in new (SessionEnd, string?, string?)[]
        {
            (new(work.Id, Start, "disconnected", Reasons.Requested, null, false), "cancelled", null),
            (new(work.Id, Start, "disconnected", Reasons.ServerLost, 900, true), null, null),
            (new(work.Id, Start, "sign_in_refused", null, null, true), "auth_rejected", "sign_in_refused"),
            (new(work.Id, Start, "connect_failed", Reasons.ServerLost, null, false), "unreachable", "server_lost"),
            (new(work.Id, Start, "connect_failed", Reasons.OpenVpnExited, null, false), "unreachable", "openvpn_exited"),
            (new(work.Id, Start, "connect_failed", Reasons.OpenVpnExited, null, true), "failed", "openvpn_exited"),
            (new(work.Id, Start, "route_conflict", null, null, true), "failed", "route_conflict")
        })
        {
            world.Service.Status = new(end.Code, "untrusted", Reason: end.Reason, LastEnd: end);
            row = Json(world)[0]!;
            Same(kind, (string?)row["failure"]?["kind"], $"kind of {end.Code} {end.Reason}");
            Same(error, (string?)row["error"], $"error of {end.Code} {end.Reason}");
        }
    }

    private static void InWords()
    {
        var world = new World();
        var work = world.Add();
        var other = world.Add("Other");
        foreach (var (code, reason, took, sent, words) in new (string, string?, long?, bool, string?)[]
        {
            ("disconnected", Reasons.Requested, 900, true, "Last connection ended at {0} · you disconnected"),
            ("disconnected", Reasons.SignedOut, 900, true, "Last connection ended at {0} · you signed out of Windows"),
            ("sign_in_expired", null, 900, true, "Last connection ended at {0} · the server asked for a new code"),
            ("internal_error", null, 900, true, "Last connection ended at {0}"),
            ("connect_failed", Reasons.Timeout, null, true, "Last try failed at {0} · the server didn’t answer"),
            ("sign_in_refused", null, null, true, "Last try failed at {0} · the server rejected the sign-in"),
            ("route_conflict", null, null, true, "Last try failed at {0}"),
            ("disconnected", Reasons.Requested, null, false, null)
        })
        {
            world.Service.Status = new(code, "untrusted", Reason: reason, LastEnd: new(work.Id, Start, code, reason, took, sent));
            world.Actions.CheckService();
            world.Loop.Settle();
            Same(words == null ? null : string.Format(words, Start.ToLocalTime().ToString("t", System.Globalization.CultureInfo.CurrentCulture)), work.LastLine, $"{code} {reason}");
            That(other.LastLine == null, "another profile has it");
        }
        // It is about the past: not beside a connection or a failure that has its own card.
        world.Service.Status = new("disconnected", LastEnd: new(work.Id, Start, "disconnected", Reasons.Requested, 900, true));
        world.Actions.CheckService();
        world.Loop.Settle();
        That(work.HasLastLine, "nothing is said");
        world.Service.Fail(ServiceState.NotRunning);
        world.Actions.CheckService();
        world.Loop.Settle();
        That(work.HasLastLine, "it is forgotten when the service stops");
        world.Service.Reset();
        world.Connect(work);
        That(work.IsUp && !work.HasLastLine, "it stands beside the connection");
    }

    private static void Silent()
    {
        var world = new World();
        world.Add();
        world.Service.AnswersStatus = () => new TaskCompletionSource<Reply>().Task;
        var output = new StringWriter();
        var asking = CommandLine.Run(["status", "--json"], () => new(world.Files, world.Protector, World.Library), world.Service, world.Time, output, new StringWriter());
        world.Pass(9);
        That(!asking.IsCompleted, "it gives up too early");
        world.Pass(2);
        That(asking.Wait(TimeSpan.FromSeconds(5)), "it waits for ever");
        Same(5, asking.Result, "exit");
        Same("helper_unavailable", (string?)JsonNode.Parse(output.ToString())!["error"]!["code"], "error");
    }
}
