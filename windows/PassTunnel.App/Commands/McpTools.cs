using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PassTunnel.App.Commands;

/// What an assistant can ask and do with `passtunnel mcp`. Names and arguments are the Mac's (`MCPTools.swift`), and each tool is the command of the same
/// name: it holds what docs/WINDOWS_APP.md says of that one. There is none that gives out a code or a secret, and none that changes a profile.
/// <param name="noApp">Leaves the app closed after a connect.</param>
/// <param name="stop">The server ends.</param>
internal sealed partial class McpTools(Around from, bool allowConnect, bool noApp, Action<string> log, CancellationToken stop)
{
    /// Letters as they are, because the reader pays for each. The names of the fields are in order already.
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private const int DefaultTimeout = 60, LongestTimeout = 600, DefaultLines = 50, MostLines = 500, LongestTarget = 253;

    /// Without `wait`: long enough to hear of what fails at once.
    private static readonly TimeSpan aMoment = TimeSpan.FromSeconds(1);

    /// The connects of this server that are not over. A connect that waits for a code is known to nobody else.
    private readonly List<(string Id, CancellationTokenSource Cancel, Task Running)> connecting = [];

    /// What else goes on without anybody who waits for it.
    private readonly List<Task> beside = [];

    /// Why the last connect without `wait` came to nothing, for profiles that nothing was tried with since.
    private readonly Dictionary<string, JsonObject> failures = [];

    /// A tool that does not do what it was asked for.
    private sealed class Refused(JsonObject error) : Exception
    {
        public JsonObject Error => error;
    }

    private static Refused Wrong(string message) => new(new() { ["code"] = "invalid_argument", ["message"] = message });

    // MARK: calls

    public bool Has(string name) => Offered.Any(tool => (string?)tool["name"] == name);

    /// <returns>The result, or an object with `error` as with `--json`.</returns>
    public async Task<(JsonObject, bool IsError)> Call(string name, JsonElement? arguments, CancellationToken cancel)
    {
        try { return (await Run(name, new(arguments, name), cancel), false); }
        catch (Refused e)
        {
            log($"{name}: {e.Error["code"]}");
            return (new() { ["error"] = e.Error.DeepClone() }, true);
        }
    }

    private async Task<JsonObject> Run(string name, Arguments given, CancellationToken cancel)
    {
        switch (name)
        {
            case "list_profiles":
                given.End();
                var list = (await Ask(new("list"), cancel)).AsArray();
                // Without the service there is still a list. `get_status` says what is wrong with it.
                Dictionary<string, JsonNode?> states = [];
                try { states = (await Statuses(cancel)).ToDictionary(status => (string)status["id"]!, status => status["state"]); }
                catch (Refused) { }
                foreach (var profile in list.OfType<JsonObject>())
                {
                    if (states.GetValueOrDefault((string)profile["id"]!) is { } state) profile["state"] = state.DeepClone();
                    if ((string?)profile["type"] == "code") profile["username"] = "";
                }
                return new() { ["profiles"] = Alone(list) };
            case "get_status":
                var only = given.Id(isNeeded: false);
                given.End();
                JsonObject[] profiles = only == null ? await Statuses(cancel) : [await Status(only, cancel)];
                // It has just answered.
                return new() { ["helper"] = new JsonObject { ["responding"] = true, ["state"] = "enabled" }, ["profiles"] = new JsonArray(profiles) };
            case "get_logs":
                var (logged, lines) = (given.Id()!, given.Number("lines", MostLines) ?? DefaultLines);
                _ = given.Choice("source", "activity");
                given.End();
                return (await Ask(new("log") { Id = logged, Lines = lines }, cancel)).AsObject();
            case "route_for":
                var target = given.Target();
                given.End();
                return (await Ask(new("route") { Target = target }, cancel)).AsObject();
            case "diagnose":
                var checksClock = given.Flag("check_clock") ?? false;
                given.End();
                return (await Ask(new("diagnose") { CheckClock = checksClock }, cancel)).AsObject();
            case "connect":
                var (profileId, waits, limit) = given.Change();
                log($"connect {profileId}");
                failures.Remove(profileId);
                return await Connect(profileId, waits, limit, cancel);
            case "disconnect":
                (profileId, waits, limit) = given.Change();
                log($"disconnect {profileId}");
                failures.Remove(profileId);
                return await Disconnect(profileId, waits, limit, cancel);
            default:
                throw Wrong($"Unknown tool: {name}");
        }
    }

    /// One command, as another program would run it with `--json --no-input`.
    private async Task<JsonNode> Ask(Invocation asked, CancellationToken cancel)
    {
        var said = new Captured();
        await Runner.Run(asked with { Json = true, NoInput = true, NoApp = noApp }, @from with { Terminal = said, Cancel = cancel });
        var answer = JsonNode.Parse(said.Text)!;
        // The `error` of a profile's status is a text.
        return answer is JsonObject { Count: 1 } whole && whole["error"] is JsonObject error ? throw new Refused(Alone(error)) : answer;
    }

    private static T Alone<T>(T node) where T : JsonNode => (T)node.DeepClone();

    private async Task<JsonObject[]> Statuses(CancellationToken cancel) =>
        [.. (await Ask(new("status"), cancel)).AsArray().Select(status => WithOwn(Alone(status!.AsObject())))];

    private async Task<JsonObject> Status(string id, CancellationToken cancel) => WithOwn((await Ask(new("status") { Id = id }, cancel)).AsObject());

    /// What only this server knows of a profile that the service has no connection of.
    private JsonObject WithOwn(JsonObject status)
    {
        var id = (string)status["id"]!;
        if ((string?)status["state"] != "disconnected") return status;
        if (connecting.Any(one => one.Id == id))
        {
            status["state"] = "connecting";
            status.Remove("error");
            status.Remove("failure");
        }
        else if (failures.TryGetValue(id, out var error))
        {
            status["error"] = error["message"]!.DeepClone();
            if (error["failure"] is { } failure) status["failure"] = failure.DeepClone();
        }
        return status;
    }

    // MARK: connect and disconnect

    private async Task<JsonObject> Connect(string id, bool waits, int limit, CancellationToken cancel)
    {
        // Without `wait` it goes on when the request is over.
        var own = CancellationTokenSource.CreateLinkedTokenSource(waits ? cancel : stop);
        var running = Ask(new("connect") { Id = id, Timeout = limit }, own.Token);
        (string, CancellationTokenSource, Task) entry = (id, own, running);
        connecting.Add(entry);
        var over = Over();
        if (!waits)
        {
            beside.Add(over);
            await Task.WhenAny(over, Task.Delay(aMoment, from.Time, cancel));
            if (!over.IsCompleted) return await Status(id, cancel);
        }
        await over;
        return Alone((await running).AsObject());

        async Task Over()
        {
            try { await running; }
            catch (Refused e) when (!waits) { failures[id] = e.Error; }
            catch (Exception) { }
            connecting.Remove(entry);
            own.Dispose();
        }
    }

    private async Task<JsonObject> Disconnect(string id, bool waits, int limit, CancellationToken cancel)
    {
        var ending = End(waits ? cancel : stop);
        if (!waits)
        {
            beside.Add(Quiet(ending));
            await Task.WhenAny(ending, Task.Delay(aMoment, from.Time, cancel));
            if (!ending.IsCompleted) return await Status(id, cancel);
        }
        return await ending;

        async Task<JsonObject> End(CancellationToken cancel)
        {
            // Its own first, as with Ctrl-C: one that waits for a code would begin afterwards.
            var own = connecting.Where(one => one.Id == id).ToList();
            foreach (var one in own) one.Cancel.Cancel();
            foreach (var one in own) await Quiet(one.Running);
            // Nobody has to hear of a failure that he has asked for.
            failures.Remove(id);
            return Alone((await Ask(new("disconnect") { Id = id, Timeout = limit }, cancel)).AsObject());
        }
    }

    private static async Task Quiet(Task task)
    {
        try { await task; }
        catch (Exception) { }
    }

    /// Waits for what goes on without anybody.
    public async Task Drain()
    {
        foreach (var task in beside.ToList()) await Quiet(task);
    }

    // MARK: arguments

    /// Each has to be known and of the right kind. A null counts as left out, because some clients send all that there are.
    private sealed class Arguments(JsonElement? given, string tool)
    {
        private readonly Dictionary<string, JsonElement> left =
            given is { } fields ? fields.EnumerateObject().Where(field => field.Value.ValueKind != JsonValueKind.Null).GroupBy(field => field.Name).ToDictionary(same => same.Key, same => same.Last().Value) : [];

        private JsonElement? Take(string name) => left.Remove(name, out var value) ? value : null;

        public string? Id(bool isNeeded = true) => Take("profile_id") switch
        {
            null => isNeeded ? throw Wrong("Missing argument profile_id.") : null,
            { ValueKind: JsonValueKind.String } text when text.GetString() is { Length: <= 64 } id && ProfileId().IsMatch(id) => id,
            _ => throw Wrong("profile_id must be a profile id from list_profiles (lowercase letters, digits and dashes).")
        };

        public string Target() => Take("target") is { ValueKind: JsonValueKind.String } text && text.GetString() is { Length: > 0 and <= LongestTarget } target
            ? target : throw Wrong($"target must be a string of 1 to {LongestTarget} characters.");

        public bool? Flag(string name) => Take(name) switch
        {
            null => null, { ValueKind: JsonValueKind.True } => true, { ValueKind: JsonValueKind.False } => false, _ => throw Wrong($"{name} must be true or false.")
        };

        /// From 1. "5.0" is a whole number too.
        public int? Number(string name, int largest) => Take(name) switch
        {
            null => null,
            { ValueKind: JsonValueKind.Number } number when number.TryGetDouble(out var value) && double.IsInteger(value) && value >= 1 && value <= largest => (int)value,
            _ => throw Wrong(string.Create(CultureInfo.InvariantCulture, $"{name} must be an integer from 1 to {largest}."))
        };

        public string? Choice(string name, params string[] all) => Take(name) switch
        {
            null => null,
            { ValueKind: JsonValueKind.String } text when all.Contains(text.GetString()) => text.GetString(),
            _ => throw Wrong($"{name} must be one of: {string.Join(", ", all)}.")
        };

        /// Those of `connect` and `disconnect`.
        public (string Id, bool Waits, int Limit) Change()
        {
            var change = (Id()!, Flag("wait") ?? true, Number("timeout_seconds", LongestTimeout) ?? DefaultTimeout);
            End();
            return change;
        }

        public void End()
        {
            if (left.Keys.Order(StringComparer.Ordinal).FirstOrDefault() is { } unknown) throw Wrong($"Unknown argument {unknown} for {tool}.");
        }
    }

    [GeneratedRegex(@"\A[a-z0-9]+(-[a-z0-9]+)*\z")] private static partial Regex ProfileId();

    /// Nobody sits at it, and only the result counts: what is said on the way can have the words of a server.
    private sealed class Captured : ITerminal
    {
        private readonly StringWriter output = new();
        public string Text => output.ToString();
        public TextWriter Output => output;
        public TextWriter Errors => TextWriter.Null;
        public bool ShowsOutput => false;
        public bool CanAsk => false;
        public Task<string?> Ask(string question, bool isShown) => Task.FromResult<string?>(null);
        public bool HasInput => false;
        public Task<byte[]?> ReadInput() => Task.FromResult<byte[]?>([]);
        public Task<byte[]?> ReadSome() => Task.FromResult<byte[]?>(null);
    }
}
