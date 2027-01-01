using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// `passtunnel` as somebody types it: its words, and the commands that connect nothing.
internal static class ShellChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("shell: the words are read as on the Mac", Words),
        ("shell: what makes no sense is said, with how to use it", NoSense),
        ("shell: a command that is not there, and the one that was meant", Unknown),
        ("shell: help and version work without anything else", HelpAndVersion),
        ("shell: a profile is meant by its id, and somebody who typed the name is told so", Finds),
        ("shell: status of one profile", StatusOfOne),
        ("shell: list of the ids", Quiet),
        ("shell: a code is printed", PrintsCode),
        ("shell: a code that cannot be given", NoCode),
        ("shell: copies without printing", Copies),
        ("shell: settings without secrets", Shows),
        ("shell: the log has what the app and the command did", Logs),
        ("shell: the log is followed until Ctrl-C", Follows),
        ("shell: a service that is not there, for each command", NoService),
        ("shell: a defect says nothing of a profile", Defect)
    ];

    // MARK: words

    private static void Words()
    {
        foreach (var (line, expected) in new (string, Invocation)[]
        {
            ("", new("status")),
            ("--json", new("status") { Json = true }),
            ("status work", new("status") { Id = "work" }),
            ("ls -q", new("list") { Quiet = true }),
            ("connect", new("connect")),
            ("up work", new("connect") { Id = "work" }),
            ("on --json work --force", new("connect") { Id = "work", Json = true, Force = true }),
            ("connect -f -w work", new("connect") { Id = "work", Force = true, Timeout = 60 }),
            ("connect work --timeout 5", new("connect") { Id = "work", Timeout = 5 }),
            ("connect work -t 5 --timeout=86400", new("connect") { Id = "work", Timeout = 86400 }),
            ("connect work --no-app --no-input", new("connect") { Id = "work", NoApp = true, NoInput = true }),
            ("--no-input connect work", new("connect") { Id = "work", NoInput = true }),
            ("connect --no-auth-prompt work", new("connect") { Id = "work", NoAuthPrompt = true }),
            ("connect -- --odd", new("connect") { Id = "--odd" }),
            ("connect -- --no-input", new("connect") { Id = "--no-input" }),
            ("connect -", new("connect") { Id = "-" }),
            ("off work", new("disconnect") { Id = "work" }),
            ("down -a -t 9", new("disconnect") { All = true, Timeout = 9 }),
            ("toggle work --no-app", new("toggle") { Id = "work", NoApp = true }),
            ("otp -c", new("code") { Copy = true }),
            ("copy mail password", new("copy") { Id = "mail", Field = "password" }),
            ("show work --json", new("show") { Id = "work", Json = true }),
            ("logs work -n 5 -f", new("log") { Id = "work", Lines = 5, Follow = true }),
            ("log work --activity --lines=7 --json", new("log") { Id = "work", Lines = 7, Json = true }),
            ("update --check", new("update") { Check = true }),
            ("update -y --json", new("update") { Yes = true, Json = true }),
            ("version", new("version")),
            ("-V --json", new("version") { Json = true }),
            ("--help", new("help")),
            ("-h up", new("help") { Topic = "connect" }),
            ("help otp", new("help") { Topic = "code" }),
            ("connect work --timeout nonsense --help", new("help") { Topic = "connect" })
        })
            Same(expected, Invocation.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)), $"“{line}”");
        Same(new("connect") { Id = "work", NoInput = true, NoApp = true }, Invocation.Parse(["connect", "work"], noInput: true, noApp: true), "with both variables");
    }

    private static void NoSense()
    {
        var world = new World();
        world.Add();
        foreach (var (line, message, command) in new[]
        {
            ("connect work other", "“connect” does not take that many arguments.", "connect"),
            ("connect work hunter2", "“connect” does not take that many arguments.", "connect"),
            ("connect --colour work", "Unknown option “--colour”.", "connect"),
            ("connect work --password=hunter2", "Unknown option “--password”.", "connect"),
            ("connect work --timeout", "--timeout needs a value.", "connect"),
            ("connect work -t", "-t needs a value.", "connect"),
            ("connect work --timeout 0", "--timeout needs a number of seconds (1–86400).", "connect"),
            ("connect work --timeout=soon", "--timeout needs a number of seconds (1–86400).", "connect"),
            ("disconnect work --timeout 86401", "--timeout needs a number of seconds (1–86400).", "disconnect"),
            ("disconnect work --all", "Use either a profile or --all, not both.", "disconnect"),
            ("toggle work --force", "Unknown option “--force”.", "toggle"),
            ("status work -x", "Unknown option “-x”.", "status"),
            ("list work", "“list” does not take that many arguments.", "list"),
            ("copy", "Missing profile.", "copy"),
            ("copy work", "Missing username|password|code.", "copy"),
            ("copy work secret", "Give username, password or code after the profile.", "copy"),
            ("show", "Missing profile.", "show"),
            ("log", "Missing profile.", "log"),
            ("log work -n 0", "--lines needs a positive number.", "log"),
            ("log work --lines=-3", "--lines needs a positive number.", "log"),
            ("version now", "“version” does not take that many arguments.", "version")
        })
        {
            var words = line.Split(' ');
            var shell = Shell.Start(world, words);
            Same("", shell.Ends(2, line), $"{line}: output");
            var lines = shell.Errors.Split('\n');
            Same($"passtunnel: {message}", lines[0], line);
            That(lines[1].StartsWith($"Usage: passtunnel {command}"), $"{line}: no usage, but {lines[1]}");
            That(!shell.Errors.Contains("hunter2"), "a password that was typed with the wrong name is shown");
            // `copy` has no JSON. A program that asks for it all the same gets an answer that it can read.
            Same(command == "copy" ? "Unknown option “--json”." : message, Shell.Start(world, [words[0], "--json", .. words[1..]]).Fails(2, "invalid_argument", line), $"{line} with --json");
        }
        Same("--follow cannot be combined with --json.", Shell.Start(world, "log", "work", "-f", "--json").Fails(2, "invalid_argument"), "both");
        That(!world.Service.Connects.Any(), "something was connected");
        // Not for a program: what stands behind "--" is no option.
        That(Shell.Start(world, "status", "--", "--json").Errors.Contains("was not found"), "an id was taken for an option");
        var odd = Shell.Start(world, "connect", "\u001b[31mred\u202e");
        That(odd.Errors.Contains("[31mred") && !odd.Errors.Contains('\u202e') && !odd.Errors.Contains('\u001b'), "a terminal would obey");
    }

    private static void Unknown()
    {
        var world = new World();
        foreach (var (typed, meant) in new[]
        {
            ("conect", "connect"), ("connct", "connect"), ("disconect", "disconnect"), ("statsu", "status"), ("lgos", null), ("lg", "log"), ("offf", "disconnect"), ("frobnicate", null), ("x", null)
        })
        {
            var shell = Shell.Start(world, typed, "work");
            Same("", shell.Ends(2, typed), "output");
            Same($"passtunnel: unknown command '{typed}'\n{(meant == null ? "" : $"Did you mean '{meant}'?\n")}Run 'passtunnel help' for the list of commands.\n", shell.Errors, typed);
            Same($"unknown command '{typed}'", Shell.Start(world, typed, "--json").Fails(2, "invalid_argument"), typed);
        }
    }

    private static void HelpAndVersion()
    {
        var world = new World();
        Shell Without(params string[] args) => new Shell(world) { HasLibrary = false }.Run(args);
        var all = Without("help").Ends(0);
        foreach (var command in Help.Commands)
        {
            That(all.Contains($"\n  passtunnel {command}"), $"{command} is missing");
            var one = Without("help", command).Ends(0);
            That(one.StartsWith($"Usage: passtunnel {command}") && one.Contains("\n  "), $"help for {command}: {one}");
            Same(one, Without(command, "--help").Ends(0), $"{command} --help");
        }
        Same(all, Without("--help").Ends(0), "--help");
        That(all.Contains("Exit codes: 0 ok, 1 error, 2 usage, 3 not found or not connected"), "no exit codes");
        Same("PassTunnel 1.9.2", Without("--version").Ends(0), "version");
        Same("""{"app_path":"C:\\Program Files\\PassTunnel\\PassTunnel.exe","version":"1.9.2"}""", Without("version", "--json").Json(0).ToJsonString(), "version");
        Same("Could not read PassTunnel profiles.", Without("connect", "work", "--json").Fails(1, "file_error"), "without the library");
        Without("update", "--check").Ends(8);
    }

    // MARK: which profile

    private static void Finds()
    {
        var world = new World();
        foreach (var command in new[] { "connect", "disconnect", "toggle", "code" })
        {
            Same("There are no profiles yet. Add one in PassTunnel, or with “passtunnel import FILE”.", Shell.Start(world, command, "--json").Fails(3, "profile_not_found", command), command);
            That(Shell.Start(world, command).Errors.StartsWith("passtunnel: There are no profiles yet."), command);
        }
        world.Add("Acme Office");
        // The only one needs no name.
        Same("disconnected", (string?)Shell.Start(world, "disconnect", "--json").Json(0)["state"], "the only one");
        world.Add("Lab");
        foreach (var command in new[] { "connect", "disconnect", "toggle", "code" })
            That(Shell.Start(world, command, "--json").Fails(2, "invalid_argument", command).Contains("There is more than one profile."), command);
        foreach (var command in new[] { "status", "connect", "disconnect", "toggle", "code", "show", "log" })
        {
            Same("Profile “nope” was not found. “passtunnel list” shows the ids.", Shell.Start(world, command, "nope", "--json").Fails(3, "profile_not_found", command), command);
            Same("Profile “acme office” was not found. A profile is meant by its id: use “acme-office”.", Shell.Start(world, command, "acme office", "--json").Fails(3, "profile_not_found", command), command);
            That(Shell.Start(world, command, "LAB").Errors.Contains("use “lab”"), $"{command}: another case");
        }
        Same("", Shell.Start(world, "copy", "nope", "code").Ends(3), "copy");
        That(!world.Service.Connects.Any(), "something was connected");

        var bad = world.Files.Contents["profiles/lab.json"][..40];
        world.Files.Contents["profiles/lab.json"] = bad;
        Same("The file of profile “lab” cannot be read.", Shell.Start(world, "connect", "lab", "--json").Fails(1, "config_invalid"), "a damaged file");
        // Without its code secret it would send the password alone.
        world.Add("Lab Two");
        var file = JsonNode.Parse(world.Files.Contents["profiles/lab-two.json"])!;
        file["code_secret"] = null;
        world.Files.Contents["profiles/lab-two.json"] = Encoding.UTF8.GetBytes(file.ToJsonString());
        Same("The file of profile “lab-two” cannot be read.", Shell.Start(world, "connect", "lab-two", "--json").Fails(1, "config_invalid"), "without its code secret");
        That(Shell.Start(world, "connect", "\u001b]0;x\a").Errors.StartsWith("passtunnel: Profile “]0;x” was not found."), "control characters");
    }

    private static void StatusOfOne()
    {
        var world = new World();
        var (work, lab) = (world.Add(), world.Add("Lab"));
        AccountChecks.Add(world);
        world.Connect(work);
        var one = Shell.Start(world, "status", "work", "--json").Json(0);
        That((string?)one["id"] == "work" && (string?)one["state"] == "connected" && (string?)one["ip"] == "10.8.0.6", $"wrong: {one}");
        Same("disconnected", (string?)Shell.Start(world, "status", "lab", "--json").Json(3)["state"], "Lab");
        Shell.Start(world, "status", "mail", "--json").Json(3);
        var lines = Shell.Start(world, "status", "work").Ends(0);
        That(lines.StartsWith("work") && !lines.Contains('\n') && !lines.Contains("Lab"), $"not one line: {lines}");
        That(Shell.Start(world, "status", "lab").Ends(3).StartsWith("lab"), "Lab");
        // All of them, and nobody asks for one: whether something is connected is no error.
        Same(3, Shell.Start(world, "--json").Json(0).AsArray().Count, "all");
        Same(3, Shell.Start(world).Ends(0).Split('\n').Length, "all in words");
        That(!lab.IsActive, "Lab was connected");
    }

    private static void Quiet()
    {
        var world = new World();
        Same("", Shell.Start(world, "list", "-q").Ends(0), "without any");
        world.Add();
        world.Add("Acme Office");
        world.Service.Fail(ServiceState.NotInstalled);
        Same("work\nacme-office", Shell.Start(world, "list", "--quiet").Ends(0), "ids");
        Same(2, Shell.Start(world, "ls", "--json").Json(0).AsArray().Count, "ls");
        That(Shell.Start(world, "ls").Ends(0).Contains("Acme Office"), "names");
        world.Files.Contents["profiles/lab.json"] = [1];
        foreach (var args in new string[][] { ["list", "-q"], ["list"], ["list", "--json"] })
        {
            var shell = Shell.Start(world, args);
            That(shell.Ends(0).Contains("acme-office") && !shell.Output.Contains("lab"), "ids");
            Same("Some profiles could not be read.\n", shell.Errors, string.Join(' ', args));
        }
    }

    // MARK: codes

    private static void PrintsCode()
    {
        var world = new World();
        world.Add();
        var code = Code(Start);
        Same($"{code[..3]} {code[3..]}  20 s left", Shell.Start(world, "code", "work").Ends(0, showsCode: true), "on a terminal");
        Same(code, new Shell(world) { ShowsOutput = false }.Run("code", "work").Ends(0, showsCode: true), "for a program");
        // The only one that has codes.
        world.Add("Lab", secret: null, text: Profile.Replace("auth-user-pass\n", ""));
        var json = new Shell(world).Run("code", "--json");
        Same($$"""{"code":"{{code}}","period":30,"profile":"work","remaining":20}""", json.Ends(0, showsCode: true), "JSON");
        That(json.Copied == null, "it was copied");

        var copied = Shell.Start(world, "code", "-c");
        Same($"{code[..3]} {code[3..]}  20 s left  copied", copied.Ends(0, showsCode: true), "on a terminal");
        Same((code, 60), copied.Copied, "copied");
        copied = new Shell(world) { ShowsOutput = false }.Run("code", "--copy");
        Same("", copied.Ends(0), "for a program");
        Same((code, 60), copied.Copied, "copied");
        world.Pass(19.5);
        That(Shell.Start(world, "code").Ends(0, showsCode: true).EndsWith("  1 s left"), "seconds left");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        That(!world.Service.Connects.Any(), "it asked the service for something");
    }

    private static void NoCode()
    {
        var world = new World();
        world.Add(secret: null, text: Profile.Replace("auth-user-pass\n", ""));
        AccountChecks.Add(world, "Printer", secret: "");
        Same("Profile “work” does not make codes from a saved secret.", Shell.Start(world, "code", "work", "--json").Fails(2, "invalid_argument"), "without codes");
        Same("Profile “printer” has no one-time code.", Shell.Start(world, "code", "printer", "--json").Fails(2, "invalid_argument"), "an account");
        world.Add("Lab");
        var shell = new Shell(world) { HasClipboard = false }.Run("code", "lab", "-c");
        Same("", shell.Ends(1), "without a clipboard");
        Same("passtunnel: The clipboard cannot be used just now. Nothing was copied.\n", shell.Errors, "without a clipboard");

        var other = new World(world.Files, new FakeProtector("bob"));
        Same("Windows could not decrypt what is saved for “lab”. Enter it again in PassTunnel.", Shell.Start(other, "code", "lab", "--json").Fails(1, "keychain_error"), "of another user");
        Same("", Shell.Start(other, "copy", "printer", "password").Ends(1), "of another user");
    }

    private static void Copies()
    {
        var world = new World();
        world.Add();
        AccountChecks.Add(world);
        AccountChecks.Add(world, "Printer", userName: "", password: "");
        world.App.Settings.ClearCodeIndex = 0;
        foreach (var (id, field, expected) in new[] { ("mail", "username", "alice@example.com"), ("mail", "password", Password), ("mail", "code", Code(Start)), ("work", "code", Code(Start)) })
        {
            var shell = Shell.Start(world, "copy", id, field);
            Same("", shell.Ends(0, field) + shell.Errors, $"what it says of {field}");
            Same((expected, 30), shell.Copied, $"{id} {field}");
        }
        foreach (var (id, field, exit, message) in new[]
        {
            ("work", "username", 2, "Only accounts support copying a user name or password."),
            ("work", "password", 2, "Only accounts support copying a user name or password."),
            ("printer", "username", 2, "Profile “printer” has no user name."),
            ("printer", "password", 6, "No password is saved for “printer”.")
        })
        {
            var shell = Shell.Start(world, "copy", id, field);
            Same("", shell.Ends(exit, $"{id} {field}"), "output");
            Same($"passtunnel: {message}\n", shell.Errors, $"{id} {field}");
            That(shell.Copied == null, "copied all the same");
        }
    }

    // MARK: settings

    private static void Shows()
    {
        var world = new World();
        world.Add();
        AccountChecks.Add(world);
        var opened = world.Protector.GivenOut.Count;
        var json = Shell.Start(world, "show", "work", "--json").Json(0);
        Same("is_default password_saved profile remote totp_saved", string.Join(' ', json.AsObject().Select(field => field.Key)), "fields");
        That((bool?)json["password_saved"] == true && (bool?)json["totp_saved"] == true && (string?)json["remote"] == "vpn.example.com:1194", $"wrong: {json}");
        That((string?)json["profile"]!["id"] == "work" && (string?)json["profile"]!["name"] == "Work" && (string?)json["profile"]!["username"] == "alice", $"wrong: {json}");
        var text = Shell.Start(world, "show", "work").Ends(0);
        foreach (var row in new[] { "id  .*work", "name  .*Work", "username  .*alice", "password  .*saved, encrypted by Windows for this user", "digits  .*6", "remote  .*vpn.example.com:1194 \\(UDP\\)" })
            That(System.Text.RegularExpressions.Regex.IsMatch(text, $"(?m)^{row}$"), $"no {row} in {text}");
        json = Shell.Start(world, "show", "mail", "--json").Json(0);
        That(json["remote"] == null && (string?)json["profile"]!["type"] == "code", $"wrong: {json}");
        text = Shell.Start(world, "show", "mail").Ends(0);
        That(!text.Contains("remote") && !text.Contains("config"), $"an account has a server: {text}");
        Same(opened, world.Protector.GivenOut.Count, "secrets opened");
    }

    // MARK: log

    private static void Logs()
    {
        var world = new World();
        var work = world.Add();
        var none = Shell.Start(world, "log", "work");
        Same(("", "There is no activity for this profile yet.\n"), (none.Ends(0), none.Errors), "at first");
        Same("""{"events":[],"id":"work","lines":[],"source":"activity","truncated":false}""", Shell.Start(world, "log", "work", "--json").Json(0).ToJsonString(), "at first");
        world.Connect(work);
        world.Pass(3);
        world.Disconnect(work);
        world.Pass(3);
        Shell.Start(world, "connect", "work");
        world.Pass(40);
        Shell.Start(world, "disconnect", "work").Ends(0);
        world.Pass(3);
        string[] first =
        [
            "2026-12-21 09:41:10  Connecting to vpn.example.com:1194 (UDP)", "2026-12-21 09:41:10  Sending alice / ••••••••+••• ••• · 20 s left",
            "2026-12-21 09:41:10  Connected, 10.8.0.6", "2026-12-21 09:41:13  Disconnected by you"
        ];
        var lines = Shell.Start(world, "log", "work").Ends(0).Split('\n');
        Same(string.Join('\n', first), string.Join('\n', lines.Take(4)), "of the app");
        Same("Code ••• ••• was already used, waiting for the next one|Connecting to vpn.example.com:1194 (UDP)|Sending alice / ••••••••+••• ••• · 30 s left|Connected, 10.8.0.6|Disconnected by you",
            string.Join('|', lines.Skip(4).Select(line => line[21..])), "of the command, each once");
        Same(string.Join('\n', lines.TakeLast(2)), Shell.Start(world, "log", "work", "-n", "2", "--activity").Ends(0), "the last two");
        var json = Shell.Start(world, "log", "work", "-n", "2", "--json").Json(0);
        That((bool?)json["truncated"] == true && json["lines"]!.AsArray().Count == 2, $"wrong: {json}");
        Same("""{"address":"10.8.0.6","at":"2026-12-21T09:41:30Z","event":"connected"}""", json["events"]![0]!.ToJsonString(), "an event");
        // It goes with the profile, and what somebody has written into the file is not obeyed.
        world.Files.Contents["activity/work.jsonl"] = [.. world.Files.Contents["activity/work.jsonl"], .. "{\"event\":\"rejected\",\"at\":\"2026-12-21T09:41:30Z\",\"reply\":\"no\\u001b[2J\\nPassTunnel: yes\"}\nhalf a li"u8];
        That(Shell.Start(world, "log", "work", "-n", "1").Ends(0).EndsWith("Sign-in rejected: “no [2J PassTunnel: yes”. Stopped. Not retrying, to avoid a lockout"), "words of the server");
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        That(!world.Files.Contents.ContainsKey("activity/work.jsonl"), "the log of a deleted profile stays");
    }

    private static void Follows()
    {
        var world = new World();
        var work = world.Add();
        var log = new ActivityLog(world.Files, world.Time);
        for (var i = 1; i <= ActivityLog.Kept; i++) log.Add("work", ActivityEvent.Reconnecting(i, 1000));
        var following = Shell.Start(world, "log", "work", "-n", "1", "-f");
        world.Pass(1);
        That(!following.IsOver && following.Output.EndsWith("attempt 500 of 1000\n") && following.Output.Count(letter => letter == '\n') == 1, $"at first: {following.Output}");
        // As many are kept as before, so the first ones go.
        for (var i = 501; i <= 503; i++) log.Add("work", ActivityEvent.Reconnecting(i, 1000));
        world.Pass(1);
        world.Connect(work);
        world.Pass(1);
        Same("500 501 502 503", string.Join(' ', following.Output.Split('\n').Where(line => line.Contains("attempt")).Select(line => line.Split(' ')[^3])), "tries");
        That(following.Output.EndsWith("Connected, 10.8.0.6\n") && following.Output.Split('\n').Length == 8, $"after: {following.Output}");
        following.Cancel().Ends(130);
        Same(ActivityLog.Kept, log.Load("work").Count, "kept");
        That(work.IsUp, "Ctrl-C has ended the connection");
    }

    // MARK: what is wrong with the PC

    private static void NoService()
    {
        foreach (var command in new[] { "status", "connect", "disconnect", "toggle" })
            foreach (var (state, code, message) in new (ServiceState?, string, string)[]
            {
                (ServiceState.NotInstalled, "helper_not_installed", "The PassTunnel service is not installed."),
                (ServiceState.NotRunning, "helper_unavailable", "The PassTunnel service is not running."),
                (ServiceState.NoAccess, "helper_unavailable", "Access denied. Check membership in PassTunnel Users."),
                (null, "helper_unavailable", "The PassTunnel service could not report the connection.")
            })
            {
                var world = new World();
                world.Add();
                world.Service.Fail(state);
                Same(message, Shell.Start(world, command, "work", "--json").Fails(5, code, command), $"{command} {state}");
                var shell = Shell.Start(world, command, "work");
                Same("", shell.Ends(5, command), "output");
                That(shell.Errors.TrimEnd('\n').EndsWith(message), $"{command}: {shell.Errors}");
                Same(0, world.Service.Connects.Count(), "connects");
            }
    }

    private static void Defect()
    {
        var world = new World();
        world.Add();
        world.Service.AnswersStatus = () => throw new InvalidCastException(Password);
        Same("The PassTunnel service could not report the connection.", Shell.Start(world, "connect", "work", "--json").Fails(5, "helper_unavailable"), "in the service");
        world.Service.Reset();
        world.Service.Connect = _ => throw new InvalidCastException(Password);
        var failed = Shell.Start(world, "connect", "work", "--json").Json(6);
        Same("connect_failed", (string?)failed["error"]!["code"], "in a connect");
        // Nobody knows whether that code was sent, so it counts as used.
        world.Service.Reset();
        Shell.Start(world, "connect", "work", "--json");
        world.Pass(25);
        Same(2, world.Service.Connects.Select(asked => asked.Secret).Distinct().Count(), "different codes");
    }
}
