using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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

    /// Commands that run at the same time, each in a process of its own.
    public List<Loop> Beside { get; init; } = [];

    /// Of a command: its process has ended, and nothing of it goes on.
    public Func<bool> IsOver { get; set; } = () => false;

    /// Everything that can happen without time passing.
    public void Settle()
    {
        while (Turn() | Beside.ToList().Exists(command => command.Turn())) { }
        Beside.RemoveAll(command => command.IsOver());
    }

    private bool Turn()
    {
        var before = Current;
        SetSynchronizationContext(this);
        try
        {
            var hasRun = false;
            for (; !IsOver() && posted.TryTake(out var next); hasRun = true) next.Item1(next.Item2);
            return hasRun;
        }
        finally { SetSynchronizationContext(before); }
    }

    /// For what is done on another thread. This is real time.
    public void Until(Func<bool> isDone, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!isDone())
        {
            if (clock.Elapsed.TotalSeconds > 20) throw new CheckFailed($"waited for: {what}");
            if (posted.TryTake(out var next, 20)) next.Item1(next.Item2);
            Settle();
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

    /// Somebody took away the rights.
    public Func<string, bool> Fails { get; set; } = _ => false;

    /// Nothing can be written until something is deleted.
    public bool IsFull { get; set; }

    /// Only that.
    public Func<string, bool> CannotWrite { get; set; } = _ => false;

    public IReadOnlyList<string> List(string folder) => [.. Contents.Keys.Where(name => name.StartsWith(folder + "/")).Order(StringComparer.Ordinal)];
    public byte[]? Read(string name)
    {
        Reading?.Invoke(name);
        return CannotRead(name) ? throw new IOException("Somebody else has it open.") : Contents.GetValueOrDefault(name)?.ToArray();
    }

    /// What happens right before a file is read, and those that nobody can read just now.
    public Action<string>? Reading { get; set; }
    public Func<string, bool> CannotRead { get; set; } = _ => false;

    public void Write(string name, ReadOnlySpan<byte> content)
    {
        Guard(name);
        if (IsFull || Fails(name) || CannotWrite(name)) throw new IOException("There is not enough space on the disk.");
        Contents[name] = content.ToArray();
    }

    public void Delete(string name)
    {
        Guard(name);
        if (Fails(name)) throw new UnauthorizedAccessException();
        if (Contents.Remove(name)) IsFull = false;
    }

    /// The app and the command line of a check share one thread, so nobody can come in between. Whoever is a moment faster does this, once.
    public Action? Before { get; set; }

    /// As the real one: whoever holds the files already does not get them a second time. `Fails` for `Lock` is somebody who does not let go of them.
    public IDisposable Alone()
    {
        var before = Before;
        Before = null;
        before?.Invoke();
        if (isHeld) Interlocked.Increment(ref Unguarded);
        if (isHeld || Fails(Lock)) throw new IOException("Somebody else has it.");
        isHeld = true;
        return new Held(this);
    }

    public const string Lock = "changing";
    private bool isHeld;
    public bool IsHeld => isHeld;

    /// Of all checks: a file that the app and the command both change was changed by somebody who does not hold the files, or who takes them twice.
    public static int Unguarded;

    private void Guard(string name)
    {
        if (!isHeld && !Fails(Lock) && (name is "used-codes" or "session.json" or "networks.json" or "default.json" || name.StartsWith("activity/") || name.StartsWith("profiles/"))) Interlocked.Increment(ref Unguarded);
    }

    private sealed class Held(FakeFiles files) : IDisposable
    {
        public void Dispose() => files.isHeld = false;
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

    /// Windows cannot do it.
    public bool FailsToSeal { get; set; }
    public bool FailsToUnseal { get; set; }

    /// What is sealed just now looks like something else, and nothing more.
    public void Seal(Span<byte> memory)
    {
        if (FailsToSeal) throw new CryptographicException("not now");
        Turn(memory);
    }

    public void Unseal(Span<byte> memory)
    {
        if (FailsToUnseal) throw new CryptographicException("not now");
        Turn(memory);
    }

    private static void Turn(Span<byte> memory)
    {
        if (memory.Length % IProtector.Block != 0) throw new CryptographicException("a wrong length");
        foreach (ref var one in memory) one ^= 0x5a;
    }

    private byte[] Key(string purpose) => SHA256.HashData(Encoding.UTF8.GetBytes($"{user} {purpose}"));
}

/// Every array for secrets that is made from here on: what was decrypted, derived and copied, and not only what the others here gave out.
internal sealed class Secrets
{
    private readonly List<byte[]> made = [];

    public Secrets() => SecretBytes.Made = bytes => { lock (made) made.Add(bytes); };

    /// Nothing is left, other than what was sealed to be kept. The list of used codes and what goes to the library are JSON, and have a check of their own.
    public void AreWiped(string what)
    {
        lock (made)
            foreach (var bytes in made.Where(bytes => bytes.Any(one => one != 0) && bytes is not [(byte)'{', ..] && !IsSealed(bytes)))
                throw new CheckFailed($"{what}: something secret was not wiped, of {bytes.Length} bytes");
    }

    private static bool IsSealed(byte[] bytes) => bytes.Length % IProtector.Block == 0 && bytes.Length > 0
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian([.. bytes.Take(4).Select(one => (byte)(one ^ 0x5a))]) is > 0 and var length && length <= bytes.Length - 4;
}

/// Windows Hello with a key of its own, which confirms at once. A check can have it wait, refuse, or lose its key.
internal sealed class FakeHello : IHello
{
    private RSA? key;

    /// The signatures, to see that they were wiped.
    public List<byte[]> GivenOut { get; } = [];

    /// What the user was asked: "make" or "sign". Opening a key asks nobody.
    public List<string> Asked { get; } = [];
    public bool IsThere { get; set; } = true;

    /// What the next question gives, and all after it. A task that does not end is a user who does nothing.
    public Func<Task<HelloOutcome>> Answers { get; set; } = () => Task.FromResult(HelloOutcome.Confirmed);
    public RSASignaturePadding Padding { get; set; } = RSASignaturePadding.Pkcs1;

    /// Right before it answers.
    public Action? Answering { get; set; }

    public Task<bool> IsAvailable() => Task.FromResult(IsThere);

    /// The user has reset the PIN.
    public void Lose() => key = null;
    public void Replace() => key = RSA.Create(2048);

    public async Task<HelloAnswer> Prepare(CancellationToken cancel)
    {
        if (!IsThere) return new(HelloOutcome.Unavailable, Detail: "no PIN");
        if (key == null)
        {
            Asked.Add("make");
            if (await Answers() is var outcome and not HelloOutcome.Confirmed) return new(outcome);
            key = RSA.Create(2048);
        }
        return new(HelloOutcome.Confirmed, key.ExportSubjectPublicKeyInfo());
    }

    /// As the real one could at the worst, it does not look at `cancel`.
    public async Task<HelloAnswer> Sign(byte[] challenge, CancellationToken cancel)
    {
        if (!IsThere) return new(HelloOutcome.Unavailable, Detail: "no PIN");
        if (key is not { } mine) return new(HelloOutcome.KeyMissing);
        Asked.Add("sign");
        var outcome = await Answers();
        Answering?.Invoke();
        if (outcome != HelloOutcome.Confirmed) return new(outcome);
        var signature = SecretBytes.Copy(mine.SignData(challenge, HashAlgorithmName.SHA256, Padding));
        GivenOut.Add(signature);
        return new(HelloOutcome.Confirmed, mine.ExportSubjectPublicKeyInfo(), signature);
    }
}

/// One adapter in an office network, and whatever a check adds.
internal sealed class FakeComputer : Commands.IComputer
{
    public static readonly Commands.Route Office = new("Ethernet", [IPAddress.Parse("192.0.2.7")], false, IPAddress.Parse("192.0.2.1"), IPAddress.Any, 0);

    public string WindowsVersion => "10.0.26100";
    public bool? IsOnline { get; set; } = true;
    public Func<IPAddress, Commands.Route?> Route { get; set; } = address => address.AddressFamily == AddressFamily.InterNetwork ? Office : null;
    public Func<string, Task<IReadOnlyList<IPAddress>>> Names { get; set; } = _ => throw new SocketException((int)SocketError.HostNotFound);
    public Func<Task<(string, TimeSpan)>> Clock { get; set; } = () => Task.FromResult(("time.example.com", TimeSpan.Zero));

    public Commands.Route? RouteTo(IPAddress address) => Route(address);
    public Task<IReadOnlyList<IPAddress>> Resolve(string name, CancellationToken stop) => Names(name);
    public Task<(string Server, TimeSpan Ahead)> AskTime(CancellationToken stop) => Clock();
}

/// What the service was asked, copied before the app wipes it.
internal sealed record Asked(string Op, string? Config, string? UserName, string? Secret, bool? OneTime, DateTimeOffset At, Request Original);

/// Answers as the check says: with a reply, a failure, late or never. As the real one, it has a connection for each profile, and tells how the last one
/// of each ended.
internal sealed class FakeService : IService
{
    private readonly TimeProvider time;
    private readonly List<Reply> sessions = [];
    private readonly Dictionary<string, SessionEnd> ended = [];
    private Reply last = new("disconnected");
    private int count;

    public List<Asked> All { get; } = [];
    public IEnumerable<Asked> Connects => All.Where(asked => asked.Op == "connect");
    public IEnumerable<string> Ops => All.Select(asked => asked.Op);

    /// Of all apps in all checks. Such a request would end every connection, so none may ever send it.
    public static int NamelessEnds;

    /// So many adapters the PC has.
    public int Limit { get; set; } = 4;

    /// The connections, the oldest first, and what the service has of one profile.
    public IReadOnlyList<Reply> Sessions => sessions;
    public Reply? Of(string profile) => sessions.Find(session => session.ProfileId == profile);

    /// What the service says without `all`. For a check with one connection it is also the short way to change that: a new one takes the place of whatever
    /// was there, and an end is the end of it. "disconnected" with nothing else is a service that has just started.
    public Reply Status
    {
        get => sessions.FirstOrDefault() ?? last;
        set
        {
            if (value.Code is "connected" or "connecting")
            {
                var before = value.ProfileId == null ? sessions.FirstOrDefault() : Of(value.ProfileId);
                sessions.Clear();
                Put(value with
                {
                    ProfileId = value.ProfileId ?? before?.ProfileId ?? current,
                    SessionId = value.SessionId ?? (before is { Code: "connecting" } || before != null && before.Since == (value.Since ?? since) ? before.SessionId : null)
                });
                return;
            }
            if (value is { Code: "disconnected", Detail: null, Reason: null, LastEnd: null }) ended.Clear();
            else if (value is { LastEnd: null, Code: not "not_connected" } && sessions.FirstOrDefault() is { ProfileId: { } profile } was)
                value = value with { LastEnd = new(profile, time.GetUtcNow(), value.Code, value.Reason, was.Code == "connected" ? 1200 : null, value.SignInSent, SessionId: was.SessionId) };
            if (value.LastEnd is { } end) ended[end.ProfileId] = end with { Detail = value.Detail is { Length: > 0 } said ? said : "connection-reset", SessionId = Of(end.ProfileId)?.SessionId ?? asked.GetValueOrDefault(end.ProfileId) ?? (ended.GetValueOrDefault(end.ProfileId) is { } old && old.At == end.At ? old.SessionId : $"session {++count}") };
            sessions.Clear();
            last = value;
        }
    }

    /// The names of those that apps are just waiting for, by profile.
    private readonly Dictionary<string, string> asked = [];

    /// Another connection beside those that are there, or a change of the one of this profile. The one that an app has asked for, if a check does not name it.
    public Reply Put(Reply session)
    {
        session = session with { SessionId = session.SessionId ?? asked.GetValueOrDefault(session.ProfileId ?? "") ?? $"session {++count}" };
        var at = sessions.FindIndex(other => other.ProfileId == session.ProfileId);
        if (at < 0) sessions.Add(session);
        else sessions[at] = session;
        return session;
    }

    /// Ends the one of this profile, and no other.
    public SessionEnd End(string profile, string? reason = Reasons.ServerLost, string code = "disconnected", bool wasUp = true, bool sent = true)
    {
        var name = Of(profile)?.SessionId;
        sessions.RemoveAll(session => session.ProfileId == profile);
        var end = new SessionEnd(profile, time.GetUtcNow(), code, reason, wasUp ? 1200 : null, sent);
        // As the real one: only there, and not in `LastEnd`.
        ended[profile] = end with { Detail = "connection-reset", SessionId = name };
        last = new(code, "", sent, Reason: reason, LastEnd: end);
        return end;
    }

    /// The real one leaves the details out when a reply gets too long.
    public bool CutsDetails { get; set; }

    /// A task that never ends is a service that never answers. The usual one connects.
    public Func<Request, Task<Reply>> Connect { get; set; } = null!;
    public Func<Task<Reply>> Disconnect { get; set; } = null!;

    /// The request that `Disconnect` answers.
    public Request? Ending { get; private set; }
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

    /// While the pipe opens, once.
    public Action? Opening { get; set; }

    /// Up to 1.9.2-beta.4 it did not know `Request.After`, and as any service refuses what it does not know.
    public bool IsOlder { get; set; }

    public async Task<Reply> Send(Request request, Func<bool>? isUnwanted = null)
    {
        static string? Text(byte[]? bytes) => bytes == null ? null : Encoding.UTF8.GetString(bytes);
        if (request.Op == "connect")
        {
            var opening = Opening;
            Opening = null;
            opening?.Invoke();
        }
        // As `PipeService`.
        if (isUnwanted?.Invoke() == true) throw new ServiceFailure(null, mayHaveSent: false);
        All.Add(new(request.Op, Text(request.Config), Text(request.Username), Text(request.Secret), request.OneTime, time.GetUtcNow(), request));
        if (request is { Op: "disconnect", SessionId: null }) Interlocked.Increment(ref NamelessEnds);
        if (request.Op == "connect")
        {
            current = request.ProfileId;
            // The app always gives one, and never the same again.
            if (request.SessionId is not { Length: 32 } name || Sessions.Any(session => session.SessionId == name) || ended.Values.Any(end => end.SessionId == name)) return new("bad_request");
            if (request.After != null && IsOlder) return new("bad_request");
            if (request.After is { } after && after != (ended.GetValueOrDefault(request.ProfileId!)?.SessionId ?? "")) return new(ConnectCodes.EndedSince);
            // One that a check has made before any app was there.
            if (sessions.FindIndex(session => session.ProfileId == null) is >= 0 and var at) sessions[at] = sessions[at] with { ProfileId = current };
            asked[request.ProfileId!] = name;
        }
        Reply result;
        try
        {
            result = await (request.Op switch
            {
                "connect" => Begin(request),
                "disconnect" => End(request),
                _ => Looked(request.All == true)
            });
        }
        finally { if (request.Op == "connect") asked.Remove(request.ProfileId!); }
        if (request.Op == "connect" && result.Code == "connected")
        {
            since = time.GetUtcNow();
            // The one of a check that has not said when.
            if (Of(request.ProfileId!) is { } made) result = Put(made with { Code = "connected", SessionId = request.SessionId, Since = result.Since ?? made.Since ?? since });
            result = result with { Since = result.Since ?? since, ProfileId = request.ProfileId, SessionId = request.SessionId };
        }
        // As it comes out of the pipe: what the service leaves out must not be missed.
        return Frame.Parse<Reply>(Encoding.UTF8.GetBytes(Frame.ToJson(result)));
    }

    /// Set for a service that has not looked at the profile yet: nobody hears of the connection then.
    public bool BeginsLate { get; set; }

    private async Task<Reply> Begin(Request request)
    {
        var going = Connect(request);
        if (going.IsCompleted || BeginsLate || request.ProfileId is not { } id || Of(id) != null) return await going;
        var name = Put(new("connecting", ProfileId: id, SessionId: request.SessionId)).SessionId;
        try { return await going; }
        finally { sessions.RemoveAll(session => session.SessionId == name && session.Code == "connecting"); }
    }

    private async Task<Reply> Looked(bool all)
    {
        var reply = await (AnswersStatus?.Invoke() ?? Task.FromResult(Status));
        if (reply.Code is "not_a_member" or "busy" or "membership_unknown" or "restricted_client") return reply;
        var isThere = reply.Code is "connected" or "connecting";
        // The real one says it also beside a connection.
        if (isThere && AnswersStatus == null) reply = reply with { LastEnd = reply.LastEnd ?? last.LastEnd };
        if (isThere) reply = reply with { ProfileId = reply.ProfileId ?? current, SessionId = reply.SessionId ?? $"{reply.ProfileId} {reply.Since?.UtcTicks}" };
        if (!all || reply.Sessions != null) return reply;
        var ends = reply.LastEnd is { } end && (ended.GetValueOrDefault(end.ProfileId) is not { } own || own with { Detail = null, SessionId = null } != end) ? ended.Values.Where(other => other.ProfileId != end.ProfileId).Append(end) : ended.Values;
        return reply with { KnowsAfter = IsOlder || AnswersStatus != null ? null : true, Sessions = !isThere ? [] : AnswersStatus == null ? [.. sessions] : [reply], Ends = [.. ends.Select(end => CutsDetails ? end with { Detail = null } : end)] };
    }

    private async Task<Reply> End(Request request)
    {
        if (request.SessionId is { } meant && (await Looked(all: true)).Sessions?.Any(session => session.SessionId == meant) != true) return new("not_connected");
        // What a check answers itself has names of its own.
        Ending = sessions.Exists(session => session.SessionId == request.SessionId) ? request : request with { SessionId = null };
        return await Disconnect();
    }

    public void Reset()
    {
        // Nobody waits for them any more.
        sessions.RemoveAll(session => session.Code == "connecting");
        Connect = request =>
        {
            if (request.ProfileId is { } id && Of(id) != null) return Task.FromResult(new Reply("already_connected"));
            if (sessions.Count >= Limit) return Task.FromResult(new Reply("too_many_connections"));
            return Task.FromResult(Put(Connected with { ProfileId = request.ProfileId, SessionId = request.SessionId, Since = time.GetUtcNow(), Tunnel = Tunnels.GetValueOrDefault(request.ProfileId ?? "", Connected.Tunnel!) }));
        };
        Disconnect = () =>
        {
            var had = sessions.Where(session => session.Code == "connected" && (Ending!.SessionId is not { } meant || session.SessionId == meant)).ToList();
            foreach (var session in had)
                if (session.ProfileId is { } id) End(id, Reasons.Requested);
            if (sessions.Count == 0) last = new("not_connected");
            return Task.FromResult(new Reply(had.Count > 0 ? "disconnected" : "not_connected"));
        };
        AnswersStatus = null;
    }

    /// What each profile gets, if not that of `Connected`.
    public Dictionary<string, TunnelInfo> Tunnels { get; } = [];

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

    /// How often something was shown in the place of the window, and whether it still is.
    public int UpdatesShown { get; private set; }
    public bool ShowsUpdate { get; private set; }

    /// Set while the other program takes its time.
    public TaskCompletionSource? DrawsUpdate { get; set; }

    public Task ShowUpdate()
    {
        (UpdatesShown, ShowsUpdate) = (UpdatesShown + 1, true);
        return DrawsUpdate?.Task ?? Task.CompletedTask;
    }

    public void HideUpdate() => ShowsUpdate = false;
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

/// The service with its setup, and what Windows says about the others on this PC.
internal sealed class FakeInstaller(FakeUpdateFolder folder) : IUpdateInstaller
{
    public bool IsInstalled { get; set; } = true;
    public bool HasDesktop { get; set; } = true;
    public bool HasConnection { get; set; }

    public LastUpdate? Last { get; set; }
    public LastUpdate? Updated { get; set; }
    public ReleaseVersion? Unfinished { get; set; }
    public bool IsOpenElsewhere { get; set; }

    /// Usually it is so far at once.
    public bool WaitsForApp { get; set; } = true;

    /// Of the service, one after the other, and the last one again and again. Null: it does not run.
    public Queue<Reply?> Replies { get; } = new([new(UpdateCodes.Started)]);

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
