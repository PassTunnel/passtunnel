using System.Text.Json;
using System.Text.Json.Nodes;

namespace PassTunnel.App.Commands;

/// `passtunnel mcp`: the protocol by which an AI assistant asks PassTunnel, one JSON-RPC message on each line of the input and output. It is the Mac's
/// (`MCPServer.swift`): requests that name protocol 2026-07-28 stand alone, and a client that begins with `initialize` gets the older one that it asked for.
/// What can be asked is in `McpTools`.
internal sealed class McpServer
{
    private const string Modern = "2026-07-28";

    /// The first one is for a client that asks for one we do not have.
    private static readonly string[] legacy = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly string[] versions = [Modern, .. legacy];
    private const string VersionKey = "io.modelcontextprotocol/protocolVersion", CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities", ServerKey = "io.modelcontextprotocol/serverInfo";
    private const int ParseError = -32700, InvalidRequest = -32600, NoSuchMethod = -32601, InvalidParams = -32602, Internal = -32603, UnsupportedVersion = -32022;

    /// Longer lines are refused, and not kept.
    public const int LongestLine = 1 << 20;

    private readonly McpTools tools;
    private readonly string version;
    private readonly Action<string> send, log;
    private readonly CancellationToken stop;
    private readonly Dictionary<string, (Task Answering, CancellationTokenSource Cancel)> open = [];

    /// What `initialize` has agreed on.
    private string? session;

    private McpServer(McpTools tools, string version, Action<string> send, Action<string> log, CancellationToken stop) =>
        (this.tools, this.version, this.send, this.log, this.stop) = (tools, version, send, log, stop);

    /// Until the input ends. What was asked before that is still answered.
    /// <returns>The exit code.</returns>
    public static async Task<int> Run(Invocation asked, Around from)
    {
        var (output, errors) = from.Terminal.Behind();
        void Log(string text) => errors.Add($"passtunnel mcp: {Invocation.Shown(text)}");
        const string updating = "PassTunnel is being updated, so this server ends. Start it again afterwards.";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(from.Cancel);
        using var over = new CancellationTokenSource();
        // Some clients start it again at once, and then it would be in the way of the files (issue #462).
        if (from.UpdateRuns())
        {
            Log(updating);
            stop.Cancel();
            await Written();
            return 0;
        }
        // Before the first read: a library can look at the input while Windows loads it, and would wait there for the next message.
        try { _ = from.Library.Value; }
        // Each tool says so then.
        catch (Exception) { }
        var tools = new McpTools(from, asked.AllowConnect, asked.NoApp, asked.NoAuthPrompt, Log, stop.Token);
        var server = new McpServer(tools, from.Version, output.Add, Log, stop.Token);
        Log($"ready ({(asked.AllowConnect ? "connect and disconnect allowed" : "read-only")}), protocol {string.Join(", ", versions)}");

        var leaving = Leaving();
        var lines = new LineReader(LongestLine);
        while (!output.IsGone)
        {
            var reading = from.Terminal.ReadSome();
            await Task.WhenAny(reading, leaving);
            if (leaving.IsCompleted) break;
            var part = await reading;
            foreach (var line in part == null ? lines.Finish() : lines.Feed(part)) server.Receive(line);
            if (part == null) break;
        }
        while (server.open.Count > 0) await server.open.Values.First().Answering;
        await tools.Drain();
        await Written();
        over.Cancel();
        await leaving;
        return from.Cancel.IsCancellationRequested ? CommandProblem.Interrupted : 0;

        // For as long as somebody may still read it, but an update does not wait for that.
        async Task Written()
        {
            var written = Task.WhenAll(output.End(), errors.End());
            var stopped = new TaskCompletionSource();
            await using var _ = stop.Token.Register(() => stopped.TrySetResult());
            await Task.WhenAny(written, stopped.Task);
            if (!written.IsCompleted) await Task.WhenAny(written, Task.Delay(TimeSpan.FromSeconds(2), from.Time));
        }

        // Ctrl-C, or an update that waits for every program of this folder to end (docs/WINDOWS_INSTALLER.md). A client keeps its server for days.
        async Task Leaving()
        {
            try
            {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(from.Cancel, over.Token);
                while (!from.UpdateWaits()) await Task.Delay(TimeSpan.FromSeconds(5), from.Time, either.Token);
                Log(updating);
                stop.Cancel();
            }
            catch (OperationCanceledException) { }
        }
    }

    // MARK: input

    /// <param name="line">Null for one that was too long.</param>
    private void Receive(byte[]? line)
    {
        if (line == null)
        {
            Refuse(null, ParseError, $"Parse error: message longer than {LongestLine} bytes");
            return;
        }
        if (line.All(letter => letter is (byte)' ' or (byte)'\t')) return;
        JsonElement message;
        try
        {
            using var read = JsonDocument.Parse(line);
            message = read.RootElement.Clone();
            ReadAll(message);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            Refuse(null, ParseError, "Parse error");
            return;
        }
        if (message.ValueKind != JsonValueKind.Object)
        {
            Refuse(null, InvalidRequest, "Invalid Request: expected one JSON-RPC object");
            return;
        }
        var id = Field(message, "id");
        var key = id is { } given ? KeyOf(given) : null;
        // An answer can only name an id that is one.
        if (key == null && id != null) id = null;
        var hasBadId = key == null && Field(message, "id") != null;
        if (Text(Field(message, "jsonrpc")) != "2.0")
        {
            Refuse(id, InvalidRequest, "Invalid Request: jsonrpc must be \"2.0\"");
            return;
        }
        if (Text(Field(message, "method")) is not { } method)
        {
            // This server asks nothing, so there is nothing that an answer could belong to.
            if (Field(message, "result") != null || Field(message, "error") != null) log("ignoring a response from the client");
            else Refuse(id, InvalidRequest, "Invalid Request: missing method");
            return;
        }
        var parameters = Field(message, "params");
        if (parameters is { ValueKind: not JsonValueKind.Object })
        {
            if (Field(message, "id") != null) Refuse(id, InvalidParams, "Invalid params: params must be an object");
            return;
        }
        if (hasBadId)
        {
            Refuse(null, InvalidRequest, "Invalid Request: id must be a string or an integer");
            return;
        }
        if (id is not { } request)
        {
            Hear(method, parameters);
            return;
        }
        if (open.ContainsKey(key!))
        {
            Refuse(request, InvalidRequest, "Invalid Request: id is already in use by a request in progress");
            return;
        }
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var begun = new TaskCompletionSource();
        open[key!] = (Answering(), cancel);
        begun.SetResult();

        // A connect that waits keeps nobody from asking for the status.
        async Task Answering()
        {
            // Not before it is in the list, from which it takes itself in the end.
            await begun.Task;
            string answer;
            try { answer = await Answer(request, method, parameters, cancel.Token); }
            // The kind only, as in `Runner`.
            catch (Exception e) { answer = Error(request, Internal, $"Internal error: {e.GetType().Name}"); }
            // Whoever has cancelled a request is told nothing more about it. One that ends with the server is answered.
            if (!cancel.IsCancellationRequested || stop.IsCancellationRequested) send(answer);
            open.Remove(key!);
            cancel.Dispose();
        }
    }

    private void Hear(string method, JsonElement? parameters)
    {
        if (method == "notifications/cancelled")
        {
            if (Field(parameters, "requestId") is { } id && KeyOf(id) is { } key && open.TryGetValue(key, out var request)) request.Cancel.Cancel();
        }
        else if (method != "notifications/initialized") log($"ignoring notification {method}");
    }

    /// Every name and every text in it, so that one that is no text is found here and not later.
    /// <exception cref="InvalidOperationException"/>
    private static void ReadAll(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) _ = value.GetString();
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) ReadAll(item);
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject())
            {
                _ = field.Name;
                ReadAll(field.Value);
            }
    }

    /// Null for what is no id: only texts and whole numbers are.
    private static string? KeyOf(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => $"s:{id.GetString()}",
        JsonValueKind.Number when id.TryGetInt64(out var number) => $"n:{number}",
        JsonValueKind.Number when id.TryGetDouble(out var number) && double.IsInteger(number) => $"n:{number:R}",
        _ => null
    };

    private static JsonElement? Field(JsonElement? value, string name) =>
        value is { ValueKind: JsonValueKind.Object } fields && fields.TryGetProperty(name, out var field) ? field : null;

    private static string? Text(JsonElement? value) => value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    // MARK: requests

    private async Task<string> Answer(JsonElement id, string method, JsonElement? parameters, CancellationToken cancel)
    {
        if (method == "initialize")
        {
            if (Text(Field(parameters, "protocolVersion")) is not { } wanted)
                return Error(id, InvalidParams, "Invalid params: missing protocolVersion", new JsonObject { ["supported"] = List(versions) });
            session = legacy.Contains(wanted) ? wanted : legacy[0];
            if (Field(parameters, "clientInfo") is { } client && Text(Field(client, "name")) is { } name) log($"client {name} {Text(Field(client, "version"))}, protocol {session}");
            return Result(id, new() { ["protocolVersion"] = session, ["capabilities"] = Capabilities, ["serverInfo"] = Self, ["instructions"] = tools.Instructions }, isModern: false);
        }
        var meta = Field(parameters, "_meta");
        string spoken;
        if (Field(meta, VersionKey) is { } named)
        {
            if (Text(named) is not { } wanted) return Error(id, InvalidParams, $"Invalid params: {VersionKey} must be a string");
            if (!versions.Contains(wanted))
                return Error(id, UnsupportedVersion, "Unsupported protocol version", new JsonObject { ["supported"] = List(versions), ["requested"] = wanted });
            if (wanted == Modern && Field(meta, CapabilitiesKey) is not { ValueKind: JsonValueKind.Object }) return Error(id, InvalidParams, $"Invalid params: missing _meta {CapabilitiesKey}");
            spoken = wanted;
        }
        else if (session != null) spoken = session;
        else if (method == "ping") spoken = legacy[0];
        else return Error(id, InvalidParams, $"Invalid params: missing _meta {VersionKey} (or send initialize first)");
        var isModern = spoken == Modern;

        switch (method)
        {
            case "ping":
                return Result(id, [], isModern);
            case "server/discover":
                return Result(id, new()
                {
                    ["supportedVersions"] = List(versions), ["capabilities"] = Capabilities, ["instructions"] = tools.Instructions, ["ttlMs"] = 0, ["cacheScope"] = "private"
                }, isModern: true);
            case "tools/list":
                var list = new JsonObject { ["tools"] = tools.Definitions(spoken) };
                if (isModern) (list["ttlMs"], list["cacheScope"]) = (0, "private");
                return Result(id, list, isModern);
            case "tools/call":
                if (Text(Field(parameters, "name")) is not { } tool) return Error(id, InvalidParams, "Invalid params: missing tool name");
                var arguments = Field(parameters, "arguments") is { ValueKind: not JsonValueKind.Null } given ? given : (JsonElement?)null;
                if (arguments is { ValueKind: not JsonValueKind.Object }) return Error(id, InvalidParams, "Invalid params: arguments must be an object");
                if (!tools.Has(tool)) return Error(id, InvalidParams, $"Unknown tool: {tool}");
                var (value, isError) = await tools.Call(tool, arguments, cancel);
                var result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = value.ToJsonString(McpTools.Json) }), ["isError"] = isError
                };
                if (!isError && McpTools.HasStructure(spoken)) result["structuredContent"] = value;
                return Result(id, result, isModern);
            default:
                return Error(id, NoSuchMethod, $"Method not found: {method}");
        }
    }

    private static JsonObject Capabilities => new() { ["tools"] = new JsonObject { ["listChanged"] = false } };
    private JsonObject Self => new() { ["name"] = "passtunnel", ["title"] = "PassTunnel", ["version"] = version };
    private static JsonArray List(IEnumerable<string> texts) => new([.. texts.Select(text => JsonValue.Create(text))]);

    // MARK: output

    private string Result(JsonElement id, JsonObject result, bool isModern)
    {
        if (isModern) (result["resultType"], result["_meta"]) = ("complete", new JsonObject { [ServerKey] = Self });
        return Line(id, "result", result);
    }

    private void Refuse(JsonElement? id, int code, string message) => send(Error(id, code, message));

    private static string Error(JsonElement? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data != null) error["data"] = data;
        return Line(id, "error", error);
    }

    private static string Line(JsonElement? id, string name, JsonObject value)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0" };
        if (id is { } known) message["id"] = JsonValue.Create(known);
        message[name] = value;
        return message.ToJsonString(McpTools.Json);
    }
}

/// Cuts the input into lines, and never keeps more than `longest` bytes of one.
internal sealed class LineReader(int longest)
{
    private readonly List<byte> line = [];
    private bool isTooLong;

    /// <returns>The lines that are whole now. Null for one that was too long.</returns>
    public IReadOnlyList<byte[]?> Feed(ReadOnlySpan<byte> part)
    {
        var whole = new List<byte[]?>();
        while (true)
        {
            var end = part.IndexOf((byte)'\n');
            Keep(end < 0 ? part : part[..end]);
            if (end < 0) return whole;
            whole.Add(Take());
            part = part[(end + 1)..];
        }
    }

    /// The last line does not have to end.
    public IReadOnlyList<byte[]?> Finish() => isTooLong || line.Count > 0 ? [Take()] : [];

    private void Keep(ReadOnlySpan<byte> part)
    {
        // One more for the "\r" before the end.
        isTooLong |= line.Count + part.Length > longest + 1;
        if (isTooLong) line.Clear();
        else line.AddRange(part);
    }

    private byte[]? Take()
    {
        if (line is [.., (byte)'\r']) line.RemoveAt(line.Count - 1);
        var whole = isTooLong || line.Count > longest ? null : line.ToArray();
        line.Clear();
        isTooLong = false;
        return whole;
    }
}
