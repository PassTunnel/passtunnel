using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// One `passtunnel` with the same files and service as the app of its world, but a process of its own: it shares nothing else with it.
internal sealed class Shell : ITerminal, IOpenApp
{
    private readonly World world;
    // The ends of lines of Windows, also where these checks run on another system.
    private readonly StringWriter output = new() { NewLine = "\r\n" }, errors = new() { NewLine = "\r\n" };
    private readonly CancellationTokenSource stop = new();
    private Task<int> running = null!;
    private bool isKilled;

    /// What somebody would type. A question that is not in it is waited at.
    public Dictionary<string, string?> Answers { get; init; } = [];
    public bool CanAsk { get; init; }

    /// The questions whose answer everybody can read who looks at the screen.
    public List<string> Shown { get; } = [];

    /// What another program or a file gives it. Null: there is only a keyboard.
    public byte[]? Input { get; init; }

    /// What happens while somebody thinks about the answer.
    public Action? WhileAsked { get; init; }
    public bool ShowsOutput { get; init; } = true;
    public Dictionary<string, string> Variables { get; init; } = [];

    /// Why the app cannot be opened from here.
    public string? KeepsClosed { get; init; }
    /// The app hangs, and hears what it is told so many seconds later.
    public double HearsAfter { get; init; }
    public bool HasLibrary { get; init; } = true;
    public bool HasClipboard { get; init; } = true;

    /// An update waits for all that runs from the folder of the app.
    public bool UpdateWaits { get; set; }
    public bool UpdateRuns { get; init; }

    private readonly Queue<byte[]?> typed = new();
    private TaskCompletionSource<byte[]?>? reader;

    public List<CommandNews> Told { get; } = [];
    public int Opened { get; private set; }
    public (string Text, int Seconds)? Copied { get; private set; }

    public Shell(World world) => this.world = world;

    public static Shell Start(World world, params string[] args) => new Shell(world).Run(args);

    public Shell Run(params string[] args)
    {
        var (before, own) = (SynchronizationContext.Current, new Loop());
        var from = new Around(
            world.Files, world.Protector, new(() => HasLibrary ? World.Library : throw new DllNotFoundException()), world.Service, world.Time, this, this, world.Hello,
            (text, seconds) => { Copied = HasClipboard ? (text, seconds) : null; return HasClipboard; }, world.Computer, "1.9.2", @"C:\Program Files\PassTunnel\PassTunnel.exe", () => UpdateWaits, () => UpdateRuns, stop.Token);
        world.Loop.Beside.Add(own);
        own.IsOver = () => isKilled || running is { IsCompleted: true };
        SynchronizationContext.SetSynchronizationContext(own);
        try { running = Runner.Run(args, from, Variables.GetValueOrDefault, (asked, _) => Task.FromResult(asked.Check ? 8 : 0)); }
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        world.Loop.Settle();
        return this;
    }

    public bool IsOver => running.IsCompleted;
    /// For whoever goes on with more than one. `Ends` says more.
    public int Exit => running.Result;
    public string Output => Lines(output);
    public string Errors => Lines(errors);

    private static string Lines(StringWriter writer)
    {
        var parts = writer.ToString().Split("\r\n");
        That(!parts.Any(part => part.Contains('\n')), "a line does not end as the others");
        return string.Join('\n', parts);
    }

    /// As it was written, with the ends of lines.
    public string Raw => output.ToString();

    /// For a command that goes on reading. Null: there will be nothing more.
    public void Give(byte[]? part)
    {
        if (reader == null) typed.Enqueue(part);
        else
        {
            var waiting = reader;
            reader = null;
            waiting.SetResult(part);
        }
        world.Loop.Settle();
    }

    /// Ctrl-C.
    public Shell Cancel()
    {
        Press();
        world.Loop.Settle();
        return this;
    }

    /// Ctrl-C while its thread is busy with something else.
    public void Press() => stop.Cancel();

    /// Its process is gone, and what it has written down stays.
    public void Kill() => isKilled = true;

    /// <returns>What it wrote to the output, without the end of the line.</returns>
    public string Ends(int exit, string what = "", bool showsCode = false)
    {
        That(running.IsCompleted, $"{what}: it is not over. {Output}{Errors}");
        Same($"{exit}", $"{running.Result}" + (running.Result == exit ? "" : $" {Output}{Errors}"), $"{what}: exit");
        foreach (var part in new[] { Password[..8], Secret, KeyText, "auth-user-pass" }.Concat(showsCode ? [] : [Code(world.Time.GetUtcNow()), Code(World.Start)]))
            That(!(Output + Errors).Contains(part), $"{what}: private text in what it says");
        That((Output + Errors).All(letter => letter == '\n' || !char.IsControl(letter)), $"{what}: control characters in what it says");
        return Output.TrimEnd('\n');
    }

    /// With `--json`, there is one line and nothing else, whatever happens before it.
    public JsonNode Json(int exit, string what = "")
    {
        var line = Ends(exit, what);
        That(line.Length > 0 && !line.Contains('\n'), $"{what}: not one line: {line}");
        var json = JsonNode.Parse(line)!;
        That(IsSorted(json), $"{what}: the keys are not sorted: {line}");
        return json;
    }

    private static bool IsSorted(JsonNode? node) => node switch
    {
        JsonObject fields => fields.Select(field => field.Key).SequenceEqual(fields.Select(field => field.Key).Order(StringComparer.Ordinal)) && fields.All(field => IsSorted(field.Value)),
        JsonArray items => items.All(IsSorted),
        _ => true
    };

    /// The code of its error, and what a person reads.
    public string Fails(int exit, string code, string what = "")
    {
        var error = Json(exit, what)["error"] ?? throw new CheckFailed($"{what}: no error");
        Same(code, (string?)error["code"], $"{what}: code");
        return (string)error["message"]!;
    }

    TextWriter ITerminal.Output => output;
    TextWriter ITerminal.Errors => errors;

    bool ITerminal.HasInput => Input != null;
    Task<byte[]?> ITerminal.ReadInput() => Task.FromResult(Input is { Length: <= 64 * 1024 } ? Input.ToArray() : null);

    Task<byte[]?> ITerminal.ReadSome()
    {
        if (typed.TryDequeue(out var part)) return Task.FromResult(part);
        reader = new();
        return reader.Task;
    }

    /// Whoever reads it is always fast enough.
    private sealed class AtOnce(StringWriter writer, string end) : ILines
    {
        public void Add(string line) => writer.Write(line + end);
        public bool IsGone => false;
        public Task End() => Task.CompletedTask;
    }

    (ILines Output, ILines Errors) ITerminal.Behind() => (new AtOnce(output, "\n"), new AtOnce(errors, "\r\n"));

    Task<string?> ITerminal.Ask(string question, bool isShown)
    {
        errors.Write(question);
        if (isShown) Shown.Add(question);
        WhileAsked?.Invoke();
        if (!Answers.TryGetValue(question, out var answer)) return new TaskCompletionSource<string?>().Task;
        errors.WriteLine();
        return Task.FromResult(answer);
    }

    bool IOpenApp.IsRunning => world.IsOpen;

    async Task IOpenApp.Tell(CommandNews news)
    {
        Told.Add(news);
        if (HearsAfter > 0) await Task.Delay(TimeSpan.FromSeconds(HearsAfter), world.Time);
        if (world.IsOpen) world.Loop.Post(_ => world.Actions.Hear(news), null);
    }

    string? IOpenApp.Open()
    {
        if (KeepsClosed == null) Opened++;
        return KeepsClosed;
    }
}
