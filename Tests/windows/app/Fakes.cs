using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.App.Checks;

/// The thread of the window: what is posted runs in order, when the check says so.
internal sealed class Loop : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback, object?)> posted = [];

    public override void Post(SendOrPostCallback callback, object? state) => posted.Add((callback, state));

    /// Everything that can happen without time passing.
    public void Settle()
    {
        while (posted.TryTake(out var next)) next.Item1(next.Item2);
    }

    /// For what is done on another thread. This is real time.
    public void Until(Func<bool> isDone, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!isDone())
        {
            if (clock.Elapsed.TotalSeconds > 20) throw new CheckFailed($"waited for: {what}");
            if (posted.TryTake(out var next, 20)) next.Item1(next.Item2);
        }
        Settle();
    }
}

/// Only goes on when a check says so, and stops at every timer on the way.
internal sealed class FakeTime(Func<Loop> loop, DateTimeOffset start) : TimeProvider
{
    private readonly List<Timer> timers = [];
    private DateTimeOffset now = start;

    /// How far the clock of the PC is off. Only it can be set back, and not the time that passes.
    public TimeSpan ClockIsOff { get; set; }

    public override DateTimeOffset GetUtcNow() => now + ClockIsOff;
    public override long GetTimestamp() => now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// As if the user, or a time server, changed the clock. What is measured jumps with it, as it does over sleep.
    public void Set(DateTimeOffset time) => now = time;

    /// <param name="each">Called every 250 ms, as the app's own clock does.</param>
    public void Pass(double seconds, Action? each = null)
    {
        var end = now.AddSeconds(seconds);
        loop().Settle();
        while (now < end)
        {
            var step = new[] { end, now.AddMilliseconds(250) }.Min();
            while (Next(step) is { } timer)
            {
                if (timer.Due > now) now = timer.Due.Value;
                timer.Fire();
                loop().Settle();
            }
            now = step;
            each?.Invoke();
            loop().Settle();
        }
    }

    private Timer? Next(DateTimeOffset until)
    {
        lock (timers) return timers.Where(timer => timer.Due <= until).MinBy(timer => timer.Due);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        lock (timers) timers.Add(timer);
        return timer;
    }

    private sealed class Timer(FakeTime time, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : time.now + dueTime;
            return true;
        }

        public void Fire()
        {
            Due = null;
            callback(state);
        }

        public void Dispose() { lock (time.timers) time.timers.Remove(this); }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}

/// Keeps files in memory. They outlive the app of a check, as on a disk.
internal sealed class FakeFiles : IFiles
{
    public Dictionary<string, byte[]> Contents { get; } = [];

    /// The disk is full, or somebody took away the rights.
    public Func<string, bool> Fails { get; set; } = _ => false;

    public IReadOnlyList<string> List(string folder) => [.. Contents.Keys.Where(name => name.StartsWith(folder + "/")).Order(StringComparer.Ordinal)];
    public byte[]? Read(string name) => Contents.GetValueOrDefault(name)?.ToArray();

    public void Write(string name, ReadOnlySpan<byte> content)
    {
        if (Fails(name)) throw new IOException("There is not enough space on the disk.");
        Contents[name] = content.ToArray();
    }

    public void Delete(string name)
    {
        if (Fails(name)) throw new UnauthorizedAccessException();
        Contents.Remove(name);
    }

    public FakeFiles Copy()
    {
        var copy = new FakeFiles();
        foreach (var (name, content) in Contents) copy.Contents[name] = content.ToArray();
        return copy;
    }
}

/// Encrypts for real, with a key for each user, and remembers what it gave out.
internal sealed class FakeProtector(string user = "alice") : IProtector
{
    public List<byte[]> GivenOut { get; } = [];

    public byte[] Protect(ReadOnlySpan<byte> secret, string purpose)
    {
        var (nonce, data, tag) = (RandomNumberGenerator.GetBytes(12), new byte[secret.Length], new byte[16]);
        using var cipher = new AesGcm(Key(purpose), 16);
        cipher.Encrypt(nonce, secret, data, tag);
        return [.. nonce, .. tag, .. data];
    }

    public byte[] Unprotect(ReadOnlySpan<byte> data, string purpose)
    {
        if (data.Length < 28) throw new CryptographicException("too short");
        var secret = SecretBytes.New(data.Length - 28);
        using var cipher = new AesGcm(Key(purpose), 16);
        cipher.Decrypt(data[..12], data[28..], data[12..28], secret);
        GivenOut.Add(secret);
        return secret;
    }

    private byte[] Key(string purpose) => SHA256.HashData(Encoding.UTF8.GetBytes($"{user} {purpose}"));
}

/// What the service was asked, copied before the app wipes it.
internal sealed record Asked(string Op, string? Config, string? UserName, string? Secret, bool? OneTime, DateTimeOffset At, Request Original);

/// Answers as the check says: with a reply, a failure, late or never.
internal sealed class FakeService : IService
{
    private readonly TimeProvider time;

    public List<Asked> All { get; } = [];
    public IEnumerable<Asked> Connects => All.Where(asked => asked.Op == "connect");
    public IEnumerable<string> Ops => All.Select(asked => asked.Op);

    /// What the service has at the moment, for `status`.
    public Reply Status { get; set; } = new("not_connected");

    /// A task that never ends is a service that never answers. The usual one connects.
    public Func<Request, Task<Reply>> Connect { get; set; } = null!;
    public Func<Task<Reply>> Disconnect { get; set; } = null!;
    public Func<Task<Reply>>? AnswersStatus { get; set; }

    public static readonly Reply Connected = new(
        "connected", "10.8.0.6/24, usable 8 ms after OpenVPN was ready", true, ["10.30.0.0/16: conflicts with “Ethernet”"],
        new("10.8.0.6", ["10.8.0.0/24"], ["10.8.0.1"], ["corp.example.com"]));

    public FakeService(TimeProvider time)
    {
        this.time = time;
        Reset();
    }

    private string? current;
    private DateTimeOffset? since;

    public async Task<Reply> Send(Request request)
    {
        static string? Text(byte[]? bytes) => bytes == null ? null : Encoding.UTF8.GetString(bytes);
        All.Add(new(request.Op, Text(request.Config), Text(request.Username), Text(request.Secret), request.OneTime, time.GetUtcNow(), request));
        var result = await (request.Op switch
        {
            "connect" => Connect(request),
            "disconnect" => request.SessionId is { } meant && meant != Named(await (AnswersStatus?.Invoke() ?? Task.FromResult(Status))).SessionId ? Task.FromResult(new Reply("not_connected")) : Disconnect(),
            _ => AnswersStatus?.Invoke() ?? Task.FromResult(Status)
        });
        if (request.Op == "connect" && result.Code == "connected")
            (current, since) = (request.ProfileId, time.GetUtcNow());
        result = Named(result);
        // As it comes out of the pipe: what the service leaves out must not be missed.
        return Frame.Parse<Reply>(Encoding.UTF8.GetBytes(Frame.ToJson(result)));
    }

    private Reply Named(Reply reply)
    {
        if (reply.Code == "connected") reply = reply with { ProfileId = reply.ProfileId ?? current, Since = reply.Since ?? since };
        return reply.Code is "connecting" or "connected" ? reply with { SessionId = reply.SessionId ?? $"{reply.ProfileId} {reply.Since?.UtcTicks}" } : reply;
    }

    public void Reset()
    {
        Connect = _ => Task.FromResult(Status = Connected);
        Disconnect = () =>
        {
            var had = Status.Code == "connected";
            Status = new("not_connected");
            return Task.FromResult(new Reply(had ? "disconnected" : "not_connected"));
        };
        AnswersStatus = null;
    }

    public void Fail(ServiceState? state, bool mayHaveSent = false)
    {
        Connect = _ => Task.FromException<Reply>(new ServiceFailure(state, mayHaveSent));
        Disconnect = () => Task.FromException<Reply>(new ServiceFailure(state, mayHaveSent));
        AnswersStatus = Disconnect;
    }

    public void AnswerConnect(Reply reply) => Connect = _ => Task.FromResult(reply);
}

internal sealed class FakeClipboard : IClipboard
{
    private string? text;

    public string? Text
    {
        get
        {
            Rendering?.Invoke();
            return text;
        }
        set => text = value;
    }

    /// Before anything is given, as when the program that copied makes it only now.
    public Action? Rendering { get; set; }
    public bool IsSecret { get; private set; }
    public bool IsLocked { get; set; }

    /// Made anew each time, because whoever gets it wipes it.
    public Func<CopiedPicture?> Copied { get; set; } = () => null;
    public CopiedPicture? Picture
    {
        get
        {
            Rendering?.Invoke();
            return Copied();
        }
    }

    public bool HasPicture { get; set; } = true;

    public object? Put(string text, bool isSecret)
    {
        if (IsLocked) return null;
        (Text, IsSecret) = (text, isSecret);
        return text;
    }

    public bool Clear(object put)
    {
        if (IsLocked) return false;
        if (Text == (string)put) Text = null;
        return true;
    }
}

internal sealed class FakeDesktop : IDesktop
{
    public bool IsWindowVisible { get; set; } = true;
    public bool IsMinimized { get; set; }
    public bool IsWindowOpen => IsWindowVisible || IsMinimized;
    public bool HasExited { get; private set; }
    public List<Notice> Notices { get; } = [];
    public List<string> Opened { get; } = [];
    public bool RefusesStart { get; set; }
    private bool startsWithWindows;

    public void ShowWindow() => IsWindowVisible = true;
    public void Exit() => HasExited = true;
    public void Notify(Notice notice) => Notices.Add(notice);
    public void Open(string address) => Opened.Add(address);

    /// What is on the screens.
    public Func<Task<IReadOnlyList<GrayPicture>>> Screens { get; set; } = () => Task.FromResult<IReadOnlyList<GrayPicture>>([]);
    public Task<IReadOnlyList<GrayPicture>> TakeScreens(CancellationToken stop)
    {
        Stop = stop;
        return Screens();
    }

    /// Of the last one.
    public CancellationToken Stop { get; private set; }

    public bool StartsWithWindows
    {
        get => startsWithWindows;
        set { if (RefusesStart) throw new UnauthorizedAccessException(); startsWithWindows = value; }
    }
}

internal sealed class FakeReleases : IReleases
{
    /// Null: no answer.
    public string? Answer { get; set; }
    public int Asked { get; private set; }

    /// Set while the answer takes its time.
    public TaskCompletionSource<byte[]?>? Waits { get; set; }

    /// The files by their numbers.
    public Dictionary<long, byte[]> Assets { get; } = [];
    public List<long> Downloaded { get; } = [];

    /// Set while a download does not go on. It has written half of the file then.
    public TaskCompletionSource<bool>? Holds { get; set; }

    /// After the first page, which is `Answer`.
    public List<string> MorePages { get; } = [];

    public async Task<byte[]?> List(int page, CancellationToken cancel)
    {
        Asked++;
        if (Waits is { } waits) return await waits.Task.WaitAsync(cancel);
        return (page == 1 ? Answer : MorePages.ElementAtOrDefault(page - 2) ?? "[]") is { } text ? Encoding.UTF8.GetBytes(text) : null;
    }

    /// As strict as the real one, which `UpdateChecks` compares.
    public async Task<bool> Download(long asset, long limit, Stream target, Action<long> progress, CancellationToken cancel)
    {
        Downloaded.Add(asset);
        if (!Assets.TryGetValue(asset, out var content)) return false;
        var half = content.Length / 2;
        progress(half);
        if (half > limit) return false;
        await target.WriteAsync(content.AsMemory(0, half), cancel);
        if (Holds is { } holds && content.Length > UpdateStatement.MaxBytes && !await holds.Task.WaitAsync(cancel)) return false;
        progress(content.Length);
        if (content.Length > limit) return false;
        await target.WriteAsync(content.AsMemory(half), cancel);
        return true;
    }
}

/// Windows' question and PassTunnel.Setup.
internal sealed class FakeInstaller(FakeUpdateFolder folder) : IUpdateInstaller
{
    public bool IsInstalled { get; set; } = true;
    public bool HasDesktop { get; set; } = true;
    public bool HasConnection { get; set; }

    /// What it was started with the last time.
    public (string Version, string Sha256, bool EndsConnection)? Chosen { get; private set; }

    /// What comes of it, or null when it starts.
    public UpdateProblem? Problem { get; set; }

    /// Set while Windows asks.
    public TaskCompletionSource? Asks { get; set; }
    public LastUpdate? Last { get; set; }
    public LastUpdate? Updated { get; set; }
    public ReleaseVersion? Unfinished { get; set; }
    public bool IsOpenElsewhere { get; set; }

    /// Of the service, one after the other, and the last one again and again. Null: it does not run.
    public Queue<Reply?> Replies { get; } = new([null]);

    /// How often `passtunnel update` has told the app to end.
    public int Closed { get; set; }

    /// What happens while the service has it, before it replies. Only once.
    public Action? Meanwhile { get; set; }

    /// Set while the service takes its time.
    public TaskCompletionSource? Works { get; set; }

    /// What the service has got: the statement, the installer, and whether the app comes back without its window.
    public List<(byte[] Statement, byte[] Installer, bool InBackground)> Handed { get; } = [];

    public async Task<Reply> Hand(byte[] statement, bool inBackground, Stream installer)
    {
        World.That(folder.IsHeld, "the folder is free while the service gets it");
        if ((Replies.Count > 1 ? Replies.Dequeue() : Replies.Peek()) is not { } reply) throw new ServiceFailure(ServiceState.NotRunning, false);
        using var file = new MemoryStream();
        await installer.CopyToAsync(file);
        Handed.Add((statement, file.ToArray(), inBackground));
        var meanwhile = Meanwhile;
        Meanwhile = null;
        meanwhile?.Invoke();
        if (Works is { } works) await works.Task;
        if (reply.Code == UpdateCodes.Started) Last = new(World.Newer, null, World.Start);
        return reply;
    }

    /// The files that were there each time it was started.
    public List<Dictionary<string, byte[]>> Started { get; } = [];

    public async Task<UpdateProblem?> Start(UpdateStatement chosen, bool endsConnection)
    {
        Chosen = (chosen.Version.ToString(), chosen.Sha256, endsConnection);
        World.That(folder.IsHeld, "the folder is free while the setup reads it");
        Started.Add(new(folder.Files));
        if (Asks is { } asks) await asks.Task;
        if (Problem != null) return Problem;
        Last = new(World.Newer, null, World.Start);
        return null;
    }
}

internal sealed class FakeUpdateFolder : IUpdateFolder
{
    private sealed class Held(FakeUpdateFolder folder) : IDisposable
    {
        public void Dispose() => folder.IsHeld = false;
    }

    private sealed class Full(int code) : MemoryStream
    {
        private IOException Refusal => new("There is not enough space on the disk.", code);
        public override void Write(ReadOnlySpan<byte> buffer) => throw Refusal;
        public override void Write(byte[] buffer, int offset, int count) => throw Refusal;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default) => ValueTask.FromException(Refusal);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancel) => Task.FromException(Refusal);
    }

    private sealed class Kept(Action<byte[]> save) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) save(ToArray());
            base.Dispose(disposing);
        }
    }

    public Dictionary<string, byte[]> Files { get; } = [];
    public bool IsHeld { get; set; }

    /// Windows' number for what the disk says to a write, if it is full.
    public int? Error { get; set; }

    public IDisposable? Open()
    {
        if (IsHeld) return null;
        IsHeld = true;
        return new Held(this);
    }

    public Stream Create(string name)
    {
        World.That(IsHeld, "a file is written into a folder that others can use");
        return Error is { } code ? new Full(code) : new Kept(content => Files[name] = content);
    }

    /// Called after a file was opened.
    public Action<string>? OnRead { get; set; }

    public Stream? Read(string name)
    {
        var file = Files.TryGetValue(name, out var content) ? new MemoryStream(content) : null;
        OnRead?.Invoke(name);
        return file;
    }

    public void Empty()
    {
        World.That(IsHeld, "the folder is emptied while others can use it");
        Files.Clear();
    }

    public void Clear()
    {
        if (!IsHeld) Files.Clear();
    }
}

/// As the check says.
internal sealed class FakeNetwork : INetwork
{
    public static readonly NetworkState Home = new(true, "Wi-Fi 192.0.2.7"), Cable = new(true, "Ethernet 198.51.100.7"), None = new(false, "");
    public NetworkState? State { get; set; } = Home;
    public void Refresh() { }
}
