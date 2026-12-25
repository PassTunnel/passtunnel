using System.Text;
using System.Text.Json;
using PassTunnel.App.Live;

namespace PassTunnel.App.Checks;

/// In place of `passtunnel-connect.exe signin`: keeps to docs/WINDOWS_CONNECT_PROGRAM.md, and is as strict about what it is told.
internal sealed class FakePrograms : ISignInPrograms
{
    public List<FakeSignIn> All { get; } = [];
    public FakeSignIn Last => All[^1];

    /// What the program does after `started`. By itself: signs in, without a question.
    public Func<FakeSignIn, Task> Script { get; set; } = null!;
    public bool IsMissing { get; set; }
    public int Contract { get; set; } = 1;

    /// Runs in place of the `Script` before `started`, for a program that is not as it should be.
    public Action<FakeSignIn>? Instead { get; set; }

    /// Set for a PC that is slow: Windows starts the program, or the program says `started`, only when it is done.
    public TaskCompletionSource? Launch { get; set; }
    public TaskCompletionSource? Greeting { get; set; }

    public FakePrograms() => Reset();
    public void Reset() => (Script, Instead, IsMissing, Contract, Launch, Greeting) = (program => { program.SignedIn(); return Task.CompletedTask; }, null, false, 1, null, null);

    /// Asks for a code, and signs in with it.
    public void Asks(string? words = "Enter the code of your authenticator") => Script = async program =>
    {
        if (await program.Ask(words) != null) program.SignedIn();
        else program.Ended("requested", password: true, code: false);
    };

    /// Ends with this.
    public void Ends(string why, bool password, bool code, object? more = null) => Script = program =>
    {
        program.Ended(why, password, code, more);
        return Task.CompletedTask;
    };

    public async Task<ISignInProcess> Start()
    {
        if (IsMissing) throw new FileNotFoundException();
        var program = new FakeSignIn();
        All.Add(program);
        if (Launch is { } launch) await launch.Task;
        if (Instead is { } instead) instead(program);
        else _ = Run(program);
        return program;
    }

    private async Task Run(FakeSignIn program)
    {
        if (Greeting is { } greeting) await greeting.Task;
        program.Say(new { @event = "started", contract = Contract, program = "9.8.7", library = "v9.21", something_new = 1 });
        if (await program.Told) await Script(program);
        else program.Ended("requested", false, false);
    }
}

internal sealed class FakeSignIn : ISignInProcess
{
    public const string Cookie = "0123456789ABCDEF@cookie-of-alice", Pin = "pin-sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
    private readonly OutputStream output = new();
    private readonly InputStream input;
    private readonly List<byte> raw = [];
    private readonly TaskCompletionSource<bool> told = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<string?>? asked;

    public FakeSignIn() => input = new(Take, Closed);

    public Stream Input => input;
    public Stream Output => output;
    public Dictionary<string, string> Lines { get; } = [];
    public string? this[string name] => Lines.GetValueOrDefault(name);
    public List<string> Codes { get; } = [];
    public bool IsClosed { get; private set; }
    public bool WasKilled { get; private set; }
    public bool IsDisposed { get; private set; }

    /// What the app wrote that the page does not allow.
    public string? Wrong { get; private set; }

    /// It has all its lines, or false: the app does not want it any more.
    public Task<bool> Told => told.Task;

    /// It has ended, and the app has not heard of it: what is written now goes nowhere.
    public bool IsGone { get; set; }

    /// Whether it does what it is told: ends when its input ends.
    public bool Obeys { get; set; } = true;

    public void Kill()
    {
        WasKilled = true;
        output.End();
    }

    public void Dispose() => IsDisposed = true;

    private void Take(byte[] bytes)
    {
        if (IsGone) throw new IOException("The pipe has been ended.");
        raw.AddRange(bytes);
        while (raw.IndexOf((byte)'\n') is >= 0 and var end)
        {
            var line = Encoding.UTF8.GetString([.. raw.Take(end)]);
            raw.RemoveRange(0, end + 1);
            if (told.Task.IsCompleted) Answered(line);
            else if (line.Length == 0) Check();
            else if (line.IndexOf('=') is > 0 and var at && at < line.Length - 1 && !line.Any(char.IsControl) && Lines.TryAdd(line[..at], line[(at + 1)..])) { }
            else Wrong ??= "a line that is none: " + line;
        }
    }

    private void Check()
    {
        foreach (var name in new[] { "protocol", "host", "port", "username", "password" })
            if (!Lines.ContainsKey(name)) Wrong ??= "no " + name;
        if (Lines.Keys.Except(["protocol", "host", "port", "user_group", "group", "username", "password", "pin"]).Any()) Wrong ??= "a line that the page does not have";
        if (this["protocol"] != "anyconnect") Wrong ??= "protocol";
        told.SetResult(true);
    }

    private void Answered(string line)
    {
        if (asked is not { } question || !line.StartsWith("code=") || line.Length == 5) Wrong ??= "an answer to nothing";
        else
        {
            Codes.Add(line[5..]);
            asked = null;
            question.SetResult(line[5..]);
        }
    }

    private void Closed()
    {
        IsClosed = true;
        if (!Obeys) return;
        told.TrySetResult(false);
        asked?.TrySetResult(null);
    }

    public void Say(object value) => SayRaw(JsonSerializer.Serialize(value) + "\n");
    public void SayRaw(string text) => output.Add(Encoding.UTF8.GetBytes(text));
    public void Exit() => output.End();

    /// <param name="clear">Null: a program that does not have the field.</param>
    /// <returns>The code, or null when there is none.</returns>
    public Task<string?> Ask(string? words, bool? clear = null)
    {
        asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = new Dictionary<string, object?> { ["event"] = "question", ["what"] = "code", ["message"] = words, ["seconds"] = 300 };
        if (clear is { } isClear) question["clear"] = isClear;
        Say(question);
        return IsClosed ? Task.FromResult<string?>(null) : asked.Task;
    }

    public void Message(string kind, string text) => Say(new { @event = "message", kind, text });

    public void SignedIn()
    {
        Say(new { log = "Got CONNECT response: HTTP/1.1 200 OK" });
        Say(new { @event = "signed_in", host = this["host"], port = int.Parse(this["port"]!), address = "203.0.113.7", pin = this["pin"] ?? Pin, cookie = Cookie });
        Exit();
    }

    public void Ended(string why, bool password, bool code, object? more = null)
    {
        var all = new Dictionary<string, object?> { ["event"] = "ended", ["why"] = why, ["password_sent"] = password, ["code_sent"] = code };
        foreach (var property in more?.GetType().GetProperties() ?? []) all[property.Name] = property.GetValue(more);
        Say(all);
        Exit();
    }

    private sealed class InputStream(Action<byte[]> take, Action closed) : Lonely
    {
        private bool isClosed;
        public override bool CanWrite => true;

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (isClosed) throw new ObjectDisposedException("input");
            take(buffer[offset..(offset + count)]);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default)
        {
            Write(buffer.ToArray(), 0, buffer.Length);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isClosed) return;
            isClosed = true;
            closed();
        }
    }

    /// Gives a few bytes at a time, as a pipe may.
    private sealed class OutputStream : Lonely
    {
        private readonly Queue<byte> bytes = [];
        private TaskCompletionSource<int>? reading;
        private Memory<byte> into;
        private bool isOver;
        public override bool CanRead => true;

        public void Add(byte[] more)
        {
            if (isOver) return;
            foreach (var one in more) bytes.Enqueue(one);
            Give();
        }

        public void End()
        {
            isOver = true;
            Give();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            into = buffer;
            var next = reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Give();
            return new(next.Task);
        }

        private void Give()
        {
            if (reading is not { } now || bytes.Count == 0 && !isOver) return;
            var count = Math.Min(Math.Min(bytes.Count, into.Length), 700);
            for (var i = 0; i < count; i++) into.Span[i] = bytes.Dequeue();
            reading = null;
            now.SetResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("on the thread of the window");
    }

    private abstract class Lonely : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancel) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
