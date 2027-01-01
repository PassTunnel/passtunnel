using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the connector tells the rest of the app.
public interface IConnectorEvents
{
    /// <param name="tunnel">What the connection has, if the service said it.</param>
    void CameUp(ProfileState profile, TunnelInfo? tunnel);

    /// Right before that, if this app has signed in with what the user has confirmed.
    /// <param name="secrets">They are wiped right after this.</param>
    void SignedIn(ProfileState profile, StoredProfile stored, OpenedSecrets secrets) { }
    void Failed(ProfileState profile, Failure failure, bool wasUp);

    /// A try to make a lost connection again has sent nothing, because it is no time for it.
    void Postponed(ProfileState profile);

    /// The connection of this profile is over, and there is another one that this app did not make.
    void Replaced(ProfileState profile);
    void ServiceSeen(ServiceState state);

    /// How the last connection of each profile ended, as far as the service knows.
    void Ended(IReadOnlyCollection<SessionEnd> last);

    /// Everything the service has of this user, whoever asked for it, if nothing has begun or ended here since.
    void Seen(Reply reply);
}

/// Connects, watches and disconnects, each profile by itself. Everything runs on the thread of the window; between two `await`s nothing
/// else can come in between.
///
/// The service can have a connection for each profile. So whatever it says is looked up by the profile, and an end is only asked for by the
/// name of the one connection (`Reply.SessionId`): a request without it would end all of them. The app itself makes the name of one that it asks for.
/// So it always knows which connection, and which end, is its own. One of another program is shown, and never made again.
///
/// A one-time code is written down as used before the service gets it, and only taken back when the service says that it was not sent.
/// Nothing is tried again here: that is up to the user, or to `Reconnector` for a connection that was lost.
///
/// The app and the command line each have one of these, in processes of their own, and know of each other's connections by `SessionRecord`. When both begin
/// with the same profile, the service takes one and refuses the other before it looks at the sign-in, and that one then follows what is there.
/// <param name="conflict">Why a profile cannot be beside the connections in this reply to `status`, if that is certain before the service tries.</param>
/// <param name="log">Null for one that only ends connections.</param>
/// <param name="open">`Confirmation.Open`. Null for one that only ends connections.</param>
/// <param name="isCancelled">Whether nobody wants a connection any more, although `Stop` was not called yet. Asked right before a sign-in goes out, on another
/// thread.</param>
public sealed class Connector(
    IService service, ProfileStore store, Library library, UsedCodes used, IFiles files, TimeProvider time, Func<bool> waitsForFreshCode,
    IConnectorEvents events, Func<bool> hasMoved, Func<ProfileState, Reply, Failure?> conflict, ActivityLog? log,
    Func<StoredProfile, CancellationToken, Task<OpenedSecrets>>? open, Func<bool>? isCancelled = null)
{
    /// Longer than `PipeClient` waits, which is longer than the service takes.
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(95), DisconnectLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2), Retry = TimeSpan.FromMilliseconds(250);

    /// One connect, from the click until nothing of it is left.
    private sealed class Attempt(ProfileState profile, string? code = null)
    {
        private TaskCompletionSource stop = new();

        public ProfileState Profile => profile;
        public Task Stopped => stop.Task;
        public bool IsStopped => stop.Task.IsCompleted;

        /// Set while somebody waits for the end: true when it is over, false when the service did not confirm it.
        public TaskCompletionSource<bool>? Stopping { get; private set; }

        /// The user wanted the end, also if the service did not confirm it at once.
        public bool IsUnwanted { get; set; }

        /// The only session that may end. Null: the one that this app shows.
        public string? Meant { get; set; }

        /// The name of the connection. Another one never gets the same.
        public string Session { get; set; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

        /// It was so at some time, or this app does not know. Then its end is never followed by another connect.
        public bool WasUnwanted { get; set; }

        /// As in `SessionRecord`.
        public int? Drops { get; set; }

        /// The app, or the command line, has made it in another process, and writes down there how that goes. What comes after that is this one's.
        public bool IsOthers { get; set; }

        /// Nobody clicked: it makes a lost connection again. Then it takes no risk that a user could take. Says whether it may begin at this moment.
        public Func<bool>? MayBegin { get; init; }
        public bool IsAutomatic => MayBegin != null;

        /// It was no time to begin, so nothing was sent.
        public bool IsPostponed { get; set; }

        /// Since when somebody wants this connection, or this app knows of it. Null for one that begins by itself: that is still the one before.
        public DateTimeOffset? Since { get; set; }
        public Connection.Up? Up { get; set; }
        public long? CodeEnd { get; set; }
        public DateTimeOffset SentAt { get; set; }

        /// When the service says that it ended.
        public DateTimeOffset? EndedAt { get; set; }
        public int? SecondsLeft { get; set; }

        /// What the user typed for this connect alone.
        public byte[]? Password { get; init; }
        public string? Code { get; private set; } = code;

        /// For a protected profile, what the user has confirmed: once for all that this attempt does.
        public OpenedSecrets? Opened { get; set; }

        private readonly TaskCompletionSource slept = new();
        private long seenAt;

        /// Over when the PC has slept since the user has confirmed.
        public Task Slept => slept.Task;

        /// When this process has run the last time, for `HasSlept`. Another thread reads it too.
        public long SeenAt { get => Volatile.Read(ref seenAt); set => Volatile.Write(ref seenAt, value); }

        /// Nothing that was opened is needed any more.
        public bool IsClosed { get; private set; }

        private readonly CancellationTokenSource unwanted = new();

        /// For a question that is open.
        public CancellationToken Cancelled => unwanted.Token;

        /// As soon as it cannot be needed any more, however the connect goes on.
        public void Forget()
        {
            SecretBytes.Wipe(Password);
            Code = null;
        }

        public void Close()
        {
            Opened?.Dispose();
            Opened = null;
            IsClosed = true;
        }

        /// What the user has confirmed counts no more.
        public void Sleep()
        {
            Close();
            // Last, because the attempt goes on at once.
            slept.TrySetResult();
        }

        /// Whether this has a record on the disk.
        public bool HasRecord { get; set; }

        /// What the disk has says something else.
        public bool IsUnsaved { get; set; }

        /// Whether the server has the sign-in, or may have it.
        public bool IsSent { get; set; }

        /// `Request.After`, for one that nobody asked for. Null if the service does not know it.
        public string? After { get; set; }

        public Task<bool> RequestStop()
        {
            if (Stopping != null) return Stopping.Task;
            IsUnwanted = true;
            var stopping = Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (profile.IsActive) profile.Connection = new Connection.Disconnecting();
            // Last, because the attempt goes on at once.
            stop.SetResult();
            unwanted.Cancel();
            return stopping.Task;
        }

        /// There is a connection to watch again.
        /// <param name="isOver">Whether the one that was to end has ended, and this is another one.</param>
        public void GoOn(bool isOver)
        {
            stop = new();
            var stopping = Stopping;
            (Stopping, Meant) = (null, null);
            if (profile.IsDisconnecting) profile.Connection = (Connection?)Up ?? new Connection.Connecting();
            stopping?.SetResult(isOver);
        }

        /// From here on it is about another connection, which this process did not make.
        /// <param name="record">Of the command line, or of the app, if one of them has. Without it nobody has said anything about this connection.</param>
        public void Replace(string session, SessionRecord? record, DateTimeOffset now)
        {
            Since = now;
            (Session, Up, SentAt, EndedAt, SecondsLeft, Drops) = (session, null, When(record), null, null, record?.Drops);
            (IsSent, IsUnwanted, WasUnwanted, IsOthers) = (true, false, record is null or { IsUnwanted: true }, record != null);
        }

        public static DateTimeOffset When(SessionRecord? record) => record is { SentAt: var sent } && sent != default ? sent.ToLocalTime() : default;
    }

    /// <param name="IsOld">Something has begun or ended here since it was asked for. So a connection in it can be over.</param>
    private sealed record Answer(Reply? Reply, ServiceFailure? Failure = null, bool IsOld = false);

    private readonly List<Attempt> attempts = [];

    /// Connections that no profile belongs to, while they are being ended.
    private readonly HashSet<string> clearing = [];

    /// The names of the connections that this app has asked for, or went on with after a new start.
    private readonly HashSet<string> own = [];

    /// Those of them whose sign-in this very process has sent.
    private readonly HashSet<string> signedIn = [];

    /// Those of them whose sign-in the server has, or may have. True when the service has said so itself.
    private readonly Dictionary<string, bool> atServer = [];

    /// How the last connection of each profile ended, with the number of the question that was the last one before the answer.
    private readonly Dictionary<string, (SessionEnd End, int Asked)> ends = [];
    private int asked;

    /// Whether anything goes on, or whether it does for one profile.
    public bool IsBusy => attempts.Count > 0;
    public bool Has(ProfileState profile) => Find(profile) != null;

    /// What the user sees of this profile now and can agree to end: the same as long as it is the same connection. Null when there is none.
    public string? HeldBy(ProfileState profile) => Find(profile)?.Session;
    private Attempt? Find(ProfileState profile) => attempts.Find(attempt => attempt.Profile == profile);

    /// Whether the server has the sign-in of this connection, or may have it, as far as this process has sent it.
    public bool MayHaveSent(string session) => atServer.ContainsKey(session);

    /// The same, and nobody has to guess.
    public bool HasSent(string session) => atServer.GetValueOrDefault(session);

    /// Changes with each attempt that begins or ends.
    private int changes;

    /// Whether what goes on with this profile is no newer than this. What the app does by itself never is.
    public bool HasSince(ProfileState profile, DateTimeOffset at) => Find(profile) is { } attempt && (attempt.Since is not { } since || since <= at);

    /// How often somebody has begun a connection of a profile, here or elsewhere. What the app makes again by itself does not count.
    private readonly Dictionary<ProfileState, int> begun = [];

    private void CountBegun(ProfileState profile) => begun[profile] = begun.GetValueOrDefault(profile) + 1;

    private void Begin(Attempt attempt)
    {
        if (!attempt.IsAutomatic)
        {
            attempt.Since = time.GetUtcNow();
            CountBegun(attempt.Profile);
        }
        attempts.Add(attempt);
        changes++;
    }

    private void Finish(Attempt attempt)
    {
        attempts.Remove(attempt);
        changes++;
    }

    /// <param name="password">What the user typed, for a profile that asks for it. So is <paramref name="code"/>.</param>
    /// <param name="instead">Those that have to be over before. The user has agreed to that.</param>
    /// <param name="looks">Not by what the user has seen, but by what the service has right before the sign-in: a connection that is there is taken as it is.</param>
    /// <param name="begins">Called when nothing more is asked, and before anything is ended or sent, with those that end.</param>
    public void Connect(
        ProfileState profile, string? password = null, string? code = null, IReadOnlyList<ProfileState>? instead = null, bool looks = false,
        Action<IReadOnlyList<ProfileState>>? begins = null)
    {
        if (Has(profile) || store.Find(profile.Id) is not { IsAccount: false } stored) return;
        var attempt = new Attempt(profile, code) { Password = password == null ? null : SecretBytes.From(password) };
        Begin(attempt);
        profile.NotSet = [];
        profile.Connection = new Connection.Connecting();
        _ = Run(attempt, async () =>
        {
            var others = (instead ?? []).Where(other => other != profile).ToList();
            IReadOnlyDictionary<ProfileState, string>? meant = null;
            if (stored.IsProtected)
            {
                // That can take minutes. The user has only agreed to the end of what there is now, and of what the app itself makes of it meanwhile.
                // One that somebody has begun since is not that, also when it was lost again by now.
                var seen = others.ToDictionary(other => other, other => begun.GetValueOrDefault(other));
                await Confirm(attempt, stored);
                others.RemoveAll(other => begun.GetValueOrDefault(other) != seen[other]);
                meant = others.Where(Has).ToDictionary(other => other, other => HeldBy(other)!);
            }
            begins?.Invoke(others);
            var stillUp = await StopAll(meant?.Keys ?? others.AsEnumerable(), meant);
            if (stillUp.Count > 0) return new Failure(FailureKind.Other, Reason: Texts.ActivityStillUp + ".");
            // One of them can have been replaced by another connection, which goes on.
            if (instead is { Count: > 0 } && (await Status()).Reply is { } reply && conflict(profile, reply) is { } reason) return reason;
            return looks ? await Begin(attempt, stored) : await Make(attempt, stored);
        });
    }

    /// Windows Hello asks, once, and only says that it is PassTunnel. So the profile says where the password goes.
    private async Task Confirm(Attempt attempt, StoredProfile stored)
    {
        attempt.Profile.Connection = new Connection.Confirming(ServersOf(store, library, stored));
        _ = Watch(attempt);
        try { attempt.Opened = await open!(stored, attempt.Cancelled); }
        catch (NotConfirmed) when (attempt.IsStopped) { }
        if (attempt.IsStopped) throw new OperationCanceledException();
        Opened(attempt);
        attempt.Profile.Connection = new Connection.Connecting();
    }

    /// An attempt with something confirmed notes each second that this process runs. If it did not for longer than this, the PC has slept. Windows does not
    /// always say so, and never to a command.
    private static readonly TimeSpan Standstill = TimeSpan.FromSeconds(10);

    private async Task Watch(Attempt attempt)
    {
        for (attempt.SeenAt = time.GetTimestamp(); !attempt.IsClosed; attempt.SeenAt = time.GetTimestamp())
        {
            await Task.Delay(TimeSpan.FromSeconds(1), time);
            if (attempt.Opened != null && HasSlept(attempt)) attempt.Sleep();
        }
    }

    /// Since the user has confirmed. On any thread.
    private bool HasSlept(Attempt attempt) => attempt.Slept.IsCompleted || time.GetElapsedTime(attempt.SeenAt) > Standstill;

    /// The PC falls asleep, or has slept. Somebody else can sit in front of it then, so what the user has confirmed before is not sent any more, and not kept.
    /// A sign-in that is out goes on.
    public void Sleeps()
    {
        foreach (var attempt in attempts.Where(attempt => attempt.Opened != null).ToList()) attempt.Sleep();
    }

    /// What the user has confirmed.
    /// <exception cref="NotConfirmed"/>
    private OpenedSecrets Opened(Attempt attempt)
    {
        if (HasSlept(attempt)) attempt.Sleep();
        return attempt.Opened ?? throw new NotConfirmed(Refusal.Slept);
    }

    /// From the configuration itself, which the encrypted password belongs to. What the file says beside it, anybody can have changed.
    public static string ServersOf(ProfileStore store, Library library, StoredProfile stored)
    {
        var config = store.Config(stored);
        try
        {
            using var report = library.Review(config, null);
            return report.Servers.Count > 1 ? string.Format(Texts.ServerAndMore, report.Server, report.Servers.Count - 1)
                : report.Servers.Count == 1 ? report.Server : throw new InvalidDataException("no server");
        }
        finally { SecretBytes.Wipe(config); }
    }

    /// Makes a connection again that was lost, for a profile that asks for nothing. From what the service has now: a connection that is there is taken as
    /// it is, and never ended.
    /// <param name="mayBegin">Asked right before anything is sent.</param>
    /// <param name="drops">How often in a row it did not hold.</param>
    /// <param name="opened">For a protected profile. Wiped here.</param>
    /// <returns>Whether it began. What came of it, the events say.</returns>
    public bool Reconnect(ProfileState profile, Func<bool> mayBegin, int drops, OpenedSecrets? opened = null)
    {
        if (Has(profile) || store.Find(profile.Id) is not { Reconnects: true } stored || stored.IsProtected && opened == null)
        {
            opened?.Dispose();
            return false;
        }
        var attempt = new Attempt(profile) { MayBegin = mayBegin, Drops = drops, Opened = opened };
        Begin(attempt);
        if (opened != null) _ = Watch(attempt);
        profile.NotSet = [];
        profile.Connection = new Connection.Connecting();
        _ = Run(attempt, () => Begin(attempt, stored));
        return true;
    }

    private async Task<Failure?> Begin(Attempt attempt, StoredProfile stored)
    {
        while (true)
        {
            var (isOver, failure) = await Look(attempt, stored, attempt.IsAutomatic);
            if (isOver) return failure;
            if (attempt is { MayBegin: { } mayBegin })
            {
                // The command line can have changed it since this try began. Then the next one goes by what is there now.
                if (!mayBegin() || store.IsAsRead(stored) == false)
                {
                    attempt.IsPostponed = true;
                    return null;
                }
                if (stored.CodeSecret != null && used.IsInDoubt(time.GetUtcNow())) return new Failure(FailureKind.Other, Stopped: StopReason.CodesInDoubt);
            }
            var getting = stored.AsksCode ? Task.FromResult<Fresh?>(null) : FreshCode(attempt, stored);
            var isNow = getting.IsCompleted;
            var code = await getting;
            // A wait can take minutes, in which anything can happen. So the service is asked again: nothing is waited for between its answer and the sign-in.
            if (isNow) return await Make(attempt, stored, code);
        }
    }

    /// Whether there is a connection already, or a reason to make none. Then the second value is how it ended.
    /// <param name="byItself">Nobody wants this very sign-in, so what has happened meanwhile counts too.</param>
    private async Task<(bool, Failure?)> Look(Attempt attempt, StoredProfile stored, bool byItself)
    {
        var asking = Status();
        await Task.WhenAny(asking, attempt.Stopped);
        if (attempt.IsStopped) throw new OperationCanceledException();
        var answer = await asking;
        if (answer.Reply is not { } reply) return (true, Failures.Explain(answer.Failure!, sent: false));
        if (TunnelStatus.SessionOf(stored.Id, reply) is { } there) return (true, await Follow(attempt, there));
        attempt.After = attempt.IsAutomatic && reply.KnowsAfter == true ? TunnelStatus.EndOf(stored.Id, reply)?.SessionId ?? "" : null;
        // From this very answer, before a sign-in is spent: what the window shows can be older.
        var news = (byItself ? Meanwhile(attempt.Profile, reply) : null) ?? conflict(attempt.Profile, reply);
        return (news != null, attempt.IsAutomatic || news == null ? news : news with { Stopped = null });
    }

    /// Why no sign-in may follow by itself, if there is a reason. The service only remembers the last end of each profile. If that is not one of this app's,
    /// another program has tried to connect since the connection was lost. Nobody knows what came before that one, so it does not matter how it ended.
    ///
    /// The command line is another program too, until its connection is up: a sign-in of it that was refused counts like any other, also while its record
    /// is still there.
    public Failure? Meanwhile(ProfileState profile, Reply reply)
    {
        // Without `LastEnd` it is a service that has just started, or the program did not say which profile it was.
        var isUnnamed = reply is { Sessions: [], LastEnd: null } && (reply.SignInSent || reply.Code == "sign_in_refused");
        var last = TunnelStatus.EndOf(profile.Id, reply);
        if (!isUnnamed && (last == null || last.SessionId is { } name && (signedIn.Contains(name) || last.ConnectMilliseconds != null && IsOwn(name)))) return null;
        var (code, isSent, wasUp) = isUnnamed ? (reply.Code, reply.SignInSent, false) : (last!.Code, last.SignInSent, last.ConnectMilliseconds != null);
        if (code == "sign_in_refused") return new(FailureKind.SignInRejected, true);
        if (wasUp) return new(FailureKind.Dropped, true, Failures.Explain(last!)!.Why, Stopped: StopReason.NotLost);
        return isSent ? new(FailureKind.Other, true) : new(FailureKind.Dropped, Reason: Texts.DetailOther, Stopped: StopReason.Unwanted);
    }

    /// Whether PassTunnel has made it: this process, the command line, or the app before it was started again.
    public bool IsOwn(string session) => own.Contains(session) || SessionRecord.Load(files).Any(record => record.Session == session);

    /// <param name="meant">`Reply.SessionId`, when no other connection may end.</param>
    /// <returns>True when it is over, false when the service did not confirm it: then the connection may still be up.</returns>
    public Task<bool> Stop(ProfileState profile, string? meant = null)
    {
        if (Find(profile) is not { } attempt) return Task.FromResult(true);
        // Whoever wants the end of any does not have to wait for somebody who wants only that of one.
        attempt.Meant = attempt.Stopping == null || meant == null ? meant : attempt.Meant;
        attempt.WasUnwanted = true;
        // First, because the file can take a while, and what is not sent by then never is.
        var stopping = attempt.RequestStop();
        // Before there is an answer: the app can end before that. Unless there was one at once.
        if (attempts.Contains(attempt) && attempt.HasRecord) Save(attempt);
        return stopping;
    }

    /// All at once.
    /// <returns>Those of which the service did not confirm the end.</returns>
    public async Task<IReadOnlyList<ProfileState>> StopAll(IEnumerable<ProfileState> profiles, IReadOnlyDictionary<ProfileState, string>? meant = null)
    {
        // One after the other is only what it waits for: everything here stays on the thread of the window.
        var stopping = profiles.Select(profile => (Profile: profile, IsOver: Stop(profile, meant?[profile]))).ToList();
        var stillUp = new List<ProfileState>();
        foreach (var (profile, isOver) in stopping)
            if (!await isOver) stillUp.Add(profile);
        return stillUp;
    }

    /// It has held for a while.
    public void Held(ProfileState profile)
    {
        if (Find(profile) is not { Drops: not null } attempt) return;
        attempt.Drops = null;
        if (attempt.HasRecord) Save(attempt);
    }

    /// Goes on with a connection that is there: from before the app started, or made by the command line or another program since.
    /// <param name="session">What the service says of it.</param>
    /// <param name="isNew">The app has asked before, so it has come since.</param>
    /// <returns>`Drops` of its record.</returns>
    public int? Adopt(ProfileState profile, Reply session, bool isNew = false)
    {
        if (Has(profile)) return null;
        var record = SessionRecord.Find(files, profile.Id, session.SessionId);
        if (record != null) own.Add(record.Session!);
        // Without a record nobody knows whether the user still wants it.
        var attempt = new Attempt(profile)
        {
            Session = session.SessionId ?? "", SentAt = Attempt.When(record), IsSent = true, HasRecord = true,
            WasUnwanted = record is null or { IsUnwanted: true }, Drops = record?.Drops, IsOthers = record != null
        };
        Begin(attempt);
        profile.Connection = new Connection.Connecting();
        profile.Log(time.GetLocalNow(), !isNew ? Texts.ActivityFound : record != null ? Texts.ActivityCommand : Texts.ActivityTaken);
        _ = Run(attempt, () => Follow(attempt, session));
        return attempt.Drops;
    }

    /// Ends a connection of this user that no profile belongs to.
    public async Task Clear(string session)
    {
        if (!clearing.Add(session)) return;
        await Ask(new Request("disconnect", SessionId: session), DisconnectLimit);
        clearing.Remove(session);
    }

    public async Task<(ServiceState State, Reply? Reply, bool IsOld)> Check()
    {
        var answer = await Status();
        return (answer.Failure == null ? ServiceState.Ready : answer.Failure.State ?? ServiceState.NotRunning, answer.Reply, answer.IsOld);
    }

    /// The seconds until a fresh code.
    public void Tick()
    {
        foreach (var attempt in attempts)
            if (attempt is { CodeEnd: { } end, IsStopped: false }) attempt.Profile.Connection = Waiting(end);
    }

    private Connection.WaitingForCode Waiting(long end) =>
        new(Math.Max(1, (int)Math.Ceiling(end - time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0)));

    // MARK: one attempt

    /// `work` gives why it ended, or null when the user wanted it.
    private async Task Run(Attempt attempt, Func<Task<Failure?>> work)
    {
        Failure? failure;
        try { failure = await work(); }
        catch (OperationCanceledException) when (attempt.IsStopped) { failure = null; }
        catch (CryptographicException) { failure = new(FailureKind.Unreadable, attempt.IsSent); }
        catch (NotConfirmed e)
        {
            failure = new(
                FailureKind.NotConfirmed, attempt.IsSent, Stopped: attempt.IsAutomatic ? StopReason.NeedsConfirmation : null, Word: e.Detail, Refused: e.Why);
        }
        // The kind only: a message could have something of the profile in it.
        catch (Exception e) { failure = new(FailureKind.Other, attempt.IsSent, string.Format(Texts.ReasonInternal, e.GetType().Name) + "."); }
        attempt.Close();
        if (attempt is { IsPostponed: true, IsStopped: false })
        {
            Finish(attempt);
            // It can have sent one before, which the service did not take.
            if (attempt.HasRecord) Forget(attempt);
            events.Postponed(attempt.Profile);
            return;
        }
        // Another process can have been asked for the end, and this one has not heard of it.
        attempt.WasUnwanted |= attempt.HasRecord && SessionRecord.Find(files, attempt.Profile.Id, attempt.Session) is { IsUnwanted: true };
        if (attempt.IsUnwanted) failure = null;
        else if (attempt.WasUnwanted && failure is { IsTemporary: true })
            failure = failure with { IsTemporary = false, Stopped = store.Find(attempt.Profile.Id) is { Reconnects: true } ? StopReason.Unwanted : null };
        attempt.Forget();

        Finish(attempt);
        // An attempt that has sent nothing has none, and what is there is then of a connection that this app has lost.
        if (attempt.HasRecord) Forget(attempt);
        var profile = attempt.Profile;
        profile.NotSet = [];
        // Who says no to Windows knows that, and nothing has failed.
        profile.Connection = failure is null or { Refused: Refusal.Cancelled } ? new Connection.None() : new Connection.Failed(failure);
        var (text, tone) = Describe(failure);
        var end = EndOf(attempt);
        profile.Log(end, text, tone);
        // `Reconnector` writes down the end of one that was lost, with what it does about it.
        if (failure == null ? attempt.Up != null || !attempt.IsOthers : attempt.Up == null && !attempt.IsOthers && failure.Refused == null)
            log?.Add(profile.Id, failure == null ? ActivityEvent.Ended(attempt.Up != null) : ActivityEvent.Failed(failure), end);
        attempt.Stopping?.TrySetResult(true);
        if (failure != null) events.Failed(profile, failure, attempt.Up != null);
    }

    /// The service's time: the app can learn of it much later, when the PC wakes up. The list stays in its order.
    private DateTimeOffset EndOf(Attempt attempt)
    {
        var now = time.GetLocalNow();
        if (attempt.EndedAt is not { } end || end >= now) return now;
        return attempt.Profile.Activity is [.., { At: var last }] && last > end ? last < now ? last : now : TimeZoneInfo.ConvertTime(end, time.LocalTimeZone);
    }

    private static (string, Tone) Describe(Failure? failure) => failure?.Kind switch
    {
        null => (Texts.ActivityDisconnected, Tone.Normal),
        FailureKind.SignInRejected => (Texts.ActivityRejected, Tone.Bad),
        FailureKind.SignInExpired => (Texts.ActivityExpired, Tone.Waiting),
        FailureKind.Unreachable => (Texts.ActivityNoAnswer, Tone.Bad),
        FailureKind.ServiceNotRunning => (Texts.ActivityNoService, Tone.Bad),
        FailureKind.NoAccess => (Texts.ActivityAccess, Tone.Bad),
        FailureKind.InUse => (Texts.ActivityInUse, Tone.Waiting),
        FailureKind.Conflict => (Texts.ActivityConflict, Tone.Waiting),
        FailureKind.ProfileRefused => (Texts.ActivityRefused, Tone.Bad),
        FailureKind.Unreadable => (Texts.ActivityUnreadable, Tone.Bad),
        FailureKind.NotConfirmed when failure.Refused == Refusal.Cancelled => (Texts.HelloCancelled, Tone.Normal),
        FailureKind.NotConfirmed => (FailureCard.WhyRefused(failure.Refused!.Value), Tone.Bad),
        FailureKind.Dropped => (string.Format(Texts.ActivityDropped, failure.Reason ?? Texts.ActivityNoService), Tone.Bad),
        _ => (Texts.ActivityFailed, Tone.Bad)
    };

    /// <param name="ready">From one that has waited for its code before.</param>
    private async Task<Failure?> Make(Attempt attempt, StoredProfile stored, Fresh? ready = null)
    {
        if (attempt.IsStopped) throw new OperationCanceledException();
        attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnecting, stored.Server, stored.Transport));
        var (answer, refusal) = await SignIn(attempt, stored, ready);
        // The app, or the command line, has just sent this very code. So there can be a connection by now, and there will be another code.
        if (answer == null && refusal == null) return await Begin(attempt, stored);
        attempt.Forget();
        if (refusal != null) return refusal;
        if (answer!.Reply is not { } reply)
        {
            // Nothing may be left that nobody knows of.
            if (answer.Failure!.MayHaveSent && !attempt.IsAutomatic) await End(attempt);
            else if (answer.Failure.MayHaveSent && await Find(stored) is { } found) return await Follow(attempt, found);
            // The app does not know a code that the user types next, so it cannot wait for another one.
            return Failures.Explain(answer.Failure, attempt.IsSent, stored.AsksCode ? Texts.ReasonNoReplyAsks : null);
        }
        if (reply.Code == "connected")
        {
            // While the service was still looking at the profile, whoever has deleted it was told that there is no connection. This one knows better.
            for (var i = 0; i < 5 && store.IsGone(stored); i++)
            {
                if (i > 0) await Task.WhenAny(attempt.Stopped, Task.Delay(Poll, time));
                if ((await Disconnect(attempt)).IsOver) return new Failure(FailureKind.Other, attempt.IsSent, Texts.ProfileGoneEnded);
                // Then it is shown as long as it is there, and never made again.
                attempt.WasUnwanted = true;
            }
            if (attempt.Opened is { } opened && !HasSlept(attempt)) events.SignedIn(attempt.Profile, stored, opened);
            attempt.Close();
            ShowUp(attempt, reply);
            return await Follow(attempt, null);
        }
        // Another program has tried it since this one has looked, and nothing was sent. Whatever came of that decides whether another sign-in may follow.
        if (reply.Code == ConnectCodes.EndedSince) return await Begin(attempt, stored);
        // Made by another program, or by this app before it lost it. Nobody has agreed to its end, and it is what the user wants. This sign-in was not looked
        // at, let alone sent. If that one has ended since, no other follows by itself.
        if (reply.Code == ConnectCodes.AlreadyConnected && await Look(attempt, stored, byItself: true) is (true, var failure)) return failure;
        return Failures.Explain(reply, attempt.IsSent, wasUp: false, attempt.SecondsLeft, other: NameOf(reply.Detail));
    }

    /// With a conflict the service names the profile of the other connection.
    private string? NameOf(string? profile) => profile == null ? null : store.Find(profile)?.Name;

    /// Asks for the end of this one connection, and of no other. The code is `not_connected` when it is gone, also if there is another one of this
    /// profile by now: nobody has agreed to the end of that.
    private Task<Answer> End(Attempt attempt) => Ask(new Request("disconnect", SessionId: attempt.Meant ?? attempt.Session), DisconnectLimit);

    /// The connection of the profile is this one. If it is not the one before, somebody else has made it.
    /// <returns>Whether it is another one.</returns>
    private bool See(Attempt attempt, Reply session)
    {
        if (session.SessionId == attempt.Session) return false;
        var record = SessionRecord.Find(files, attempt.Profile.Id, session.SessionId);
        if (record != null) own.Add(record.Session!);
        var text = attempt.Up == null ? Texts.ActivityTaken : record != null ? Texts.ActivityCommand : Texts.ActivityReplaced;
        // The service has one connection for each profile, so that one is over.
        if (attempt.HasRecord) Forget(attempt);
        attempt.Replace(session.SessionId ?? "", record, time.GetUtcNow());
        CountBegun(attempt.Profile);
        events.Replaced(attempt.Profile);
        Save(attempt);
        attempt.Profile.NotSet = [];
        attempt.Profile.Connection = new Connection.Connecting();
        attempt.Profile.Log(time.GetLocalNow(), text);
        return true;
    }

    /// What the service has after a connect that got no reply. It may be that it only begins, so it is asked more than once.
    private async Task<Reply?> Find(StoredProfile stored)
    {
        for (var i = 0; i < 3; i++)
        {
            if (i > 0) await Task.Delay(Poll, time);
            var answer = await Status();
            if (answer.Reply is { } reply && TunnelStatus.SessionOf(stored.Id, reply) is { } there) return there;
            if (answer.Failure?.State is not null) return null;
        }
        return null;
    }

    /// Waits for a code that may be sent, and gives the service all it needs. The second value is why it did not come to that. Neither: somebody else
    /// was faster with this code.
    private async Task<(Answer?, Failure?)> SignIn(Attempt attempt, StoredProfile stored, Fresh? ready)
    {
        var profile = attempt.Profile;
        var code = ready ?? (attempt.IsAutomatic || !stored.SignsIn || stored.AsksCode ? null : await FreshCode(attempt, stored));
        // Another profile with the same secret can have waited for the same code, and been faster. One that has looked at the service since it waited does not wait
        // here again: it would have to look once more.
        while (code != null && used.IsUsed(code.Secret, code.Code))
        {
            if (ready != null) return (null, null);
            code = await FreshCode(attempt, stored);
        }
        // Nothing waits from here until the request goes out. The user may have cancelled while a lost connection was ended.
        if (attempt.IsStopped) throw new OperationCanceledException();
        // What was changed meanwhile holds from the next connect on. But nobody connects one that was deleted, and what Windows Hello protects only goes where
        // the user has seen it go. A try to connect again begins once more, with what there is now.
        var isAsRead = store.IsAsRead(stored);
        if (isAsRead == null) return (null, new Failure(FailureKind.Other, Reason: Texts.ProfileGone));
        if (stored.IsProtected && isAsRead == false) return attempt.IsAutomatic ? (null, null) : throw new NotConfirmed(Refusal.Changed);
        var isStill = stored.IsProtected ? store.Watch(stored) : null;
        byte[]? config = null, password = null, secret = null, userName = null;
        string? sent = null;
        try
        {
            config = store.Config(stored);
            if (stored.SignsIn)
            {
                // `AppState.Connect` has asked for what is missing here.
                password = stored.AsksPassword ? SecretBytes.Copy(attempt.Password ?? throw new InvalidOperationException("no password was asked for"))
                    : (stored.IsProtected ? Copy(Opened(attempt).Password) : store.Password(stored)) ?? throw new CryptographicException();
                sent = stored.AsksCode ? attempt.Code ?? throw new InvalidOperationException("no code was asked for") : code?.Code.Current;
                secret = library.Compose(password, sent, stored.Delivery, stored.Template);
                userName = SecretBytes.From(stored.UserName);
            }
            if (code != null)
            {
                try
                {
                    if (!used.Add(code.Secret, code.Code, attempt.IsAutomatic)) return (null, null);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    return (null, new Failure(FailureKind.Other, Reason: Texts.ReasonCannotRemember));
                }
            }
            attempt.SentAt = time.GetLocalNow();
            attempt.SecondsLeft = code == null ? null : (int)Math.Ceiling(code.Code.SecondsLeft(attempt.SentAt));
            // In doubt it was sent: whatever goes wrong from here on, only the service's word changes that.
            attempt.IsSent = stored.SignsIn;
            own.Add(attempt.Session);
            signedIn.Add(attempt.Session);
            if (attempt.IsSent) atServer[attempt.Session] = false;
            Save(attempt);
            profile.Connection = new Connection.Connecting();
            log?.Add(profile.Id, ActivityEvent.Connecting(stored.Server, stored.Transport));
            if (stored.SignsIn)
            {
                profile.Log(attempt.SentAt, Sending(stored, code?.Code.Current, attempt.SecondsLeft));
                log?.Add(profile.Id, ActivityEvent.Sending(stored, code != null || stored.AsksCode, attempt.SecondsLeft));
            }

            var isGone = false;
            Refusal? refused = null;
            var answer = await Send(
                attempt, new Request("connect", config, userName, secret, stored.SignsIn ? code != null || stored.AsksCode : null, profile.Id, SessionId: attempt.Session, After: attempt.After),
                () =>
                {
                    if (isGone = store.IsGone(stored)) return true;
                    if (isStill != null) refused = !isStill() ? Refusal.Changed : HasSlept(attempt) ? Refusal.Slept : null;
                    return refused != null;
                });
            if (answer.Reply is { } said) answer = answer with { Reply = Echo.Without(said, password, sent, secret) };
            attempt.IsSent = stored.SignsIn && (answer.Failure?.MayHaveSent ?? (answer.Reply!.SignInSent || answer.Reply.Code == "connected"));
            if (!attempt.IsSent) atServer.Remove(attempt.Session);
            else if (answer.Reply != null) atServer[attempt.Session] = true;
            if (code != null && !attempt.IsSent)
            {
                try { used.Remove(code.Secret, code.Code); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { /* Then it counts as sent. */ }
            }
            if (refused is { } why) return why == Refusal.Changed && attempt.IsAutomatic ? (null, null) : throw new NotConfirmed(why);
            return isGone ? (null, new Failure(FailureKind.Other, Reason: Texts.ProfileGone)) : (answer, null);
        }
        finally
        {
            foreach (var value in new[] { config, password, secret, userName }) SecretBytes.Wipe(value);
        }
    }

    private static byte[]? Copy(byte[]? secret) => secret == null ? null : SecretBytes.Copy(secret);

    /// Of a code that the user typed, not even a part.
    private static string Sending(StoredProfile stored, string? code, int? secondsLeft) => code == null
        ? string.Format(Texts.ActivitySending, stored.UserName, stored.AsksCode ? "••••••••+••• •••" : "••••••••")
        : string.Format(Texts.ActivitySendingCode, stored.UserName, "••••••••+" + CodeState.Half(code), secondsLeft);

    private sealed record Fresh(string Secret, CodeMoment Code);

    /// Null for a profile without codes. A code that may have been sent is never given again, and one that is about to run out only if the
    /// user wants it so. (A profile that should have codes and has no secret is damaged, see `ProfileStore.Read`.)
    private async Task<Fresh?> FreshCode(Attempt attempt, StoredProfile stored)
    {
        if (!stored.SignsIn) return null;
        for (var hasSaid = false; ; hasSaid = true)
        {
            if (attempt.IsStopped) throw new OperationCanceledException();
            var now = time.GetUtcNow();
            if ((stored.IsProtected ? Copy(Opened(attempt).CodeSecret) : store.CodeSecret(stored)) is not { } secret) return null;
            Fresh fresh;
            try { fresh = new(UsedCodes.NameOf(secret), library.Codes(secret, stored.Codes, now)); }
            finally { SecretBytes.Wipe(secret); }

            var left = fresh.Code.SecondsLeft(now);
            var isUsed = used.IsUsed(fresh.Secret, fresh.Code);
            var isEnding = (attempt.IsAutomatic || waitsForFreshCode()) && stored.Codes.Period > CodeState.FewSeconds && left <= CodeState.FewSeconds;
            if (!isUsed && !isEnding) return fresh;

            attempt.CodeEnd = fresh.Code.End;
            attempt.Profile.Connection = Waiting(fresh.Code.End);
            var half = CodeState.Half(fresh.Code.Current);
            if (!hasSaid)
            {
                attempt.Profile.Log(
                    time.GetLocalNow(), isUsed ? string.Format(Texts.ActivityUsed, half) : string.Format(Texts.ActivityWaiting, half, (int)Math.Ceiling(left)),
                    Tone.Waiting);
                log?.Add(stored.Id, ActivityEvent.WaitingForCode(isUsed, (int)Math.Ceiling(left)));
            }
            await Task.WhenAny(attempt.Stopped, attempt.Slept, Task.Delay(TimeSpan.FromSeconds(Math.Max(0, left) + 0.25), time));
            attempt.CodeEnd = null;
        }
    }

    /// Asks for the connection. When the user no longer wants it, it is ended, and the reply is still waited for: it says whether the
    /// code was sent.
    /// <param name="isGone">Whether nobody may connect this profile any more. Asked on another thread.</param>
    private async Task<Answer> Send(Attempt attempt, Request connect, Func<bool> isGone)
    {
        // This thread hears of Ctrl-C only after what it is doing, and that can have waited for a file of the app. Opening the pipe can take a while, too. In
        // that time `passtunnel rm` can have deleted the profile, and have found no connection of it.
        var isUnwanted = false;
        var asking = Ask(connect, ConnectLimit, () => (isUnwanted = attempt.IsStopped || isCancelled?.Invoke() == true) || isGone());
        await Task.WhenAny(asking, attempt.Stopped);
        while (!asking.IsCompleted)
        {
            // The service may still be looking at the profile. Then there is nothing to end yet.
            if ((await End(attempt)).Reply?.Code is null or "not_connected") await Task.WhenAny(asking, Task.Delay(Retry, time));
            else await asking;
        }
        var answer = await asking;
        if (isUnwanted) _ = attempt.RequestStop();
        return answer;
    }

    /// Looks after a connection until it ends.
    /// <param name="found">For one that the app only finds: what the service said of it.</param>
    private async Task<Failure?> Follow(Attempt attempt, Reply? found)
    {
        // Nothing is sent for it from here on.
        attempt.Close();
        var silent = 0;
        var start = time.GetTimestamp();
        while (true)
        {
            if (found == null) await Task.WhenAny(attempt.Stopped, Task.Delay(Poll, time));
            if (attempt.IsStopped)
            {
                var (isOver, other) = await Disconnect(attempt);
                if (isOver && other == null) return null;
                if (other != null)
                {
                    if (See(attempt, other)) start = time.GetTimestamp();
                    attempt.GoOn(isOver: true);
                    found = other;
                }
            }

            // Until it can be written down. The app can start again at any moment, and would take it for one that somebody wants.
            if (attempt is { WasUnwanted: true, IsUnsaved: true }) Save(attempt);
            Answer? answer = null;
            var session = found ?? ((answer = await Status()).Reply is { } reply ? TunnelStatus.SessionOf(attempt.Profile.Id, reply) : null);
            found = null;
            if (session != null)
            {
                silent = 0;
                // The one before has ended between two looks. If its end was wanted, that is done, and nobody meant this one, unless it was named.
                if (See(attempt, session))
                {
                    start = time.GetTimestamp();
                    if (attempt.IsStopped && attempt.Meant != attempt.Session) attempt.GoOn(isOver: true);
                }
                if (session.Code != "connected" || attempt.IsStopped) continue;
                if (attempt.Up == null) ShowUp(attempt, session);
                // It outlived the wish to end it. If it ends now, that is news.
                attempt.IsUnwanted = false;
            }
            else if (answer!.Reply is { } all)
            {
                var last = TunnelStatus.EndOf(attempt.Profile.Id, all);
                if (last != null && last.SessionId != attempt.Session)
                {
                    // Another one has come and gone since, and the service only has the end of that. So nobody knows whether this one was lost.
                    attempt.WasUnwanted = true;
                    return new Failure(FailureKind.Dropped, attempt.IsSent, Texts.DetailOther, IsTemporary: true);
                }
                attempt.EndedAt = last?.At;
                // Beside other connections the reply itself is about one of those, and so is its detail.
                var detail = last?.Detail ?? (all.Sessions is [] && last == all.LastEnd ? all.Detail : null);
                var end = last == null ? new Reply("disconnected") : new Reply(last.Code, detail, last.SignInSent, Reason: last.Reason, LastEnd: last);
                // Of one that never came up, the service knows whether the sign-in was sent. Whoever only waited for it does not.
                var isSent = attempt.Up == null && last != null ? last.SignInSent : attempt.IsSent;
                var failure = Failures.Explain(Echo.WithoutServer(end), isSent, attempt.Up != null, attempt.SecondsLeft, hasMoved(), NameOf(end.Detail));
                // That is for the user to read. No other sign-in follows from it by itself.
                return attempt.Up == null && attempt.IsSent ? failure with { IsTemporary = false } : failure;
            }
            // The service ends the connection of a user who was removed from the group, but does not answer that user any more.
            else if (answer.Failure!.State == ServiceState.NoAccess)
                return new Failure(attempt.Up == null ? FailureKind.NoAccess : FailureKind.Dropped, attempt.IsSent, Texts.Detail_not_a_member);
            // Without the service there is no connection: OpenVPN ends with it. Twice, because it could just be starting again.
            else if (answer.Failure!.State is ServiceState.NotRunning or ServiceState.NotInstalled)
            {
                if (++silent < 2) continue;
                return new Failure(
                    attempt.Up == null ? FailureKind.ServiceNotRunning : FailureKind.Dropped, attempt.IsSent, Texts.NoServiceLong,
                    IsTemporary: attempt.Up != null && answer.Failure.State == ServiceState.NotRunning);
            }
            // It does not say anything about it. A connect of this process does not wait longer for its reply either. One that is up goes on until the service says
            // more.
            else if (attempt.Up == null && time.GetElapsedTime(start) >= ConnectLimit)
            {
                // It can still come up. Whoever has made it wants to know then that it is his.
                if (attempt.IsOthers) attempt.HasRecord = false;
                return Failures.Explain(answer.Failure, attempt.IsSent);
            }
        }
    }

    /// Whether it is over, and the connection that has taken its place, if there is one.
    private async Task<(bool IsOver, Reply? Other)> Disconnect(Attempt attempt)
    {
        var answer = await End(attempt);
        // The reply is what ended the session, whatever that was. These are the ones that do not speak of its end.
        var isOver = answer.Reply is { } reply ? reply.Code is not ("bad_request" or "unidentified_client" or "busy" or "connecting" or "connected")
            : answer.Failure!.State is ServiceState.NotRunning or ServiceState.NotInstalled or ServiceState.NoAccess;
        if (isOver)
            return (true, answer.Reply?.Code == "not_connected" && (await Status()).Reply is { } now ? TunnelStatus.SessionOf(attempt.Profile.Id, now) : null);
        attempt.Profile.Log(time.GetLocalNow(), Texts.ActivityStillUp, Tone.Bad);
        attempt.GoOn(isOver: false);
        return (false, null);
    }

    private void ShowUp(Attempt attempt, Reply reply)
    {
        var since = (reply.Since ?? time.GetUtcNow()).ToLocalTime();
        var tunnel = reply.Tunnel;
        attempt.Up = new Connection.Up(
            since, attempt.SentAt == default ? null : attempt.SentAt, tunnel?.Address ?? Texts.NotReported, tunnel?.Routes, tunnel?.DnsServers, tunnel?.DnsDomains ?? [],
            reply.ConnectMilliseconds);
        Save(attempt);
        attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnected, attempt.Up.Address), Tone.Good);
        if (!attempt.IsOthers) log?.Add(attempt.Profile.Id, ActivityEvent.Connected(tunnel?.Address));
        // Somebody may already want the end.
        if (attempt.IsStopped) return;
        attempt.Profile.NotSet = reply.LeftOut ?? [];
        attempt.Profile.Connection = attempt.Up;
        events.CameUp(attempt.Profile, tunnel);
    }

    private void Save(Attempt attempt)
    {
        attempt.HasRecord = true;
        attempt.IsUnsaved = !new SessionRecord(attempt.Profile.Id, attempt.Session, attempt.SentAt, attempt.WasUnwanted, attempt.Drops).Save(files, isUp: attempt.Up != null);
    }

    private void Forget(Attempt attempt) => SessionRecord.Forget(files, attempt.Profile.Id, attempt.Session, isUnwanted: attempt is { WasUnwanted: true, IsUnsaved: true });

    /// A service that does not answer at all must not hold up the app for ever.
    private Task<Answer> Ask(Request request, TimeSpan limit, Func<bool>? isUnwanted = null) => Ask(() => service.Send(request, isUnwanted).WaitAsync(limit, time));

    private Task<Answer>? asking, askingNext;

    /// One question at a time, for all who want to know: a user may only have a few requests open at once, and each connect takes one for as long as it
    /// lasts. Whoever comes while one is under way gets the answer to the next: the state can have changed since it was sent.
    private Task<Answer> Status()
    {
        if (asking is not { IsCompleted: false } now) return asking = AskStatus();
        return askingNext ??= Next();

        async Task<Answer> Next()
        {
            await now;
            askingNext = null;
            return await (asking = AskStatus());
        }
    }

    private async Task<Answer> AskStatus()
    {
        var (number, before) = (++asked, changes);
        var answer = await Ask(() => TunnelStatus.Read(service, time));
        if (answer.Reply is not { } reply) return answer;
        // Not over what a disconnect has said since this was asked.
        var told = (reply.Ends ?? []).DistinctBy(end => end.ProfileId).ToDictionary(end => end.ProfileId);
        foreach (var (id, _) in ends.Where(end => end.Value.Asked < number && !told.ContainsKey(end.Key)).ToList()) ends.Remove(id);
        foreach (var (id, end) in told)
            if (!ends.TryGetValue(id, out var older) || older.Asked < number) ends[id] = (end, number);
        events.Ended([.. ends.Values.Select(end => end.End)]);
        if (before != changes) return answer with { IsOld = true };
        events.Seen(reply);
        return answer;
    }

    private async Task<Answer> Ask(Func<Task<Reply>> send)
    {
        Answer answer;
        try { answer = new(await send()); }
        catch (ServiceFailure failure) { answer = new(null, failure); }
        catch (Exception) { answer = new(null, new ServiceFailure(null, mayHaveSent: true)); }
        if (answer.Reply is { Sessions: null, LastEnd: { } last })
        {
            ends[last.ProfileId] = (last, asked);
            events.Ended([.. ends.Values.Select(end => end.End)]);
        }
        if (answer.Failure == null) events.ServiceSeen(ServiceState.Ready);
        else if (answer.Failure.State is { } state) events.ServiceSeen(state);
        return answer;
    }
}
