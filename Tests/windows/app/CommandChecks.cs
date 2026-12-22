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
        ("command line reports the last end without server text", Ended)
    ];

    private static string Run(World world, int expected, params string[] args)
    {
        var output = new StringWriter();
        var errors = new StringWriter();
        var before = world.Protector.GivenOut.Count;
        var exit = CommandLine.Run(args, () => new(world.Files, world.Protector, World.Library),
            world.Service, world.Time, output, errors).GetAwaiter().GetResult();
        Same(expected, exit, "exit");
        Same(before, world.Protector.GivenOut.Count, "secrets opened");
        var all = output.ToString() + errors;
        foreach (var part in new[] { Password[..8], Secret, Code(Start), KeyText, "auth-user-pass", "untrusted" })
            That(!all.Contains(part), "private text in command output");
        if (args.Contains("--json")) That(errors.ToString() == "", "unexpected diagnostic");
        return output.ToString();
    }

    private static JsonNode Json(World world, string command = "status", int expected = 0) =>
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
        That(world.Find("Other").Timing.Contains("357 ms") && Run(world, 0, "status").Contains("357 ms"), "missing setup time");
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
        That(work.Timing.Contains(Reasons.Timeout), "missing end in the window");
        var row = Json(world)[0]!;
        That((string?)row["state"] == "disconnected" && row["since"] == null && row["duration_seconds"] == null
            && (string?)row["failure"]!["kind"] == "timeout" && (bool?)row["failure"]!["credentials_sent"] == true
            && (string?)row["last_end"]!["at"] == "2026-12-21T09:41:10Z"
            && (string?)row["last_end"]!["code"] == "connect_failed", "missing last end");
        That(Run(world, 0, "status").Contains(Reasons.Timeout), "missing reason");
        world.Service.Status = new("disconnected", LastEnd: new("gone", Start, "disconnected", Reasons.Requested, 777));
        That(Json(world)[0]!["last_end"] == null, "unrelated history");
    }
}
