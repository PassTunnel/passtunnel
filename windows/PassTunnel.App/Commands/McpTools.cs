using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PassTunnel.App.Live;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// What an assistant can ask and do with `passtunnel mcp`. Names and arguments are the Mac's (`MCPTools.swift`), and each tool is the command of the same
/// name: it holds what docs/WINDOWS_APP.md says of that one. There is none that gives out a code or a secret, and none that changes a profile.
/// <param name="noApp">Leaves the app closed after a connect.</param>
/// <param name="noAuthPrompt">Never asks with Windows Hello. Otherwise it does, although nobody can type here: that question is on the desktop.</param>
/// <param name="stop">The server ends.</param>
internal sealed partial class McpTools(Around around, bool allowConnect, bool noApp, bool noAuthPrompt, Action<string> log, CancellationToken stop)
{
    /// Letters as they are, because the reader pays for each. The names of the fields are in order already.
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private const int DefaultTimeout = 60, LongestTimeout = 600, DefaultLines = 50, MostLines = 500, LongestTarget = 253;

    /// Without `wait`: long enough to hear of what fails at once.
    private static readonly TimeSpan aMoment = TimeSpan.FromSeconds(1);

    private readonly Around from = around with { Service = new FewQuestions(around.Service) };

    /// A connect of this server that is not over. One that waits for a code is known to nobody else.
    private sealed class Own(string id, CancellationTokenSource cancel)
    {
        public string Id => id;
        public CancellationTokenSource Cancel => cancel;
        public bool IsEnding => cancel.IsCancellationRequested;
        public Task<JsonNode> Running { get; set; } = null!;

        /// When it is no longer in the list.
        public Task Over { get; set; } = null!;
    }

    private readonly List<Own> connecting = [];

    /// The disconnects that are not over.
    private readonly List<(string Id, Task Over)> ending = [];

    /// What else goes on without anybody who waits for it.
    private readonly List<Task> beside = [];

    /// Why the last connect without `wait` came to nothing, and when, for profiles that nothing was tried with since.
    private readonly Dictionary<string, (JsonObject Error, DateTimeOffset At)> failures = [];

    /// A tool that does not do what it was asked for.
    private sealed class Refused(JsonObject error) : Exception
    {
        public JsonObject Error => error;
    }

    private static Refused Wrong(string message) => new(new() { ["code"] = "invalid_argument", ["message"] = message });

    private static Refused Cancelled() => new(new() { ["code"] = "cancelled", ["message"] = "Cancelled." });
    private static Refused NotInTime(string message) => new(new() { ["code"] = "timeout", ["message"] = message });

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
                return await Connect(profileId, waits, limit, cancel);
            case "disconnect":
                (profileId, waits, limit) = given.Change();
                log($"disconnect {profileId}");
                return await Disconnect(profileId, waits, limit, cancel);
            default:
                throw Wrong($"Unknown tool: {name}");
        }
    }

    /// One command, as another program would run it with `--json --no-input`.
    private async Task<JsonNode> Ask(Invocation asked, CancellationToken cancel)
    {
        var said = new Captured();
        await UntilOver.Run(() => Runner.Run(asked with { Json = true, NoInput = true, NoApp = noApp, NoAuthPrompt = noAuthPrompt }, @from with { Terminal = said, Cancel = cancel }));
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
        if ((string?)status["state"] != "disconnected")
        {
            failures.Remove(id);
            return status;
        }
        // The app or a terminal has tried it since.
        if (failures.TryGetValue(id, out var own) && status["last_end"]?["at"] is { } at
            && DateTimeOffset.Parse((string)at!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) > own.At) failures.Remove(id);
        if (connecting.Any(one => one.Id == id && !one.IsEnding))
        {
            status["state"] = "connecting";
            status.Remove("error");
            status.Remove("failure");
        }
        else if (failures.TryGetValue(id, out var last))
        {
            status["error"] = last.Error["message"]!.DeepClone();
            status.Remove("failure");
            if (last.Error["failure"] is { } failure) status["failure"] = failure.DeepClone();
        }
        return status;
    }

    // MARK: connect and disconnect

    private async Task<JsonObject> Connect(string id, bool waits, int limit, CancellationToken cancel)
    {
        // A second one of the same profile would send another sign-in when the first is rejected.
        if (connecting.Find(one => one.Id == id && !one.IsEnding) is { } there)
        {
            if (!waits) return await Status(id, cancel);
            await Within(there.Over, limit, cancel, $"“{id}” did not connect within {limit} seconds. The attempt that was already under way goes on.");
            return Alone((await there.Running).AsObject());
        }
        // One that comes after a disconnect begins after it, and is not what that ends.
        Task[] before = [.. connecting.Where(one => one.Id == id).Select(one => one.Over), .. ending.Where(one => one.Id == id).Select(one => one.Over)];
        failures.Remove(id);
        var source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // Without `wait` it goes on when the request is over, but not if that is taken back before its answer.
        var taken = cancel.Register(source.Cancel);
        var own = new Own(id, source);
        own.Running = Begin();
        connecting.Add(own);
        own.Over = Over();
        if (!waits)
        {
            Keep(own.Over);
            await Task.WhenAny(own.Over, Task.Delay(aMoment, from.Time, cancel));
            taken.Dispose();
            if (!own.Over.IsCompleted) return await Status(id, cancel);
        }
        await own.Over;
        return Alone((await own.Running).AsObject());

        async Task<JsonNode> Begin()
        {
            if (before.Length > 0) await Within(Task.WhenAll(before), limit, source.Token, $"“{id}” did not connect within {limit} seconds, because its last connection did not end. Your sign-in was not sent.");
            return await Ask(new("connect") { Id = id, Timeout = limit }, source.Token);
        }

        async Task Over()
        {
            try { await own.Running; }
            catch (Refused e) when (!waits) { failures[id] = (e.Error, from.Time.GetUtcNow()); }
            catch (Exception) { }
            connecting.Remove(own);
            taken.Dispose();
            source.Dispose();
        }
    }

    private async Task<JsonObject> Disconnect(string id, bool waits, int limit, CancellationToken cancel)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var taken = cancel.Register(source.Cancel);
        var running = End();
        var over = Quiet(running);
        ending.Add((id, over));
        var gone = Over();
        if (!waits)
        {
            Keep(gone);
            await Task.WhenAny(gone, Task.Delay(aMoment, from.Time, cancel));
            taken.Dispose();
            if (!gone.IsCompleted) return await Status(id, cancel);
        }
        await gone;
        return await running;

        async Task<JsonObject> End()
        {
            var late = $"“{id}” did not disconnect within {limit} seconds.";
            var start = from.Time.GetTimestamp();
            // Its own first, as with Ctrl-C: one that waits for a code would begin afterwards.
            var own = connecting.Where(one => one.Id == id).ToList();
            foreach (var one in own) one.Cancel.Cancel();
            if (own.Count > 0) await Within(Task.WhenAll(own.Select(one => one.Over)), limit, source.Token, late);
            // Nobody has to hear of a failure that he has asked for.
            failures.Remove(id);
            var left = limit - (int)from.Time.GetElapsedTime(start).TotalSeconds;
            return left < 1 ? throw NotInTime(late) : Alone((await Ask(new("disconnect") { Id = id, Timeout = left }, source.Token)).AsObject());
        }

        async Task Over()
        {
            await over;
            ending.Remove((id, over));
            taken.Dispose();
            source.Dispose();
        }
    }

    /// Ends only the wait, and not what is waited for.
    private async Task Within(Task work, int limit, CancellationToken cancel, string late)
    {
        try { await work.WaitAsync(TimeSpan.FromSeconds(limit), from.Time, cancel); }
        catch (TimeoutException) { throw NotInTime(late); }
        catch (OperationCanceledException) { throw Cancelled(); }
    }

    private async void Keep(Task task)
    {
        beside.Add(task);
        await Quiet(task);
        beside.Remove(task);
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

    /// The service hangs up on a user who has more than a few requests open. A client can ask for many things at once, and a connect must not be the one that is
    /// refused.
    private sealed class FewQuestions(IService service) : IService
    {
        private const int Most = 2;
        private readonly Queue<TaskCompletionSource> waiting = [];
        private int open;

        // Not of the one command that asks, which can be over before its answer comes.
        private readonly SynchronizationContext? thread = SynchronizationContext.Current;

        public Task<Reply> Send(Request request, Func<bool>? isUnwanted = null)
        {
            if (request.Op != "status") return service.Send(request, isUnwanted);
            var before = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(thread);
            try { return Ask(); }
            finally { SynchronizationContext.SetSynchronizationContext(before); }

            async Task<Reply> Ask()
            {
                if (open < Most) open++;
                else
                {
                    var turn = new TaskCompletionSource();
                    waiting.Enqueue(turn);
                    await turn.Task;
                }
                try { return await service.Send(request, isUnwanted); }
                finally
                {
                    // Whoever is next has this place.
                    if (waiting.TryDequeue(out var next)) next.SetResult();
                    else open--;
                }
            }
        }
    }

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
        public (ILines Output, ILines Errors) Behind() => throw new NotSupportedException();
    }
}
