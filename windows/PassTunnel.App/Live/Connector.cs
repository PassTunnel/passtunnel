using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the connector tells the rest of the app.
public interface IConnectorEvents
{
    /// <param name="tunnel">What the connection has, if the service said it.</param>
    void CameUp(ProfileState profile, TunnelInfo? tunnel);
    void Failed(ProfileState profile, Failure failure, bool wasUp);

    /// A try to make a lost connection again has sent nothing, because it is no time for it.
    void Postponed(ProfileState profile);

    /// The connection of this profile is over, and there is another one that this app did not make.
    void Replaced(ProfileState profile);

    /// The connection of this profile ends now for another one, as the user has agreed. It is not made again either.
    void Ends(ProfileState profile);

    /// Nothing was done for this one: a connection that was to end for it is another one by now, and nobody has agreed to the end of that.
    void AskAgain(ProfileState profile);
    void ServiceSeen(ServiceState state);

    /// How the last connection of each profile ended, as far as the service knows.
    void Ended(IReadOnlyCollection<SessionEnd> last);

    /// Everything the service has of this user, whoever asked for it, if nothing has begun or ended here since.
    void Seen(Reply reply);

    /// The server asks for something that only the user can answer.
    /// <param name="gone">Nobody needs the answer any more.</param>
    /// <returns>The code, or an empty text if the app makes it. Null when the user gives up.</returns>
    Task<string?> AskCode(ProfileState profile, CodeRequest request, CancellationToken gone);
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
/// <param name="conflict">Why a profile cannot be beside the connections in this reply to `status`, if that is certain before the service tries. Those that end
/// for it do not count, each with the name that `HeldBy` had.</param>
public sealed partial class Connector(
    IService service, ISignInPrograms programs, ProfileStore store, Library library, UsedCodes used, IFiles files, TimeProvider time, Func<bool> waitsForFreshCode,
    IConnectorEvents events, Func<bool> hasMoved, Func<ProfileState, Reply, IReadOnlyCollection<(ProfileState Other, string? Held)>, Failure?> conflict)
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

        /// Nobody clicked: it makes a lost connection again. Then it takes no risk that a user could take. Says whether it may begin at this moment.
        public Func<bool>? MayBegin { get; init; }
        public bool IsAutomatic => MayBegin != null;

        /// It was no time to begin, so nothing was sent.
        public bool IsPostponed { get; set; }
        public Connection.Up? Up { get; set; }
        public long? CodeEnd { get; set; }
        public DateTimeOffset SentAt { get; set; }

        /// When the service says that it ended.
        public DateTimeOffset? EndedAt { get; set; }
        public int? SecondsLeft { get; set; }

        /// What the user typed for this connect alone.
        public byte[]? Password { get; init; }
        public string? Code { get; private set; } = code;

        /// As soon as it cannot be needed any more, however the connect goes on.
        public void Forget()
        {
            SecretBytes.Wipe(Password);
            Code = null;
        }

        /// Whether the record on disk is this one's.
        public bool HasRecord { get; set; }

        /// Whether the server has the sign-in, or may have it.
        public bool IsSent { get; set; }

        /// Nothing was sent, because the code was no good any more when the program for the sign-in had started.
        public bool IsLate { get; set; }

        /// It still looks whether it can come up. So it has sent and ended nothing, may give up, and is not in the way of one that is further.
        public bool IsLooking { get; set; }

        /// `IConnectorEvents.AskAgain`.
        public bool AsksAgain { get; set; }

        /// As in `SessionRecord`.
        public SignInTarget? Target { get; set; }
        public bool IsEdited { get; set; }

        public Task<bool> RequestStop()
        {
            if (Stopping != null) return Stopping.Task;
            IsUnwanted = true;
            var stopping = Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (profile.IsActive) profile.Connection = new Connection.Disconnecting();
            // Last, because the attempt goes on at once.
            stop.SetResult();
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

        /// From here on it is about another connection, which this app did not make and nobody has said anything about.
        public void Replace(string session)
        {
            (Session, Up, SentAt, EndedAt, SecondsLeft, Drops, Target, IsEdited) = (session, null, default, null, null, null, null, false);
            (IsSent, IsUnwanted, WasUnwanted) = (true, false, true);
        }
    }

    /// <param name="IsOld">Something has begun or ended here since it was asked for. So a connection in it can be over.</param>
    private sealed record Answer(Reply? Reply, ServiceFailure? Failure = null, bool IsOld = false);

    private readonly List<Attempt> attempts = [];
    private readonly Dictionary<string, SessionRecord> records = SessionRecord.Load(files);

    /// Connections that no profile belongs to, while they are being ended.
    private readonly HashSet<string> clearing = [];

    /// The names of the connections that this app has asked for, or went on with after a new start.
    private readonly HashSet<string> own = [];

    /// How the last connection of each profile ended, with the number of the question that was the last one before the answer.
    private readonly Dictionary<string, (SessionEnd End, int Asked)> ends = [];
    private int asked;

    /// Whether anything goes on, or whether it does for one profile.
    public bool IsBusy => attempts.Count > 0;
    public bool Has(ProfileState profile) => Find(profile) != null;

    /// What the user sees of this profile now and can agree to end: the same as long as it is the same connection. Null when there is none.
    public string? HeldBy(ProfileState profile) => Find(profile)?.Session;
    public bool IsLooking(ProfileState profile) => Find(profile) is { IsLooking: true };
    private Attempt? Find(ProfileState profile) => attempts.Find(attempt => attempt.Profile == profile);

    /// Changes with each attempt that begins or ends.
    private int changes;

    private void Begin(Attempt attempt)
    {
        attempts.Add(attempt);
        changes++;
    }

    private void Finish(Attempt attempt)
    {
        attempts.Remove(attempt);
        changes++;
    }

    /// So many of one user at the same time, of all kinds together (`TunnelAdapter.Most` of the service).
    public const int MaxConnections = 4;

    /// The connections of this user that no profile here belongs to, when the service was asked last.
    private int strangers;

    /// The service hears of a Cisco AnyConnect connection only after the sign-in. If this app took the last place with another connection meanwhile, that
    /// sign-in would be for nothing. So the app keeps it.
    private bool IsLastPlaceKept(Attempt attempt) =>
        !attempt.Profile.IsAnyConnect && attempts.Exists(other => other is { Up: null, IsStopped: false } && other.Profile.IsAnyConnect)
        && attempts.Count(other => other != attempt && !other.IsStopped) + strangers >= MaxConnections;

    /// What the page and an editor say of a Cisco AnyConnect connection that begins now.
    private static void Show(ProfileState profile, StoredProfile stored)
    {
        (profile.NotSet, profile.ServerWords, profile.InUse, profile.IsEdited) = ([], [], stored.IsAnyConnect ? stored.Target : null, false);
        profile.Connection = new Connection.Connecting();
    }

    /// The profile was saved with another sign-in than the one that its connection has.
    public void Edited(ProfileState profile)
    {
        if (Find(profile) is not { Target: not null } attempt) return;
        attempt.IsEdited = profile.IsEdited = true;
        if (attempt.HasRecord) Save(attempt);
    }

    /// <param name="password">What the user typed, for a profile that asks for it. So is <paramref name="code"/>.</param>
    /// <param name="instead">Those that have to be over before, each with the name of its connection (`HeldBy`). The user has agreed to the end of these, and
    /// of no other that a profile has by then.</param>
    public void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<(ProfileState Other, string? Held)>? instead = null)
    {
        if (Has(profile) || store.Find(profile.Id) is not { IsAccount: false } stored) return;
        var attempt = new Attempt(profile, code) { Password = password == null ? null : SecretBytes.From(password), Target = stored.IsAnyConnect ? stored.Target : null, IsLooking = true };
        Begin(attempt);
        Show(profile, stored);
        var ending = (instead ?? []).Where(other => other.Other != profile).ToList();
        _ = Run(attempt, async () =>
        {
            if (stored.IsAnyConnect)
            {
                if (HostNames.Problem(stored.Host) is { } problem) return new Failure(FailureKind.WrongServerName, Reason: problem);
                // Nothing ends for a connection that cannot come up. Another one of the profiles in `ending` is only seen here.
                var (there, reason) = await LookAhead(attempt, stored, ending);
                if (ending.Exists(IsReplaced))
                {
                    attempt.AsksAgain = true;
                    return null;
                }
                if (there != null) return await Follow(attempt, there);
                if (reason != null) return reason;
                attempt.IsLooking = false;
            }
            // Nothing waits between the look and this, or for OpenVPN between the user's answer and this. So they are still the ones that the user means, and each
            // is ended by its name.
            foreach (var (other, _) in ending) events.Ends(other);
            var stillUp = await StopAll(ending.Select(other => other.Other));
            if (stillUp.Count > 0) return new Failure(FailureKind.Other, Reason: Texts.ActivityStillUp + ".");
            if (stored.IsAnyConnect)
            {
                if (!ending.Exists(IsReplaced)) return await MakeAnyConnect(attempt, stored);
                attempt.AsksAgain = true;
                return null;
            }
            // One of them can have been replaced by another connection, which goes on.
            if (ending.Count > 0 && (await Status()).Reply is { } reply && conflict(profile, reply, []) is { } inTheWay) return inTheWay;
            // What is known of the connections of other programs can be old. Without an answer nobody knows better, and the place stays kept.
            if (IsLastPlaceKept(attempt))
            {
                if ((await Status()).Failure is { } silence) return Failures.Explain(silence, sent: false);
                if (IsLastPlaceKept(attempt)) return Failures.TooMany();
            }
            return await Make(attempt, stored);
        });
    }

    /// Whether the profile has another connection than the one that the user has agreed to end.
    private bool IsReplaced((ProfileState Other, string? Held) agreed) => HeldBy(agreed.Other) is { } now && now != agreed.Held;

    /// Makes a connection again that was lost, for a profile that asks for nothing. From what the service has now: a connection that is there is taken as
    /// it is, and never ended.
    /// <param name="mayBegin">Asked right before anything is sent.</param>
    /// <param name="drops">How often in a row it did not hold.</param>
    /// <returns>Whether it began. What came of it, the events say.</returns>
    public bool Reconnect(ProfileState profile, Func<bool> mayBegin, int drops)
    {
        if (Has(profile) || store.Find(profile.Id) is not { Reconnects: true } stored) return false;
        var attempt = new Attempt(profile) { MayBegin = mayBegin, Drops = drops, Target = stored.IsAnyConnect ? stored.Target : null, IsLooking = true };
        Begin(attempt);
        Show(profile, stored);
        _ = Run(attempt, async () =>
        {
            while (true)
            {
                var (isOver, failure) = await Look(attempt, stored);
                if (isOver) return failure;
                if (stored.IsAnyConnect && BesideAnyConnect(attempt) is { } rival) return rival;
                // With the last place kept for a sign-in that goes on, it can wait. Then the service decides.
                if (attempt.IsPostponed || !attempt.MayBegin!() || IsLastPlaceKept(attempt))
                {
                    attempt.IsPostponed = true;
                    return null;
                }
                if (stored.CodeSecret != null && used.IsInDoubt(time.GetUtcNow())) return new Failure(FailureKind.Other, Stopped: StopReason.CodesInDoubt);
                // One that the server asks for is made when it does.
                var getting = stored.IsAnyConnect && !WaitsBefore(attempt, stored) ? Task.FromResult<Fresh?>(null) : FreshCode(attempt, stored);
                var isNow = getting.IsCompleted;
                var code = await getting;
                // A wait can take minutes, in which anything can happen. So the service is asked again: nothing is waited for between its answer and the sign-in.
                if (isNow) return stored.IsAnyConnect ? await MakeAnyConnect(attempt, stored) : await Make(attempt, stored, code);
            }
        });
        return true;
    }

    /// Whether there is a connection already, or a reason to make none. Then the second value is how it ended.
    private async Task<(bool, Failure?)> Look(Attempt attempt, StoredProfile stored)
    {
        var asking = Status();
        await Task.WhenAny(asking, attempt.Stopped);
        if (attempt.IsStopped) throw new OperationCanceledException();
        var answer = await asking;
        if (answer.Reply is not { } reply) return (true, Failures.Explain(answer.Failure!, sent: false));
        if (TunnelStatus.SessionOf(stored.Id, reply) is { } there) return (true, await Follow(attempt, there));
        // From this very answer, before a sign-in is spent: what the window shows can be older.
        var news = Meanwhile(attempt.Profile, reply) ?? conflict(attempt.Profile, reply, []);
        return (news != null, attempt.IsAutomatic || news == null ? news : news with { Stopped = null });
    }

    /// Why no sign-in may follow by itself, if there is a reason. The service only remembers the last end of each profile. If that is not one of this app's,
    /// another program has tried to connect since the connection was lost. Nobody knows what came before that one, so it does not matter how it ended.
    public Failure? Meanwhile(ProfileState profile, Reply reply)
    {
        // Without `LastEnd` it is a service that has just started, or the program did not say which profile it was.
        var isUnnamed = reply is { Sessions: [], LastEnd: null } && (reply.SignInSent || reply.Code == "sign_in_refused");
        var last = TunnelStatus.EndOf(profile.Id, reply);
        if (!isUnnamed && (last == null || last.SessionId is { } name && IsOwn(name))) return null;
        var (code, isSent, wasUp) = isUnnamed ? (reply.Code, reply.SignInSent, false) : (last!.Code, last.SignInSent, last.ConnectMilliseconds != null);
        if (code == "sign_in_refused") return new(FailureKind.SignInRejected, true);
        if (wasUp) return new(FailureKind.Dropped, true, Failures.Explain(last!)!.Why, Stopped: StopReason.NotLost);
        return isSent ? new(FailureKind.Other, true) : new(FailureKind.Dropped, Reason: Texts.DetailOther, Stopped: StopReason.Unwanted);
    }

    /// Whether this app has made it, also before it was started again.
    public bool IsOwn(string session) => own.Contains(session) || records.Values.Any(record => record.Session == session);

    /// <param name="meant">`Reply.SessionId`, when no other connection may end.</param>
    /// <returns>True when it is over, false when the service did not confirm it: then the connection may still be up.</returns>
    public Task<bool> Stop(ProfileState profile, string? meant = null)
    {
        if (Find(profile) is not { } attempt) return Task.FromResult(true);
        // Whoever wants the end of any does not have to wait for somebody who wants only that of one.
        attempt.Meant = attempt.Stopping == null || meant == null ? meant : attempt.Meant;
        attempt.WasUnwanted = true;
        // Before the service is asked: the app can end before there is an answer.
        if (attempt.HasRecord) Save(attempt);
        return attempt.RequestStop();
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

    /// Goes on with a connection that was up when the app started.
    /// <param name="session">What the service says of it.</param>
    /// <returns>`Drops` of its record.</returns>
    public int? Adopt(ProfileState profile, Reply session)
    {
        if (Has(profile)) return null;
        // The record of another connection says nothing about this one.
        if (records.GetValueOrDefault(profile.Id) is not { Session: { } known } record || known != session.SessionId) record = null;
        else own.Add(known);
        // Without a record nobody knows whether the user still wants it.
        var attempt = new Attempt(profile)
        {
            Session = session.SessionId ?? "", SentAt = record is { SentAt: var sent } && sent != default ? sent.ToLocalTime() : default, IsSent = true, HasRecord = true,
            WasUnwanted = record is null or { IsUnwanted: true }, Drops = record?.Drops, Target = profile.IsAnyConnect ? record?.Target : null, IsEdited = record?.IsEdited == true
        };
        Begin(attempt);
        (profile.InUse, profile.IsEdited) = (attempt.Target, attempt.IsEdited);
        profile.Connection = new Connection.Connecting();
        profile.Log(time.GetLocalNow(), Texts.ActivityFound);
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
        // The kind only: a message could have something of the profile in it.
        catch (Exception e) { failure = new(FailureKind.Other, attempt.IsSent, string.Format(Texts.ReasonInternal, e.GetType().Name) + "."); }
        if (attempt is { IsPostponed: true, IsStopped: false } or { AsksAgain: true, IsStopped: false })
        {
            attempt.Forget();
            Finish(attempt);
            (attempt.Profile.InUse, attempt.Profile.IsEdited) = (null, false);
            if (attempt.IsPostponed)
            {
                events.Postponed(attempt.Profile);
                return;
            }
            attempt.Profile.Connection = new Connection.None();
            events.AskAgain(attempt.Profile);
            return;
        }
        if (attempt.IsUnwanted) failure = null;
        else if (attempt.WasUnwanted && failure is { IsTemporary: true })
            failure = failure with { IsTemporary = false, Stopped = store.Find(attempt.Profile.Id) is { Reconnects: true } ? StopReason.Unwanted : null };
        attempt.Forget();

        Finish(attempt);
        // An attempt that has sent nothing has none, and what is there is then of a connection that this app has lost.
        if (attempt.HasRecord) Forget(attempt);
        var profile = attempt.Profile;
        profile.NotSet = [];
        if (profile.ServerInUse is { } server) failure = failure == null ? null : failure with { Server = server };
        (profile.InUse, profile.IsEdited) = (null, false);
        profile.Connection = failure == null ? new Connection.None() : new Connection.Failed(failure);
        var (text, tone) = Describe(failure);
        profile.Log(EndOf(attempt), text, tone);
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
        FailureKind.NotTrusted => (Texts.ActivityUntrusted, Tone.Bad),
        FailureKind.GroupNeeded or FailureKind.CodeWanted => (failure.Kind == FailureKind.GroupNeeded ? Texts.GroupLong : failure.IsUnclear ? Texts.UnclearLong : Texts.CodeWantedLong, Tone.Waiting),
        FailureKind.CodeTooLate => (Texts.CodeTooLateLong, Tone.Waiting),
        FailureKind.ClientCertificate => (Texts.ActivityCertificate, Tone.Bad),
        FailureKind.SingleSignOn or FailureKind.HostScan => (Texts.ActivityNotDone, Tone.Bad),
        FailureKind.Dropped => (string.Format(Texts.ActivityDropped, failure.Reason ?? Texts.ActivityNoService), Tone.Bad),
        _ => (Texts.ActivityFailed, Tone.Bad)
    };

    /// <param name="ready">For an automatic try, which has waited for its code before.</param>
    private async Task<Failure?> Make(Attempt attempt, StoredProfile stored, Fresh? ready = null)
    {
        attempt.IsLooking = false;
        if (attempt.IsStopped) throw new OperationCanceledException();
        attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnecting, stored.Server, stored.Transport));
        var (answer, refusal) = await SignIn(attempt, stored, ready);
        attempt.Forget();
        return refusal ?? await GoOn(attempt, stored, answer!);
    }

    /// From what the service says to a connect to the end of the connection.
    private async Task<Failure?> GoOn(Attempt attempt, StoredProfile stored, Answer answer)
    {
        if (answer.Reply is not { } reply)
        {
            // Nothing may be left that nobody knows of.
            if (answer.Failure!.MayHaveSent && !attempt.IsAutomatic) await End(attempt);
            else if (answer.Failure.MayHaveSent && await Find(stored) is { } found) return await Follow(attempt, found);
            // The app does not know a code that the user types next, so it cannot wait for another one.
            return Failures.Explain(answer.Failure, attempt.IsSent, stored.AsksCode ? Texts.ReasonNoReplyAsks : null);
        }
        if (reply.Code == "connected")
        {
            ShowUp(attempt, reply);
            return await Follow(attempt, null);
        }
        // Made by another program, or by this app before it lost it. Nobody has agreed to its end, and it is what the user wants. This sign-in was not looked
        // at, let alone sent. If that one has ended since, no other follows by itself.
        if (reply.Code == ConnectCodes.AlreadyConnected && await Look(attempt, stored) is (true, var failure)) return failure;
        return Failures.Explain(reply, attempt.IsSent, wasUp: false, attempt.SecondsLeft, other: NameOf(reply.Detail), isAnyConnect: stored.IsAnyConnect);
    }

    /// With a conflict the service names the profile of the other connection.
    private string? NameOf(string? profile) => profile == null ? null : store.Find(profile)?.Name;

    /// Asks for the end of this one connection, and of no other. The code is `not_connected` when it is gone, also if there is another one of this
    /// profile by now: nobody has agreed to the end of that.
    private Task<Answer> End(Attempt attempt) => Ask(new Request("disconnect", SessionId: attempt.Meant ?? attempt.Session), DisconnectLimit);

    /// The connection of the profile is this one. If it is not the one before, another program has made it.
    /// <returns>Whether it is another one.</returns>
    private bool See(Attempt attempt, Reply session)
    {
        if (session.SessionId == attempt.Session) return false;
        var text = attempt.Up == null ? Texts.ActivityTaken : Texts.ActivityReplaced;
        attempt.Replace(session.SessionId ?? "");
        events.Replaced(attempt.Profile);
        Save(attempt);
        (attempt.Profile.NotSet, attempt.Profile.InUse, attempt.Profile.IsEdited) = ([], null, false);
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

    /// Waits for a code that may be sent, and gives the service all it needs. The second value is why it did not come to that.
    private async Task<(Answer?, Failure?)> SignIn(Attempt attempt, StoredProfile stored, Fresh? ready)
    {
        var profile = attempt.Profile;
        var code = attempt.IsAutomatic ? ready : stored.SignsIn && !stored.AsksCode ? await FreshCode(attempt, stored) : null;
        // Another profile with the same secret can have waited for the same code, and been faster.
        while (!attempt.IsAutomatic && code != null && used.IsUsed(code.Secret, code.Code)) code = await FreshCode(attempt, stored);
        // Nothing waits from here until the request goes out. The user may have cancelled while a lost connection was ended.
        if (attempt.IsStopped) throw new OperationCanceledException();
        byte[]? config = null, password = null, secret = null, userName = null;
        string? sent = null;
        try
        {
            config = store.Config(stored);
            if (stored.SignsIn)
            {
                // `AppState.Connect` has asked for what is missing here.
                password = stored.AsksPassword ? SecretBytes.Copy(attempt.Password ?? throw new InvalidOperationException("no password was asked for"))
                    : store.Password(stored) ?? throw new CryptographicException();
                sent = stored.AsksCode ? attempt.Code ?? throw new InvalidOperationException("no code was asked for") : code?.Code.Current;
                secret = library.Compose(password, sent, stored.Delivery, stored.Template);
                userName = SecretBytes.From(stored.UserName);
            }
            if (code != null)
            {
                try { used.Add(code.Secret, code.Code); }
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
            Save(attempt);
            profile.Connection = new Connection.Connecting();
            if (stored.SignsIn) profile.Log(attempt.SentAt, Sending(stored, code?.Code.Current, attempt.SecondsLeft));

            var answer = await Send(attempt, new Request("connect", config, userName, secret, stored.SignsIn ? code != null || stored.AsksCode : null, profile.Id, SessionId: attempt.Session));
            if (answer.Reply is { } said) answer = answer with { Reply = Echo.Without(said, password, sent, secret) };
            attempt.IsSent = stored.SignsIn && (answer.Failure?.MayHaveSent ?? (answer.Reply!.SignInSent || answer.Reply.Code == "connected"));
            if (code != null && !attempt.IsSent)
            {
                try { used.Remove(code.Secret, code.Code); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { /* Then it counts as sent. */ }
            }
            return (answer, null);
        }
        finally
        {
            foreach (var value in new[] { config, password, secret, userName }) SecretBytes.Wipe(value);
        }
    }

    /// Of a code that the user typed, not even a part.
    private static string Sending(StoredProfile stored, string? code, int? secondsLeft) => code == null
        ? string.Format(Texts.ActivitySending, stored.UserName, stored.AsksCode ? "••••••••+••• •••" : "••••••••")
        : string.Format(Texts.ActivitySendingCode, stored.UserName, "••••••••+" + CodeState.Half(code), secondsLeft);

    private sealed record Fresh(string Secret, CodeMoment Code);

    /// The code of this moment, and what speaks against sending it. Null for a profile without codes.
    private (Fresh Code, double Left, bool IsUsed, bool IsEnding)? CodeNow(Attempt attempt, StoredProfile stored)
    {
        var now = time.GetUtcNow();
        if (store.CodeSecret(stored) is not { } secret) return null;
        Fresh fresh;
        try { fresh = new(UsedCodes.NameOf(secret), library.Codes(secret, stored.Codes, now)); }
        finally { SecretBytes.Wipe(secret); }
        var left = fresh.Code.SecondsLeft(now);
        return (fresh, left, used.IsUsed(fresh.Secret, fresh.Code), IsEnding(attempt, stored, left));
    }

    private bool IsEnding(Attempt attempt, StoredProfile stored, double left) =>
        (attempt.IsAutomatic || waitsForFreshCode()) && stored.Codes.Period > CodeState.FewSeconds && left <= CodeState.FewSeconds;

    /// Null for a profile without codes. A code that may have been sent is never given again, and one that is about to run out only if the
    /// user wants it so. (A profile that should have codes and has no secret is damaged, see `ProfileStore.Read`.)
    /// <param name="gone">Nobody waits for it any more.</param>
    private async Task<Fresh?> FreshCode(Attempt attempt, StoredProfile stored, CancellationToken gone = default)
    {
        if (!stored.SignsIn) return null;
        for (var hasSaid = false; ; hasSaid = true)
        {
            if (attempt.IsStopped) throw new OperationCanceledException();
            if (CodeNow(attempt, stored) is not var (fresh, left, isUsed, isEnding)) return null;
            if (!isUsed && !isEnding) return fresh;

            attempt.CodeEnd = fresh.Code.End;
            attempt.Profile.Connection = Waiting(fresh.Code.End);
            var half = CodeState.Half(fresh.Code.Current);
            if (!hasSaid)
                attempt.Profile.Log(
                    time.GetLocalNow(), isUsed ? string.Format(Texts.ActivityUsed, half) : string.Format(Texts.ActivityWaiting, half, (int)Math.Ceiling(left)),
                    Tone.Waiting);
            await Task.WhenAny(attempt.Stopped, Task.Delay(TimeSpan.FromSeconds(Math.Max(0, left) + 0.25), time, gone));
            attempt.CodeEnd = null;
            gone.ThrowIfCancellationRequested();
        }
    }

    /// Asks for the connection. When the user no longer wants it, it is ended, and the reply is still waited for: it says whether the
    /// code was sent.
    private async Task<Answer> Send(Attempt attempt, Request connect)
    {
        var asking = Ask(connect, ConnectLimit);
        await Task.WhenAny(asking, attempt.Stopped);
        while (!asking.IsCompleted)
        {
            // The service may still be looking at the profile. Then there is nothing to end yet.
            if ((await End(attempt)).Reply?.Code is null or "not_connected") await Task.WhenAny(asking, Task.Delay(Retry, time));
            else await asking;
        }
        return await asking;
    }

    /// Looks after a connection until it ends.
    /// <param name="found">For one that the app only finds: what the service said of it.</param>
    private async Task<Failure?> Follow(Attempt attempt, Reply? found)
    {
        attempt.IsLooking = false;
        var silent = 0;
        while (true)
        {
            if (found == null) await Task.WhenAny(attempt.Stopped, Task.Delay(Poll, time));
            if (attempt.IsStopped)
            {
                var (isOver, other) = await Disconnect(attempt);
                if (isOver && other == null) return null;
                if (other != null)
                {
                    See(attempt, other);
                    attempt.GoOn(isOver: true);
                    found = other;
                }
            }

            Answer? answer = null;
            var session = found ?? ((answer = await Status()).Reply is { } reply ? TunnelStatus.SessionOf(attempt.Profile.Id, reply) : null);
            found = null;
            if (session != null)
            {
                silent = 0;
                // The one before has ended between two looks. If its end was wanted, that is done, and nobody meant this one, unless it was named.
                if (See(attempt, session) && attempt.IsStopped && attempt.Meant != attempt.Session) attempt.GoOn(isOver: true);
                if (session.Code != "connected" || attempt.IsStopped) continue;
                if (attempt.Up == null) ShowUp(attempt, session);
                else ShowBreak(attempt, session.Reconnecting == true);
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
                var end = last == null ? new Reply("disconnected") : new Reply(last.Code, detail, last.SignInSent, Reason: last.Reason, LastEnd: last, Server: last.Server);
                var isAnyConnect = attempt.Profile.IsAnyConnect;
                if (isAnyConnect) end = WithoutSaved(end, attempt.Profile);
                return Failures.Explain(Echo.WithoutServer(end), attempt.IsSent, attempt.Up != null, attempt.SecondsLeft, hasMoved(), NameOf(end.Detail), isAnyConnect);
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
            reply.ConnectMilliseconds, tunnel?.Excluded, reply.Expires, reply.Reconnecting == true);
        Save(attempt);
        attempt.Profile.Log(time.GetLocalNow(), attempt.Up.IsBroken ? Texts.ActivityBroken : string.Format(Texts.ActivityConnected, attempt.Up.Address), attempt.Up.IsBroken ? Tone.Waiting : Tone.Good);
        // Somebody may already want the end.
        if (attempt.IsStopped) return;
        attempt.Profile.NotSet = reply.LeftOut ?? [];
        attempt.Profile.Connection = attempt.Up;
        events.CameUp(attempt.Profile, tunnel);
    }

    private void Save(Attempt attempt)
    {
        attempt.HasRecord = true;
        records[attempt.Profile.Id] = new(attempt.Profile.Id, attempt.Session, attempt.SentAt, attempt.WasUnwanted, attempt.Drops, attempt.Target, attempt.IsEdited);
        SaveRecords();
    }

    private void Forget(Attempt attempt)
    {
        if (records.Remove(attempt.Profile.Id)) SaveRecords();
    }

    private void SaveRecords()
    {
        try { SessionRecord.Save(files, records.Values); }
        catch (Exception)
        {
            // Only an app that starts again misses them. It must not take a connection for an earlier one.
            try { SessionRecord.Delete(files); }
            catch (Exception) { /* The next start asks the service before it believes a record. */ }
        }
    }

    /// A service that does not answer at all must not hold up the app for ever.
    private Task<Answer> Ask(Request request, TimeSpan limit) => Ask(() => service.Send(request).WaitAsync(limit, time));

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
        strangers = (reply.Sessions ?? []).Count(session => session.ProfileId is not { } id || store.Find(id) == null);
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
