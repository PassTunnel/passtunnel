using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.ShellConnectChecks;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// `passtunnel mcp`: what an assistant gets to read, and what it can do.
internal static class McpChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("mcp: the older protocol, which begins with a greeting", Greets),
        ("mcp: the protocol whose requests stand alone", StandsAlone),
        ("mcp: what is no request is refused, and the next one answered", Refuses),
        ("mcp: lines are cut wherever they come in two, and never kept without end", Cuts),
        ("mcp: read-only unless the user allows more", ReadOnly),
        ("mcp: every result has the fields that its tool promises", KeepsPromises),
        ("mcp: arguments have to be right", Arguments),
        ("mcp: what it reads, without a secret", Reads),
        ("mcp: without the service it says so", WithoutService),
        ("mcp: connects and disconnects as the command does", Connects),
        ("mcp: what cannot be connected, and why", CannotConnect),
        ("mcp: while a connect waits, everything else is answered", Beside),
        ("mcp: a connect that nobody waits for", WithoutWait),
        ("mcp: a request that is cancelled ends what it began, and is not answered", Cancelled),
        ("mcp: at the end of the input it finishes what was asked", Finishes),
        ("mcp: Ctrl-C ends it, and what it began", Interrupted),
        ("mcp: it ends when an update waits for it", LeavesForUpdate),
        ("mcp: a second connect of a profile follows the first, and sends nothing", Joins),
        ("mcp: a connect after a disconnect is not what that ends", InTurn),
        ("mcp: nothing of a connect goes on when it is answered", LetsGo),
        ("mcp: an old failure is gone when somebody else has connected since", Forgets),
        ("mcp: many questions at once, and few for the service", AsksLittle),
        ("mcp: a server's words in what was not set are redacted", RedactsNotSet),
        ("mcp: whoever does not read its output keeps nothing waiting", NobodyReads),
        ("mcp: in the help and among the commands", InHelp)
    ];

    /// An assistant's side of it.
    private sealed class Client
    {
        private readonly World world;
        private int read, next;
        public Shell Shell { get; }

        public Client(World world, bool allowConnect = true, bool greets = true, Shell? shell = null)
        {
            this.world = world;
            Shell = (shell ?? new Shell(world) { ShowsOutput = false }).Run(allowConnect ? ["mcp", "--allow-connect"] : ["mcp"]);
            if (!greets) return;
            var answer = Ask("initialize", """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"checks","version":"1"}}""");
            Same("2025-11-25", (string?)answer["result"]!["protocolVersion"], "protocol");
            Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        public void Send(string line) => Shell.Give(Encoding.UTF8.GetBytes(line + "\n"));

        /// What has come since the last time. No line may have a secret, whatever it is.
        public IReadOnlyList<JsonNode> Heard()
        {
            var all = Shell.Raw;
            That(!all.Contains('\r') && (all.Length == 0 || all.EndsWith('\n')), "a line does not end as it has to");
            foreach (var part in new[] { Password[..8], Secret, KeyText, "auth-user-pass", Code(world.Time.GetUtcNow()), Code(Start) }) That(!(all + Shell.Errors).Contains(part), "private text in what it says");
            var lines = all[read..].Split('\n', StringSplitOptions.RemoveEmptyEntries);
            read = all.Length;
            return [.. lines.Select(line => JsonNode.Parse(line)!)];
        }

        public JsonNode One(string what = "") => Heard() is [var one] ? one : throw new CheckFailed($"{what}: not one answer");

        /// <returns>The id of the request.</returns>
        public int Begin(string method, string? parameters = null)
        {
            Send($$"""{"jsonrpc":"2.0","id":{{++next}},"method":"{{method}}"{{(parameters == null ? "" : $",\"params\":{parameters}")}}}""");
            return next;
        }

        public JsonNode Ask(string method, string? parameters = null)
        {
            var id = Begin(method, parameters);
            var answer = One(method);
            Same(id, (int?)answer["id"], $"{method}: id");
            return answer;
        }

        public int BeginTool(string name, string arguments = "{}") => Begin("tools/call", $$"""{"name":"{{name}}","arguments":{{arguments}}}""");

        public JsonNode Tool(string name, string arguments = "{}")
        {
            BeginTool(name, arguments);
            return Value(One(name), name);
        }

        /// The text and the structure say the same.
        public static JsonNode Value(JsonNode answer, string what)
        {
            var result = answer["result"] ?? throw new CheckFailed($"{what}: {answer}");
            That((bool?)result["isError"] == false, $"{what}: {result}");
            var text = JsonNode.Parse((string)result["content"]![0]!["text"]!)!;
            That(JsonNode.DeepEquals(text, result["structuredContent"]), $"{what}: the text says something else");
            return text;
        }

        public string Fails(string name, string arguments, string code)
        {
            BeginTool(name, arguments);
            return Failure(One(name), code, $"{name} {arguments}");
        }

        public static string Failure(JsonNode answer, string code, string what)
        {
            var result = answer["result"] ?? throw new CheckFailed($"{what}: {answer}");
            That((bool?)result["isError"] == true && result["structuredContent"] == null, $"{what}: {result}");
            var error = JsonNode.Parse((string)result["content"]![0]!["text"]!)!["error"]!;
            Same(code, (string?)error["code"], $"{what}: {error}");
            return (string)error["message"]!;
        }

        public string State(string id = "work") => (string)Tool("get_status", $$"""{"profile_id":"{{id}}"}""")["profiles"]![0]!["state"]!;
    }

    private const string Work = """{"profile_id":"work"}""";

    // MARK: protocol

    private static void Greets()
    {
        var (world, _) = Ready();
        foreach (var (asked, agreed, hasTitle, hasHints) in new[]
        {
            ("2025-11-25", "2025-11-25", true, true), ("2025-06-18", "2025-06-18", true, true), ("2025-03-26", "2025-03-26", false, true), ("2024-11-05", "2024-11-05", false, false), ("1999-01-01", "2025-11-25", true, true),
            ("2026-07-28", "2025-11-25", true, true)
        })
        {
            var client = new Client(world, greets: false);
            var result = client.Ask("initialize", $$$"""{"protocolVersion":"{{{asked}}}","capabilities":{}}""")["result"]!;
            Same(agreed, (string?)result["protocolVersion"], asked);
            That((string?)result["serverInfo"]!["name"] == "passtunnel" && (string?)result["serverInfo"]!["version"] == "1.9.2" && result["capabilities"]!["tools"] != null, $"{asked}: {result}");
            var tool = client.Ask("tools/list")["result"]!["tools"]![0]!;
            Same((hasTitle, hasTitle, hasHints), (tool["title"] != null, tool["outputSchema"] != null, tool["annotations"] != null), $"{asked}: what a tool says of itself");
            Same(hasTitle, client.Ask("tools/call", """{"name":"list_profiles"}""")["result"]!["structuredContent"] != null, $"{asked}: structure");
            That(client.Ask("ping")["result"] is JsonObject { Count: 0 }, "ping");
        }
        var early = new Client(world, greets: false);
        Same(-32602, (int?)early.Ask("tools/list")["error"]!["code"], "without a greeting");
        That(early.Ask("ping")["result"] != null, "ping without a greeting");
        Same(-32602, (int?)early.Ask("initialize", "{}")["error"]!["code"], "without a version");
    }

    private static void StandsAlone()
    {
        var (world, _) = Ready();
        var client = new Client(world, greets: false);
        const string meta = """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}""";
        var found = client.Ask("server/discover", $$"""{"_meta":{{meta}}}""")["result"]!;
        That((string?)found["supportedVersions"]![0] == "2026-07-28" && (string?)found["resultType"] == "complete" && (int?)found["ttlMs"] == 0 && ((string)found["instructions"]!).Contains("Windows"), $"discover: {found}");
        Same("passtunnel", (string?)found["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"], "who it is");
        var list = client.Ask("tools/list", $$"""{"_meta":{{meta}}}""")["result"]!;
        That((string?)list["cacheScope"] == "private" && list["tools"]!.AsArray().Count == 7, $"list: {list}");
        var called = client.Ask("tools/call", $$"""{"_meta":{{meta}},"name":"list_profiles"}""")["result"]!;
        That((string?)called["resultType"] == "complete" && called["structuredContent"]!["profiles"]!.AsArray().Count == 1, $"call: {called}");
        var unknown = client.Ask("tools/list", """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2030-01-01"}}""")["error"]!;
        That((int?)unknown["code"] == -32022 && (string?)unknown["data"]!["requested"] == "2030-01-01", $"another version: {unknown}");
        Same(-32602, (int?)client.Ask("tools/list", """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}""")["error"]!["code"], "without capabilities");
        Same(-32602, (int?)client.Ask("tools/list", """{"_meta":{"io.modelcontextprotocol/protocolVersion":5}}""")["error"]!["code"], "a version that is a number");
        // It has agreed on nothing by that.
        Same(-32602, (int?)client.Ask("tools/list")["error"]!["code"], "without a version");
    }

    private static void Refuses()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        foreach (var (line, code, id) in new (string, int, string?)[]
        {
            ("nonsense", -32700, null), ("{\"jsonrpc\":\"2.0\",\"id\":1", -32700, null), ("[]", -32600, null), ("5", -32600, null), ("{}", -32600, null),
            ("""{"jsonrpc":"1.0","id":"a","method":"ping"}""", -32600, "\"a\""), ("""{"jsonrpc":"2.0","id":7}""", -32600, "7"), ("""{"jsonrpc":"2.0","id":null,"method":"ping"}""", -32600, null),
            ("""{"jsonrpc":"2.0","id":1.5,"method":"ping"}""", -32600, null), ("""{"jsonrpc":"2.0","id":true,"method":"ping"}""", -32600, null), ("""{"jsonrpc":"2.0","id":8,"method":"ping","params":[]}""", -32602, "8"),
            ("""{"jsonrpc":"2.0","id":9,"method":"resources/list"}""", -32601, "9"), ("""{"jsonrpc":"2.0","id":10,"method":"tools/call"}""", -32602, "10"),
            ("""{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"get_code"}}""", -32602, "11"), ("""{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"diagnose","arguments":[]}}""", -32602, "12"),
            // Half of a letter is no text.
            ("""{"jsonrpc":"2.0","id":"\ud800","method":"ping"}""", -32700, null), ("""{"jsonrpc":"2.0","id":13,"method":"ping","params":{"\ud800":1}}""", -32700, null),
            (new string('[', 5000), -32700, null)
        })
        {
            client.Send(line);
            var answer = client.One(line[..Math.Min(line.Length, 80)]);
            Same((code, id), ((int)answer["error"]!["code"]!, answer["id"]?.ToJsonString()), line[..Math.Min(line.Length, 80)]);
        }
        client.Shell.Give([.. "{\"jsonrpc\":\"2.0\",\"id\":\""u8, 0xff, .. "\",\"method\":\"ping\"}\n"u8]);
        Same(-32700, (int?)client.One("no UTF-8")["error"]!["code"], "no UTF-8");
        // What nobody waits for an answer to.
        foreach (var line in new[] { "", "  ", """{"jsonrpc":"2.0","method":"notifications/unknown"}""", """{"jsonrpc":"2.0","method":"ping","params":5}""", """{"jsonrpc":"2.0","id":3,"result":{}}""", """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99}}""" })
        {
            client.Send(line);
            Same(0, client.Heard().Count, line);
        }
        client.Send("""{"jsonrpc":"2.0","id":"ö","method":"ping"}""" + "\r");
        Same("ö", (string?)client.One("a text")["id"], "id");
        client.Send("""{"jsonrpc":"2.0","id":12345678901234567890,"method":"ping"}""");
        Same("12345678901234567890", client.One("a large number")["id"]!.ToJsonString(), "id");
        Same("", client.Shell.Errors.Split('\n')[^1], "what else it says");
        That(client.Shell.Errors.Split('\n')[..^1].All(line => line.StartsWith("passtunnel mcp: ")), "something else on the errors");
    }

    private static void Cuts()
    {
        var reader = new LineReader(5);
        static string Said(IReadOnlyList<byte[]?> lines) => string.Join('|', lines.Select(line => line == null ? "too long" : Encoding.UTF8.GetString(line)));
        Same("", Said(reader.Feed("ab"u8)), "half");
        Same("abc|de", Said(reader.Feed("c\nde\r\nf"u8)), "the rest");
        Same("f12|12345|too long|", Said(reader.Feed("12\n12345\r\n123456\n\n"u8)), "at the limit");
        Same("", Said(reader.Feed("12345678"u8)), "no end yet");
        Same("", Said(reader.Feed("9"u8)), "still none");
        Same("too long|ok", Said(reader.Feed("\nok\n"u8)), "after one that was too long");
        Same("", Said(reader.Finish()), "nothing left");
        reader.Feed("last"u8);
        Same("last", Said(reader.Finish()), "without an end");
        reader.Feed("1234567"u8);
        Same("too long", Said(reader.Finish()), "too long, and without an end");

        var client = new Client(Ready().Item1);
        client.Send($$$"""{"jsonrpc":"2.0","id":1,"method":"ping","params":{"a":"{{{new string('a', McpServer.LongestLine)}}}"}}""");
        Same(-32700, (int?)client.One("too long")["error"]!["code"], "too long");
        client.Shell.Give("""{"jsonrpc":"2.0","id":2,"""u8.ToArray());
        Same(0, client.Heard().Count, "half a message");
        client.Shell.Give("\"method\":\"ping\"}\n{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"ping\"}\n"u8.ToArray());
        Same("2 3", string.Join(' ', client.Heard().Select(answer => (int)answer["id"]!)), "two at once");
    }

    // MARK: tools

    private static void ReadOnly()
    {
        var (world, _) = Ready();
        var client = new Client(world, allowConnect: false);
        const string readers = "list_profiles get_status get_logs route_for diagnose";
        static string Names(JsonNode answer) => string.Join(' ', answer["result"]!["tools"]!.AsArray().Select(tool => (string)tool!["name"]!));
        Same(readers, Names(client.Ask("tools/list")), "tools");
        foreach (var name in new[] { "connect", "disconnect" })
            Same(-32602, (int?)client.Ask("tools/call", $$"""{"name":"{{name}}","arguments":{{Work}}}""")["error"]!["code"], name);
        Same(0, ShellConnectChecks.Connects(world), "connects");
        That(client.Shell.Errors.Contains("read-only"), "it does not say so");
        client = new Client(world);
        var all = client.Ask("tools/list");
        Same($"{readers} connect disconnect", Names(all), "tools");
        foreach (var tool in all["result"]!["tools"]!.AsArray())
        {
            var changes = (string?)tool!["name"] is "connect" or "disconnect";
            That((bool?)tool["annotations"]!["readOnlyHint"] == !changes && tool["annotations"]!["destructiveHint"] != null == changes, $"{tool["name"]}: hints");
            That((bool?)tool["inputSchema"]!["additionalProperties"] == false, $"{tool["name"]}: arguments");
        }
    }

    /// Whether a value is what a schema says, and has no field that it does not name.
    private static void Fits(JsonNode? value, JsonNode schema, string where)
    {
        switch ((string?)schema["type"])
        {
            case "object":
                var fields = value as JsonObject ?? throw new CheckFailed($"{where}: no object: {value}");
                foreach (var needed in schema["required"]?.AsArray() ?? []) That(fields.ContainsKey((string)needed!), $"{where}: {needed} is missing");
                foreach (var (name, field) in fields) Fits(field, schema["properties"]![name] ?? throw new CheckFailed($"{where}: {name} is not in the schema"), $"{where}.{name}");
                break;
            case "array":
                foreach (var item in value as JsonArray ?? throw new CheckFailed($"{where}: no list: {value}")) Fits(item, schema["items"]!, $"{where}[]");
                break;
            case "string":
                That(value?.GetValueKind() == System.Text.Json.JsonValueKind.String, $"{where}: no text: {value}");
                if (schema["enum"] is JsonArray all) That(all.Any(one => (string)one! == (string)value!), $"{where}: {value} is not in the list");
                break;
            case "integer": That(value is JsonValue number && number.ToJsonString().All(letter => char.IsAsciiDigit(letter) || letter == '-'), $"{where}: no number: {value}"); break;
            case "boolean": That(value?.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False, $"{where}: neither true nor false: {value}"); break;
            default: throw new CheckFailed($"{where}: a schema without a type");
        }
    }

    private static void KeepsPromises()
    {
        var (world, _) = Ready();
        world.Add("Second");
        AccountChecks.Add(world);
        var client = new Client(world);
        var schemas = client.Ask("tools/list")["result"]!["tools"]!.AsArray().ToDictionary(tool => (string)tool!["name"]!, tool => tool!["outputSchema"]!);
        void Look(string name, string arguments = "{}") => Fits(client.Tool(name, arguments), schemas[name], name);
        void LookAtAll()
        {
            foreach (var name in new[] { "list_profiles", "get_status" }) Look(name);
            foreach (var id in new[] { "work", "second" }) Look("get_logs", $$"""{"profile_id":"{{id}}"}""");
            foreach (var target in new[] { "10.8.0.9", "vpn.example.com", "2001:db8::1", "10.0.0.0/8" }) Look("route_for", $$"""{"target":"{{target}}"}""");
            foreach (var clock in new[] { "false", "true" }) Look("diagnose", $$"""{"check_clock":{{clock}}}""");
        }
        LookAtAll();
        Look("connect", Work);
        world.Pass(60);
        Look("connect", """{"profile_id":"second"}""");
        LookAtAll();
        Look("disconnect", Work);
        LookAtAll();
        // One that failed, which has more to say.
        world.Pass(60);
        world.Service.Connect = _ =>
        {
            world.Service.End("work", null, "sign_in_refused", wasUp: false);
            return Task.FromResult(new Reply("sign_in_refused", "wrong", SignInSent: true));
        };
        client.Tool("disconnect", """{"profile_id":"second"}""");
        client.Fails("connect", Work, "credentials_rejected");
        LookAtAll();
        world.Pass(60);
        Slow(world);
        client.BeginTool("connect", """{"profile_id":"work","wait":false}""");
        world.Pass(1);
        Fits(Client.Value(client.One(), "connect"), schemas["connect"], "connect");
        LookAtAll();
    }

    private static void Arguments()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        foreach (var (name, arguments, words) in new[]
        {
            ("list_profiles", """{"all":true}""", "Unknown argument all"), ("get_status", """{"profile_id":5}""", "profile_id must be"), ("get_status", """{"profile_id":"../work"}""", "profile_id must be"),
            ("get_status", """{"profile_id":"work\n"}""", "profile_id must be"), ("get_logs", "{}", "Missing argument profile_id"), ("get_logs", """{"profile_id":"work","lines":0}""", "from 1 to 500"),
            ("get_logs", """{"profile_id":"work","lines":501}""", "from 1 to 500"), ("get_logs", """{"profile_id":"work","lines":1.5}""", "from 1 to 500"), ("get_logs", """{"profile_id":"work","lines":"5"}""", "from 1 to 500"),
            ("get_logs", """{"profile_id":"work","source":"raw"}""", "source must be one of: activity"), ("route_for", "{}", "target must be"), ("route_for", """{"target":""}""", "target must be"),
            ("route_for", $$"""{"target":"{{new string('a', 254)}}"}""", "target must be"), ("diagnose", """{"check_clock":1}""", "true or false"), ("connect", "{}", "Missing argument profile_id"),
            ("connect", """{"profile_id":"work","force":true}""", "Unknown argument force"), ("connect", """{"profile_id":"work","timeout_seconds":601}""", "from 1 to 600"), ("connect", """{"profile_id":"work","wait":"no"}""", "true or false"),
            ("disconnect", """{"profile_id":"--all"}""", "profile_id must be")
        })
            That(client.Fails(name, arguments, "invalid_argument").Contains(words), $"{name} {arguments}");
        Same(0, ShellConnectChecks.Connects(world), "connects");
        client.Fails("get_status", """{"profile_id":"nobody"}""", "profile_not_found");
        client.Fails("connect", """{"profile_id":"nobody"}""", "profile_not_found");
        client.Fails("route_for", """{"target":"no name"}""", "invalid_argument");
        // Some clients send all that there are.
        client.Tool("get_status", """{"profile_id":null}""");
        client.Tool("get_logs", """{"profile_id":"work","lines":5.0,"source":null}""");
    }

    private static void Reads()
    {
        var (world, work) = Ready(reconnects: true);
        AccountChecks.Add(world, userName: "person");
        world.Connect(work);
        world.Pass(2);
        var client = new Client(world, allowConnect: false);
        var list = client.Tool("list_profiles")["profiles"]!.AsArray();
        That(list.Count == 2 && (string?)list[0]!["id"] == "work" && (string?)list[0]!["state"] == "connected" && (bool?)list[0]!["auto_reconnect"] == true, $"list: {list}");
        // An account's user name is of no use here.
        That((string?)list[1]!["type"] == "code" && (string?)list[1]!["username"] == "" && (string?)list[1]!["state"] == "disconnected", $"the account: {list[1]}");
        var status = client.Tool("get_status");
        That((bool?)status["helper"]!["responding"] == true && (string?)status["profiles"]![0]!["ip"] == "10.8.0.6" && !status.ToJsonString().Contains("person"), $"status: {status}");
        var log = client.Tool("get_logs", """{"profile_id":"work","lines":2}""");
        That(log["lines"]!.AsArray().Count == 2 && (string?)log["events"]![1]!["event"] == "connected" && (bool?)log["truncated"] == true && (string?)log["source"] == "activity", $"log: {log}");
        That((string?)client.Tool("route_for", """{"target":"192.0.2.1"}""")["target"] == "192.0.2.1", "route");
        var seen = client.Tool("diagnose");
        That((string?)seen["version"] == "1.9.2" && seen["profiles"]!.AsArray().Count == 2 && seen["clock"] == null, $"diagnose: {seen}");
        // A profile that comes later is there without a new server.
        world.Add("Later");
        Same(3, client.Tool("list_profiles")["profiles"]!.AsArray().Count, "profiles");
        // What stays after it: nothing.
        client.Shell.Give(null);
        Same(0, client.Shell.Exit, "exit");
    }

    private static void WithoutService()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        foreach (var (state, code) in new[] { (ServiceState.NotRunning, "helper_unavailable"), (ServiceState.NoAccess, "helper_unavailable"), (ServiceState.NotInstalled, "helper_not_installed") })
        {
            world.Service.Fail(state);
            var row = client.Tool("list_profiles")["profiles"]![0]!;
            That((string?)row["id"] == "work" && row["state"] == null, $"{state}: {row}");
            client.Fails("get_status", "{}", code);
            client.Fails("connect", Work, code);
            client.Fails("disconnect", Work, code);
            var helper = client.Tool("diagnose")["helper"]!;
            That((bool?)helper["responding"] == false && helper["error"] != null, $"{state}: {helper}");
        }
        var bare = new Client(world, shell: new Shell(world) { HasLibrary = false });
        bare.Fails("list_profiles", "{}", "file_error");
    }

    // MARK: connect and disconnect

    private static void Connects()
    {
        var (world, _) = Ready(isOpen: false);
        var client = new Client(world);
        var up = client.Tool("connect", Work);
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        That((string?)up["state"] == "connected" && (string?)up["ip"] == "10.8.0.6" && (string?)up["not_set"]![0] == "10.30.0.0/16: conflicts with “Ethernet”", $"connect: {up}");
        Same(1, client.Shell.Opened, "the app is opened");
        Same("connected", (string?)client.Tool("connect", Work)["state"], "a second time");
        Same(1, ShellConnectChecks.Connects(world), "connects");
        var down = client.Tool("disconnect", Work);
        That((string?)down["state"] == "disconnected" && world.Service.Sessions.Count == 0, $"disconnect: {down}");
        Same("disconnected", (string?)client.Tool("disconnect", Work)["state"], "nothing to disconnect");
        ProfileChecks.NotOnDisk(world, Password, Secret, Code(Start));

        var quiet = new Client(world, shell: new Shell(world) { Variables = new() { ["PASSTUNNEL_NO_APP"] = "1" } });
        world.Pass(60);
        quiet.BeginTool("connect", Work);
        world.Pass(1);
        Client.Value(quiet.One(), "connect");
        Same(0, quiet.Shell.Opened, "the app stays closed");
    }

    private static void CannotConnect()
    {
        var (world, _) = Ready();
        AccountChecks.Add(world);
        var client = new Client(world);
        That(client.Fails("connect", """{"profile_id":"mail"}""", "invalid_argument").Contains("no VPN"), "an account");
        world.Service.Connect = _ =>
        {
            world.Service.End("work", null, "sign_in_refused", wasUp: false);
            return Task.FromResult(new Reply("sign_in_refused", "wrong", SignInSent: true));
        };
        client.BeginTool("connect", Work);
        var error = JsonNode.Parse((string)client.One()["result"]!["content"]![0]!["text"]!)!["error"]!;
        That((string?)error["code"] == "credentials_rejected" && (string?)error["failure"]!["kind"] == "auth_rejected" && (bool?)error["failure"]!["code_sent"] == true, $"refused: {error}");
        Same(1, ShellConnectChecks.Connects(world), "never a second time");

        (world, _) = Ready(secret: null);
        client = new Client(world);
        ShellProfileChecks.Store(world);
        Shell.Start(world, "set", "work", "password_mode=ask").Ends(0);
        client.Fails("connect", Work, "input_required");
        Same(0, ShellConnectChecks.Connects(world), "nothing was sent");
    }

    private static void Beside()
    {
        var (world, _) = Ready();
        var reply = Slow(world);
        var client = new Client(world);
        var id = client.BeginTool("connect", Work);
        Same(0, client.Heard().Count, "it waits");
        Same("connecting", client.State(), "state");
        // The same number would make two answers alike.
        client.Send($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
        Same(-32600, (int?)client.One()["error"]!["code"], "an id that is in use");
        ComesUp(world, reply);
        var answer = client.One();
        That((int?)answer["id"] == id && (string?)Client.Value(answer, "connect")["state"] == "connected", $"{answer}");
        client.Send($$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""");
        That(client.One()["result"] != null, "the id is free again");

        // One that waits for a code is known to nobody but this server, and ends all the same.
        client.Tool("disconnect", Work);
        id = client.BeginTool("connect", Work);
        That(client.Heard().Count == 0 && client.State() == "connecting" && ShellConnectChecks.Connects(world) == 1, "it does not wait for a code");
        var ending = client.BeginTool("disconnect", Work);
        var both = client.Heard().ToDictionary(one => (int)one["id"]!);
        That(Client.Failure(both[id], "cancelled", "connect").Contains("was not sent"), "what became of the sign-in");
        Same("disconnected", (string?)Client.Value(both[ending], "disconnect")["state"], "state");
        world.Pass(60);
        Same((1, "disconnected"), (ShellConnectChecks.Connects(world), client.State()), "it begins afterwards");
    }

    private static void WithoutWait()
    {
        const string arguments = """{"profile_id":"work","wait":false}""";
        var (world, _) = Ready();
        var reply = Slow(world);
        var client = new Client(world);
        client.BeginTool("connect", arguments);
        Same(0, client.Heard().Count, "it waits a moment");
        world.Pass(1);
        Same("connecting", (string?)Client.Value(client.One(), "connect")["state"], "state");
        ComesUp(world, reply);
        Same("connected", client.State(), "it goes on");
        Same("disconnected", (string?)client.Tool("disconnect", arguments)["state"], "an end that comes at once");

        // What fails at once is said at once.
        client.Fails("connect", """{"profile_id":"nobody","wait":false}""", "profile_not_found");
        // And what fails later stays to be asked for, also when the service knows nothing of it: here somebody deletes the user name meanwhile.
        client.BeginTool("connect", arguments);
        world.Pass(2);
        Same("connecting", (string?)Client.Value(client.One(), "connect")["state"], "it waits for a code");
        Shell.Start(world, "set", "work", "username=bob").Ends(0);
        world.Pass(60);
        var status = client.Tool("get_status", Work)["profiles"]![0]!;
        That((string?)status["state"] == "disconnected" && ((string?)status["error"])?.Contains("changed meanwhile") == true, $"{status}");
        // The next one begins anew.
        world.Service.Reset();
        client.Tool("connect", Work);
        That(client.Tool("get_status", Work)["profiles"]![0]!["error"] == null, "an old failure");
    }

    private static void Cancelled()
    {
        var (world, _) = Ready();
        Slow(world);
        var client = new Client(world);
        var id = client.BeginTool("connect", Work);
        client.Send($$$"""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":{{{id}}}}}""");
        world.Pass(3);
        Same(0, client.Heard().Count, "answers");
        Same((0, "disconnected"), (world.Service.Sessions.Count, client.State()), "what is left");

        // Also without `wait`, as long as it is not answered.
        world.Pass(60);
        Slow(world);
        id = client.BeginTool("connect", """{"profile_id":"work","wait":false}""");
        client.Send($$$"""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":{{{id}}}}}""");
        world.Pass(3);
        Same((0, 0, "disconnected"), (client.Heard().Count, world.Service.Sessions.Count, client.State()), "what is left of the second");

        // One that was answered goes on.
        world.Pass(60);
        Slow(world);
        id = client.BeginTool("connect", """{"profile_id":"work","wait":false}""");
        world.Pass(1);
        client.Send($$$"""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":{{{id}}}}}""");
        client.Heard();
        Same("connecting", client.State(), "it goes on");
    }

    private static void Finishes()
    {
        var (world, _) = Ready();
        var reply = Slow(world);
        var client = new Client(world);
        client.BeginTool("connect", Work);
        client.Shell.Give(null);
        That(!client.Shell.IsOver, "it leaves a connect alone");
        ComesUp(world, reply);
        Same("connected", (string?)Client.Value(client.One(), "connect")["state"], "state");
        Same(0, client.Shell.Exit, "exit");
        Same(1, world.Service.Sessions.Count, "the connection stays");

        // All at once, and the last line without an end.
        var shell = new Shell(world) { ShowsOutput = false }.Run("mcp");
        shell.Give("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\"}}"u8.ToArray());
        shell.Give(null);
        world.Pass(1);
        That(shell.Exit == 0 && shell.Raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 2, $"{shell.Raw}");
    }

    private static void Interrupted()
    {
        var (world, _) = Ready();
        Slow(world);
        var client = new Client(world);
        client.BeginTool("connect", Work);
        client.Shell.Cancel();
        world.Pass(3);
        Same(CommandProblem.Interrupted, client.Shell.Exit, "exit");
        Client.Failure(client.One(), "cancelled", "connect");
        Same(0, world.Service.Sessions.Count, "what is left");
    }

    private static void LeavesForUpdate()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        world.Pass(30);
        That(!client.Shell.IsOver, "it ends by itself");
        client.Shell.UpdateWaits = true;
        world.Pass(5);
        Same(0, client.Shell.Exit, "exit");
        That(client.Shell.Errors.Contains("being updated"), "it does not say why");

        // One that is waiting for a code would keep the update for longer.
        Slow(world);
        client = new Client(world);
        client.BeginTool("connect", Work);
        client.Shell.UpdateWaits = true;
        world.Pass(8);
        Same(0, client.Shell.Exit, "exit");
        Client.Failure(client.One(), "cancelled", "connect");
        // Started while it goes on.
        var late = new Shell(world) { UpdateRuns = true }.Run("mcp");
        That(late.Exit == 0 && late.Errors.Contains("being updated") && late.Raw == "", $"{late.Exit} {late.Errors}");
    }

    private static void Rejects(World world) => world.Service.Connect = _ =>
    {
        world.Service.End("work", null, "sign_in_refused", wasUp: false);
        return Task.FromResult(new Reply("sign_in_refused", "wrong", SignInSent: true));
    };

    /// The real service goes on saying how the last one ended.
    private static void Ended(World world) => world.Service.End("work", Reasons.Requested);

    private static void Joins()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        client.Tool("connect", Work);
        client.Tool("disconnect", Work);
        Ended(world);
        // The code was used, so both would wait for the next one.
        Rejects(world);
        client.BeginTool("connect", Work);
        client.BeginTool("connect", Work);
        Same("connecting", (string?)client.Tool("connect", """{"profile_id":"work","wait":false}""")["state"], "without wait");
        client.BeginTool("connect", """{"profile_id":"work","timeout_seconds":1}""");
        world.Pass(1);
        That(Client.Failure(client.One(), "timeout", "a short one").Contains("goes on"), "what becomes of the first");
        world.Pass(120);
        var answers = client.Heard();
        Same(2, answers.Count, "answers");
        foreach (var answer in answers) Client.Failure(answer, "credentials_rejected", "connect");
        Same(2, ShellConnectChecks.Connects(world), "sign-ins, with the first one of all");
    }

    private static void InTurn()
    {
        var (world, _) = Ready();
        Slow(world);
        var client = new Client(world);
        var first = client.BeginTool("connect", Work);
        // All before the service has said anything about the end.
        var end = new TaskCompletionSource<Reply>();
        var usual = world.Service.Disconnect;
        world.Service.Disconnect = () => { world.Service.Reset(); return end.Task; };
        var ending = client.BeginTool("disconnect", Work);
        var second = client.BeginTool("connect", Work);
        Same(0, client.Heard().Count, "answers");
        world.Service.End("work", Reasons.Requested, wasUp: false);
        end.SetResult(new("disconnected"));
        world.Pass(90);
        var answers = client.Heard().ToDictionary(one => (int)one["id"]!);
        Client.Failure(answers[first], "cancelled", "the first");
        Same("disconnected", (string?)Client.Value(answers[ending], "disconnect")["state"], "the end");
        Same("connected", (string?)Client.Value(answers[second], "connect")["state"], "the second");
        Same((1, "connected"), (world.Service.Sessions.Count, client.State()), "what is there");
    }

    private static void LetsGo()
    {
        var (world, _) = Ready(isOpen: false);
        var client = new Client(world);
        client.Tool("connect", Work);
        var asked = world.Service.All.Count;
        world.Pass(60);
        Same(asked, world.Service.All.Count, "requests while nobody asks");
        // Its end is for the app to see and to write down.
        var events = client.Tool("get_logs", Work)["events"]!.AsArray().Count;
        world.Service.End("work");
        world.Pass(60);
        Same(events, client.Tool("get_logs", Work)["events"]!.AsArray().Count, "events");
    }

    private static void Forgets()
    {
        var (world, _) = Ready();
        var client = new Client(world);
        Rejects(world);
        client.BeginTool("connect", """{"profile_id":"work","wait":false}""");
        world.Pass(1);
        client.Heard();
        That(client.Tool("get_status", Work)["profiles"]![0]!["failure"] != null, "it is there at first");
        world.Service.Reset();
        world.Pass(60);
        Shell.Start(world, "connect", "work").Ends(0);
        world.Pass(60);
        Shell.Start(world, "disconnect", "work").Ends(0);
        Ended(world);
        var status = client.Tool("get_status", Work)["profiles"]![0]!;
        That((string?)status["state"] == "disconnected" && status["error"] == null && status["failure"] == null, $"{status}");
    }

    private static void AsksLittle()
    {
        // The app would ask too.
        var (world, _) = Ready(isOpen: false);
        var client = new Client(world);
        var (open, most) = (0, 0);
        world.Service.AnswersStatus = async () =>
        {
            most = Math.Max(most, ++open);
            await Task.Delay(TimeSpan.FromSeconds(1), world.Time);
            open--;
            return new("not_connected");
        };
        for (var i = 0; i < 12; i++) client.BeginTool("get_status");
        // One of them does not want to know any more.
        client.Send("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":2}}""");
        // An answer of the service comes on another thread.
        for (var i = 0; i < 9; i++)
        {
            world.Pass(1);
            Thread.Sleep(20);
        }
        world.Pass(0);
        Same((11, 2, 0), (client.Heard().Count, most, open), "answers, questions at once and what is left");
    }

    private static void RedactsNotSet()
    {
        var (world, _) = Ready();
        world.Service.Connect = _ => Task.FromResult(FakeService.Connected with { LeftOut = [$"ifconfig-ipv6 {Password}: no IPv6"] });
        // Somebody else has begun it, and only that one knows what it has sent.
        world.Service.Put(new("connecting", ProfileId: "work"));
        var client = new Client(world);
        client.BeginTool("connect", Work);
        world.Service.Put(FakeService.Connected with { ProfileId = "work", LeftOut = [$"ifconfig-ipv6 {Password}: no IPv6"] });
        world.Pass(4);
        var up = Client.Value(client.One(), "connect");
        That(((string?)up["not_set"]![0])?.Contains("no IPv6") == true, $"{up}");
    }

    /// A pipe that is full. Real time.
    private sealed class Full : Stream
    {
        public ManualResetEventSlim Reads { get; } = new();
        public List<byte> Got { get; } = [];
        public override void Write(byte[] part, int start, int length) { Reads.Wait(); Got.AddRange(part.AsSpan(start, length)); }
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] part, int start, int length) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static void NobodyReads()
    {
        var pipe = new Full();
        var lines = new LinesBehind(pipe, mayLeaveOut: false, most: 100);
        lines.Add("first");
        lines.Add(new('x', 200));
        That(!lines.IsGone, "it gives up at once");
        lines.Add("left out");
        That(lines.IsGone, "it keeps everything");
        var written = lines.End();
        That(!written.IsCompleted, "it is written");
        pipe.Reads.Set();
        That(written.Wait(TimeSpan.FromSeconds(20)), "it does not end");
        Same("first\n" + new string('x', 200) + "\n", Encoding.UTF8.GetString(pipe.Got.ToArray()), "what is read");
        var errors = new Full();
        var notes = new LinesBehind(errors, mayLeaveOut: true, most: 1);
        foreach (var note in new[] { "one", "two", "three" }) notes.Add(note);
        That(!notes.IsGone, "for what may be left out");
        errors.Reads.Set();
    }

    private static void InHelp()
    {
        var world = new World();
        That(Shell.Start(world, "help", "mcp").Ends(0).StartsWith("Usage: passtunnel mcp [--allow-connect]"), "help");
        That(Shell.Start(world, "help").Ends(0).Contains("passtunnel mcp"), "all of them");
        That(Shell.Start(world, "completion", "powershell").Ends(0).Contains("'mcp' = @('--allow-connect'"), "completion");
        foreach (var words in new[] { "mcp --json", "mcp work", "mcp --allow" }) Same(2, Shell.Start(world, words.Split(' ')).Exit, words);
    }
}
