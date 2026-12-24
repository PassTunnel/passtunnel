using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the connector tells the rest of the app.
public interface IConnectorEvents
{
    void CameUp(ProfileState profile);
    void Failed(ProfileState profile, Failure failure, bool wasUp);

    /// A try to make a lost connection again has sent nothing, because it is no time for it.
    void Postponed(ProfileState profile);
    void ServiceSeen(ServiceState state);

    /// How the last connection ended, whichever profile it was. Null if the service knows of none.
    void Ended(SessionEnd? last);
}

/// Connects, watches and disconnects, one profile at a time. Everything runs on the thread of the window; between two `await`s nothing
/// else can come in between.
///
/// A one-time code is written down as used before the service gets it, and only taken back when the service says that it was not sent.
/// Nothing is tried again here: that is up to the user, or to `Reconnector` for a connection that was lost.
public sealed class Connector(
    IService service, ProfileStore store, Library library, UsedCodes used, IFiles files, TimeProvider time, Func<bool> waitsForFreshCode,
    IConnectorEvents events, Func<bool> hasMoved)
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

        /// The only session that may end. Null: whichever the service has.
        public string? Meant { get; set; }

        /// It was so at some time, or this app does not know. Then its end is never followed by another connect.
        public bool WasUnwanted { get; set; }

        /// As in `SessionRecord`.
        public int? Drops { get; set; }
        public DateTimeOffset Since { get; set; }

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

        /// The connection may still be there, so it is watched again.
        public void GoOn()
        {
            stop = new();
            var stopping = Stopping;
            Stopping = null;
            stopping?.SetResult(false);
        }
    }

    private sealed record Answer(Reply? Reply, ServiceFailure? Failure = null);

    private readonly List<Attempt> attempts = [];
    private Task clearing = Task.CompletedTask;

    /// The last end that is this app's own, as the service told it. The service gives each a time, which only serves to tell one from another: a clock can
    /// be set back.
    private SessionEnd? known;

    public bool IsBusy => attempts.Count > 0;

    /// <param name="password">What the user typed, for a profile that asks for it. So is <paramref name="code"/>.</param>
    public void Connect(ProfileState profile, string? password = null, string? code = null)
    {
        if (attempts.Any(attempt => attempt.Profile == profile) || store.Find(profile.Id) is not { IsAccount: false } stored) return;
        var others = attempts.ToList();
        var attempt = new Attempt(profile, code) { Password = password == null ? null : SecretBytes.From(password) };
        attempts.Add(attempt);
        profile.NotSet = [];
        profile.Connection = new Connection.Connecting();
        _ = Run(attempt, async () =>
        {
            await clearing;
            // The user was asked before (`SwitchQuestion`). This holds however the connect came about.
            foreach (var other in others)
                if (!await Stop(other.Profile))
                    return new Failure(FailureKind.Other, Reason: Texts.ActivityStillUp + ".");
            return await Make(attempt, stored);
        });
    }

    /// Makes a connection again that was lost, for a profile that asks for nothing. From what the service has now: a connection that is there is taken as
    /// it is, and never ended.
    /// <param name="mayBegin">Asked right before anything is sent.</param>
    /// <param name="drops">How often in a row it did not hold.</param>
    /// <returns>Whether it began. What came of it, the events say.</returns>
    public bool Reconnect(ProfileState profile, Func<bool> mayBegin, int drops)
    {
        if (IsBusy || store.Find(profile.Id) is not { Reconnects: true } stored) return false;
        var attempt = new Attempt(profile) { MayBegin = mayBegin, Drops = drops };
        attempts.Add(attempt);
        profile.NotSet = [];
        profile.Connection = new Connection.Connecting();
        _ = Run(attempt, async () =>
        {
            await Task.WhenAny(clearing, attempt.Stopped);
            while (true)
            {
                var (isOver, failure) = await Look(attempt, stored);
                if (isOver) return failure;
                if (!attempt.MayBegin!())
                {
                    attempt.IsPostponed = true;
                    return null;
                }
                if (stored.CodeSecret != null && used.IsInDoubt(time.GetUtcNow())) return new Failure(FailureKind.Other, Stopped: StopReason.CodesInDoubt);
                var getting = FreshCode(attempt, stored);
                var isNow = getting.IsCompleted;
                var code = await getting;
                // A wait can take minutes, in which anything can happen. So the service is asked again: nothing is waited for between its answer and the sign-in.
                if (isNow) return await Make(attempt, stored, code);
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
        if (reply.Code is "connected" or "connecting")
        {
            if (reply.ProfileId != stored.Id) return (true, OtherConnection);
            attempt.IsSent = stored.SignsIn;
            return (true, await Follow(attempt, reply));
        }
        var news = Meanwhile(stored, reply);
        return (news != null, news);
    }

    /// The service only remembers the last end of this user. If that is not the one this app knows, another program has connected since the connection was
    /// lost. Then no sign-in follows by itself, unless it is certain that the other one sent none.
    private Failure? Meanwhile(StoredProfile stored, Reply reply)
    {
        // Without `LastEnd` it is a service that has just started, or the program did not say which profile it was.
        var (code, isSent, wasUp) = reply.LastEnd is { } last ? (last.Code, last.SignInSent, last.ConnectMilliseconds != null) : (reply.Code, reply.SignInSent, false);
        if (reply.LastEnd != null && (reply.LastEnd == known || reply.LastEnd.ProfileId == stored.Id && Failures.IsLost(reply.LastEnd))) return null;
        if (code == "sign_in_refused") return new(FailureKind.SignInRejected, true);
        if (wasUp)
            return reply.LastEnd!.ProfileId == stored.Id ? new(FailureKind.Dropped, true, Failures.Explain(reply.LastEnd)!.Why, Stopped: StopReason.NotLost) : OtherConnection;
        return isSent ? new(FailureKind.Other, true) : null;
    }

    private static Failure OtherConnection => new(FailureKind.Other, Reason: Texts.ReasonOtherConnection + ".", Stopped: StopReason.OtherConnection);

    /// <param name="meant">`Reply.SessionId`, when no other connection may end.</param>
    /// <returns>True when it is over, false when the service did not confirm it: then the connection may still be up.</returns>
    public Task<bool> Stop(ProfileState profile, string? meant = null)
    {
        if (attempts.Find(attempt => attempt.Profile == profile) is not { } attempt) return Task.FromResult(true);
        (attempt.WasUnwanted, attempt.Meant) = (true, meant);
        // Before the service is asked: the app can end before there is an answer.
        if (attempt.HasRecord) Save(attempt);
        return attempt.RequestStop();
    }

    /// It has held for a while.
    public void Held(ProfileState profile)
    {
        if (attempts.Find(attempt => attempt.Profile == profile) is not { Drops: not null } attempt) return;
        attempt.Drops = null;
        if (attempt.HasRecord) Save(attempt);
    }

    /// Goes on with a connection that was up when the app started.
    /// <returns>`Drops` of its record.</returns>
    public int? Adopt(ProfileState profile, Reply reply)
    {
        if (IsBusy) return null;
        var record = SessionRecord.Load(files);
        // The record of another connection says nothing about this one. While it is still connecting, the service has no time to compare.
        if (record?.Profile != profile.Id || reply.Since != null && record.Since != reply.Since) record = null;
        // Without a record nobody knows whether the user still wants it.
        var attempt = new Attempt(profile)
        {
            SentAt = record is { SentAt: var sent } && sent != default ? sent.ToLocalTime() : default, IsSent = true, HasRecord = true,
            WasUnwanted = record is null or { IsUnwanted: true }, Drops = record?.Drops, Since = record?.Since ?? default
        };
        attempts.Add(attempt);
        profile.Connection = new Connection.Connecting();
        profile.Log(time.GetLocalNow(), Texts.ActivityFound);
        _ = Run(attempt, () => Follow(attempt, reply));
        return attempt.Drops;
    }

    /// Ends a connection of this user that no profile belongs to. Nobody could see it, or end it later.
    public void Clear()
    {
        if (!IsBusy && clearing.IsCompleted) clearing = Ask(new Request("disconnect"), DisconnectLimit);
    }

    public async Task<(ServiceState State, Reply? Reply)> Check()
    {
        var answer = await Status();
        return (answer.Failure == null ? ServiceState.Ready : answer.Failure.State ?? ServiceState.NotRunning, answer.Reply);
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
        if (attempt is { IsPostponed: true, IsStopped: false })
        {
            attempts.Remove(attempt);
            events.Postponed(attempt.Profile);
            return;
        }
        if (attempt.IsUnwanted) failure = null;
        else if (attempt.WasUnwanted && failure is { IsTemporary: true })
            failure = failure with { IsTemporary = false, Stopped = store.Find(attempt.Profile.Id) is { Reconnects: true } ? StopReason.Unwanted : null };
        attempt.Forget();

        attempts.Remove(attempt);
        // Not that of another connection, which may still be up: after a switch that did not work, for example.
        if (attempt.HasRecord) Forget();
        var profile = attempt.Profile;
        profile.NotSet = [];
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
        FailureKind.ProfileRefused => (Texts.ActivityRefused, Tone.Bad),
        FailureKind.Unreadable => (Texts.ActivityUnreadable, Tone.Bad),
        FailureKind.Dropped => (string.Format(Texts.ActivityDropped, failure.Reason ?? Texts.ActivityNoService), Tone.Bad),
        _ => (Texts.ActivityFailed, Tone.Bad)
    };

    /// <param name="ready">For an automatic try, which has waited for its code before.</param>
    private async Task<Failure?> Make(Attempt attempt, StoredProfile stored, Fresh? ready = null)
    {
        if (attempt.IsStopped) throw new OperationCanceledException();
        attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnecting, stored.Server, stored.Transport));
        for (var isAgain = false; ; isAgain = true)
        {
            var (answer, refusal) = await SignIn(attempt, stored, ready);
            var isLost = !isAgain && !attempt.IsStopped && !attempt.IsAutomatic && answer?.Reply?.Code == "already_connected";
            if (!isLost) attempt.Forget();
            if (refusal != null) return refusal;
            if (answer!.Reply is not { } reply)
            {
                // Nothing may be left that nobody knows of.
                if (answer.Failure!.MayHaveSent)
                {
                    if (!attempt.IsAutomatic) await Ask(new Request("disconnect", SessionId: attempt.Meant), DisconnectLimit);
                    else if (await FindOwn(attempt) is { } own) return await Follow(attempt, own);
                }
                // The app does not know a code that the user types next, so it cannot wait for another one.
                return Failures.Explain(answer.Failure, attempt.IsSent, stored.AsksCode ? Texts.ReasonNoReplyAsks : null);
            }
            known = reply.LastEnd ?? known;
            if (reply.Code == "connected")
            {
                ShowUp(attempt, reply);
                return await Follow(attempt, null);
            }
            // It came up in the moment since the app looked.
            if (attempt.IsAutomatic && reply.Code == "already_connected")
                return await Look(attempt, stored) is var (isThere, failure) && isThere ? failure : OtherConnection;
            // A connection of this user that the app has lost. It was not looked at, let alone given the code.
            if (!isLost)
                return Failures.Explain(reply, attempt.IsSent, wasUp: false, attempt.SecondsLeft);
            await Ask(new Request("disconnect"), DisconnectLimit);
        }
    }

    /// What the service has of an automatic try that got no reply. Such a try ends nothing by itself, because the connection could be another one's. It may
    /// be that the service only begins, so it is asked more than once.
    private async Task<Reply?> FindOwn(Attempt attempt)
    {
        for (var i = 0; i < 3; i++)
        {
            if (i > 0) await Task.Delay(Poll, time);
            if ((await Status()).Reply is not { Code: "connected" or "connecting" } reply) continue;
            return reply.ProfileId == attempt.Profile.Id ? reply : null;
        }
        return null;
    }

    /// Waits for a code that may be sent, and gives the service all it needs. The second value is why it did not come to that.
    private async Task<(Answer?, Failure?)> SignIn(Attempt attempt, StoredProfile stored, Fresh? ready)
    {
        var profile = attempt.Profile;
        var code = attempt.IsAutomatic ? ready : stored.SignsIn && !stored.AsksCode ? await FreshCode(attempt, stored) : null;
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
            Remember(attempt, attempt.SentAt);
            profile.Connection = new Connection.Connecting();
            if (stored.SignsIn) profile.Log(attempt.SentAt, Sending(stored, code?.Code.Current, attempt.SecondsLeft));

            var answer = await Send(attempt, new Request("connect", config, userName, secret, stored.SignsIn ? code != null || stored.AsksCode : null, profile.Id));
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

    /// Null for a profile without codes. A code that may have been sent is never given again, and one that is about to run out only if the
    /// user wants it so. (A profile that should have codes and has no secret is damaged, see `ProfileStore.Read`.)
    private async Task<Fresh?> FreshCode(Attempt attempt, StoredProfile stored)
    {
        if (!stored.SignsIn) return null;
        for (var hasSaid = false; ; hasSaid = true)
        {
            if (attempt.IsStopped) throw new OperationCanceledException();
            var now = time.GetUtcNow();
            if (store.CodeSecret(stored) is not { } secret) return null;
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
                attempt.Profile.Log(
                    time.GetLocalNow(), isUsed ? string.Format(Texts.ActivityUsed, half) : string.Format(Texts.ActivityWaiting, half, (int)Math.Ceiling(left)),
                    Tone.Waiting);
            await Task.WhenAny(attempt.Stopped, Task.Delay(TimeSpan.FromSeconds(Math.Max(0, left) + 0.25), time));
            attempt.CodeEnd = null;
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
            // The user cancels a try that nobody clicked for. What is there could be another program's.
            if (attempt.IsAutomatic && (await Status()).Reply is var there && there?.ProfileId != attempt.Profile.Id)
            {
                await Task.WhenAny(asking, Task.Delay(Retry, time));
                continue;
            }
            var end = await Ask(new Request("disconnect", SessionId: attempt.Meant), DisconnectLimit);
            // The service may still be looking at the profile. Then there is nothing to end yet.
            if (end.Reply?.Code is null or "not_connected") await Task.WhenAny(asking, Task.Delay(Retry, time));
            else await asking;
        }
        return await asking;
    }

    /// Looks after a connection until it ends.
    /// <param name="found">For one that the app only finds: what the service said of it.</param>
    private async Task<Failure?> Follow(Attempt attempt, Reply? found)
    {
        var silent = 0;
        while (true)
        {
            if (found == null) await Task.WhenAny(attempt.Stopped, Task.Delay(Poll, time));
            if (attempt.IsStopped && await Disconnect(attempt)) return null;

            var answer = found == null ? await Status() : new Answer(found);
            found = null;
            if (answer.Reply is { } reply)
            {
                silent = 0;
                if (reply.Code == "connected")
                {
                    if (attempt.IsStopped) continue;
                    if (reply.ProfileId != attempt.Profile.Id) return new Failure(FailureKind.Dropped);
                    if (attempt.Up == null || reply.Since is { } since && attempt.Up.Since != since) ShowUp(attempt, reply);
                    // It outlived the wish to end it. If it ends now, that is news.
                    attempt.IsUnwanted = false;
                }
                else if (reply.Code != "connecting")
                {
                    known = reply.LastEnd?.ProfileId == attempt.Profile.Id ? reply.LastEnd : null;
                    attempt.EndedAt = known?.At;
                    return Failures.Explain(Echo.WithoutServer(reply), attempt.IsSent, attempt.Up != null, attempt.SecondsLeft, hasMoved());
                }
            }
            // The service ends the connection of a user who was removed from the group, but does not answer that user any more.
            else if (answer.Failure!.State == ServiceState.NoAccess)
                return new Failure(attempt.Up == null ? FailureKind.NoAccess : FailureKind.Dropped, attempt.IsSent, Texts.Detail_not_a_member);
            // Without the service there is no connection: OpenVPN ends with it. Twice, because it could just be starting again.
            else if (answer.Failure!.State is ServiceState.NotRunning or ServiceState.NotInstalled)
            {
                if (++silent < 2) continue;
                known = null;
                return new Failure(
                    attempt.Up == null ? FailureKind.ServiceNotRunning : FailureKind.Dropped, attempt.IsSent, Texts.NoServiceLong,
                    IsTemporary: attempt.Up != null && answer.Failure.State == ServiceState.NotRunning);
            }
        }
    }

    /// Whether it is over.
    private async Task<bool> Disconnect(Attempt attempt)
    {
        var answer = await Ask(new Request("disconnect", SessionId: attempt.Meant), DisconnectLimit);
        // The reply is what ended the session, whatever that was. These are the ones that do not speak of its end. The one that is meant can be gone and
        // another one there.
        var isOver = answer.Reply is { } reply
            ? reply.Code is not ("bad_request" or "unidentified_client" or "busy" or "connecting" or "connected") && (attempt.Meant == null || reply.Code != "not_connected")
            : answer.Failure!.State is ServiceState.NotRunning or ServiceState.NotInstalled or ServiceState.NoAccess;
        if (isOver) return true;
        attempt.Profile.Log(time.GetLocalNow(), Texts.ActivityStillUp, Tone.Bad);
        attempt.Profile.Connection = (Connection?)attempt.Up ?? new Connection.Connecting();
        attempt.GoOn();
        return false;
    }

    private void ShowUp(Attempt attempt, Reply reply)
    {
        var since = (reply.Since ?? time.GetUtcNow()).ToLocalTime();
        var tunnel = reply.Tunnel;
        attempt.Up = new Connection.Up(
            since, attempt.SentAt == default ? null : attempt.SentAt, tunnel?.Address ?? Texts.NotReported, tunnel?.Routes, tunnel?.DnsServers, tunnel?.DnsDomains ?? [],
            reply.ConnectMilliseconds);
        Remember(attempt, since);
        attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnected, attempt.Up.Address), Tone.Good);
        // Somebody may already want the end.
        if (attempt.IsStopped) return;
        attempt.Profile.NotSet = reply.LeftOut ?? [];
        attempt.Profile.Connection = attempt.Up;
        events.CameUp(attempt.Profile);
    }

    private void Remember(Attempt attempt, DateTimeOffset since)
    {
        (attempt.HasRecord, attempt.Since) = (true, since);
        Save(attempt);
    }

    private void Save(Attempt attempt)
    {
        try { new SessionRecord(attempt.Profile.Id, attempt.Since, attempt.SentAt, attempt.WasUnwanted, attempt.Drops).Save(files); }
        // Only an app that starts again misses it. It must not take this connection for an earlier one.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Forget(); }
    }

    private void Forget()
    {
        try { SessionRecord.Delete(files); }
        catch (Exception) { /* The next start asks the service before it believes the record. */ }
    }

    /// A service that does not answer at all must not hold up the app for ever.
    private Task<Answer> Ask(Request request, TimeSpan limit) => Ask(() => service.Send(request).WaitAsync(limit, time));

    private async Task<Answer> Status()
    {
        var answer = await Ask(() => TunnelStatus.Read(service, time));
        if (answer.Reply is { } reply) events.Ended(reply.LastEnd);
        return answer;
    }

    private async Task<Answer> Ask(Func<Task<Reply>> send)
    {
        Answer answer;
        try { answer = new(await send()); }
        catch (ServiceFailure failure) { answer = new(null, failure); }
        catch (Exception) { answer = new(null, new ServiceFailure(null, mayHaveSent: true)); }
        if (answer.Reply?.LastEnd is { } last) events.Ended(last);
        if (answer.Failure == null) events.ServiceSeen(ServiceState.Ready);
        else if (answer.Failure.State is { } state) events.ServiceSeen(state);
        return answer;
    }
}
