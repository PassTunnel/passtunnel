using System.Security.Cryptography;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// What became of a connection that ended.
public enum Followed
{
    /// Nothing: it does not reconnect, or nobody lost anything.
    No,
    /// It is made again after a while.
    Waits,
    /// It would be made again, but not now. The failure says why.
    GaveUp
}

/// Makes a lost connection again, for profiles that want it. Each profile by itself, and only a connection that was up.
///
/// An account must not get locked by it. So a try is only followed by another when it is certain that no sign-in was sent: not after one that was
/// refused, and not when nobody knows. All that happens meanwhile (a network that comes or changes, a PC that wakes up) only moves the time of the
/// next try, so two reports of the same thing never make two tries. `Tick` alone starts one.
///
/// What the user does has the last word: `End` and `Cancel`. It only counts for the profile it is about. After a restart of the app no wait and no try goes on. A connection that is still up is
/// followed as before (`SessionRecord`).
///
/// For a protected profile it keeps what the user has confirmed when it was connected, encrypted in memory and only as long as it may need it. Without that it
/// does not ask by itself: the connection is given up, and the user connects again.
/// <param name="failed">A round ends by itself. Whoever hears of it calls `After`.</param>
public sealed class Reconnector(
    Connector connector, ProfileStore store, INetwork network, IFiles files, TimeProvider time, ActivityLog log, IProtector protector, Action<ProfileState, Failure> failed)
{
    public const int MaxTries = Reconnect.MaxTries;

    /// Dropped so soon after it was made, the connection does not hold: every time costs a sign-in.
    private const int MaxShort = 3;
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(2);

    /// As on the Mac: 5, 15 and 45 s (decision D-7), then every 30 s.
    private static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];
    private static readonly TimeSpan Later = TimeSpan.FromSeconds(30);

    /// A network that has just come needs a moment, and one that comes in several steps starts it again.
    ///
    /// After waking up it takes much longer: on a laptop with Wi-Fi, names were found again after 42 s. And a PC can wake up for a moment only: a try that sleep
    /// cuts off can have sent its sign-in, and then the app has to stop for good.
    private static readonly TimeSpan AfterNetwork = TimeSpan.FromSeconds(2), AfterWaking = TimeSpan.FromSeconds(30);

    /// The clock of the app runs every 250 ms, and stands still while the PC sleeps.
    private static readonly TimeSpan Asleep = TimeSpan.FromSeconds(30), SameWaking = TimeSpan.FromSeconds(15), JustAwake = TimeSpan.FromMinutes(1);

    /// Windows said that it sleeps, and not that it woke up. If the app runs on for so long, it does not sleep.
    private static readonly TimeSpan NoSleep = TimeSpan.FromMinutes(5);

    /// Windows is about to end the app. If it does not, the next drop is followed again.
    private static readonly TimeSpan Ending = TimeSpan.FromMinutes(1);

    /// OpenVPN can take two minutes to notice that the server no longer answers.
    private static readonly TimeSpan JustMoved = TimeSpan.FromSeconds(150);

    private enum Phase { Waiting, Trying, Up }

    private sealed class Round(ProfileState profile)
    {
        public ProfileState Profile => profile;
        public Phase Phase { get; set; }

        /// Those that have begun, since it was last counted from zero.
        public int Tries { get; set; }

        /// How often in a row the connection did not hold.
        public int Drops { get; set; }

        /// When the next one begins. Null without a network.
        public long? Due { get; set; }
        public long UpAt { get; set; }

        /// The network is another one, or the PC woke up, while a try was running.
        public bool IsFresh { get; set; }
    }

    private readonly Dictionary<ProfileState, Round> rounds = [];
    private readonly Dictionary<ProfileState, KeptSecrets> kept = [];

    /// What the command can read at the moment, for each profile.
    private readonly Dictionary<string, ReconnectRecord> noted = [];
    private NetworkState? seen;
    private long? lastTick, wokeAt, endingAt, movedAt, asleepAt;

    /// Nothing is sent before: the PC falls asleep or has just woken up, or its network has just changed.
    private long quietUntil = long.MinValue;

    // MARK: what the user has confirmed

    /// <param name="stored">What the secrets are from.</param>
    public void Keep(ProfileState profile, StoredProfile stored, OpenedSecrets secrets)
    {
        Drop(profile);
        // The sleep has begun while it was connecting.
        if (!stored.IsProtected || store.Find(profile.Id) is not { Reconnects: true } || asleepAt != null) return;
        try { kept[profile] = new(protector, stored, secrets); }
        // The connection is up all the same. If it is lost, the user has to confirm.
        catch (CryptographicException) { }
    }

    /// Null when there is nothing that may be used.
    private OpenedSecrets? Open(ProfileState profile)
    {
        if (NeedsConfirmation(profile) || !kept.TryGetValue(profile, out var secrets)) return null;
        try { return secrets.Open(); }
        catch (CryptographicException)
        {
            Drop(profile);
            return null;
        }
    }

    private void Drop(ProfileState profile)
    {
        if (kept.Remove(profile, out var secrets)) secrets.Dispose();
    }

    private void DropAll()
    {
        foreach (var secrets in kept.Values) secrets.Dispose();
        kept.Clear();
    }

    /// The profile was changed. With another configuration, password or code secret, what is kept is of no use.
    public void Changed(ProfileState profile)
    {
        if (kept.TryGetValue(profile, out var secrets) && !secrets.IsOf(store.Find(profile.Id))) Drop(profile);
    }

    private bool NeedsConfirmation(ProfileState profile) => store.Find(profile.Id) is { IsProtected: true } stored && !(kept.TryGetValue(profile, out var secrets) && secrets.IsOf(stored));

    // MARK: what happens

    /// The connection of `profile` ended with `failure`, or a try to make it again. Or that is why none begins any more.
    public Followed After(ProfileState profile, Failure failure, bool wasUp)
    {
        var last = rounds.GetValueOrDefault(profile);
        if (!wasUp && last?.Phase is not (Phase.Trying or Phase.Waiting))
        {
            Drop(profile);
            return Followed.No;
        }
        if (store.Find(profile.Id) is not { Reconnects: true } || IsWithin(endingAt, Ending))
        {
            if (wasUp) log.Add(profile.Id, ActivityEvent.Dropped(willReconnect: false));
            End(profile);
            return Followed.No;
        }
        if (wasUp)
        {
            var isShort = last is { Phase: Phase.Up } && time.GetElapsedTime(last.UpAt) < Short;
            rounds[profile] = last = new Round(profile) { Tries = isShort ? last!.Tries : 0, Drops = isShort ? last!.Drops + 1 : 0 };
        }
        StopReason? stop = !failure.IsTemporary ? failure.Stopped ?? ReasonOf(failure, wasUp)
            : last!.Drops >= MaxShort ? StopReason.Unstable
            : last.Tries >= MaxTries ? StopReason.TriesUsed
            : NeedsConfirmation(profile) ? StopReason.NeedsConfirmation : null;
        if (wasUp) log.Add(profile.Id, ActivityEvent.Dropped(willReconnect: stop == null));
        if (stop is { } reason)
        {
            GiveUp(last!, failure, reason);
            return Followed.GaveUp;
        }
        Wait(last!);
        return Followed.Waits;
    }

    private static StopReason ReasonOf(Failure failure, bool wasUp) => failure.Kind switch
    {
        FailureKind.SignInRejected => StopReason.Refused,
        FailureKind.SignInExpired => StopReason.AskedAgain,
        FailureKind.InUse or FailureKind.Conflict => StopReason.OtherConnection,
        _ when wasUp => StopReason.NotLost,
        _ => failure.SignInSent ? StopReason.InDoubt : StopReason.NoUse
    };

    /// The try has sent nothing (`MayBegin`), so it does not count.
    public void Postponed(ProfileState profile)
    {
        if (rounds.GetValueOrDefault(profile) is not { Phase: Phase.Trying } mine)
        {
            profile.Connection = new Connection.None();
            return;
        }
        mine.Tries = Math.Max(0, mine.Tries - 1);
        Wait(mine);
    }

    /// Whether it was this that made the connection.
    public bool CameUp(ProfileState profile)
    {
        var mine = rounds.GetValueOrDefault(profile);
        // The app found it while it was still connecting.
        if (mine is { Phase: Phase.Up }) mine.UpAt = time.GetTimestamp();
        if (mine is not { Phase: Phase.Trying }) return false;
        (mine.Phase, mine.UpAt) = (Phase.Up, time.GetTimestamp());
        profile.Reconnect = null;
        Forget(profile);
        return true;
    }

    /// The app has started again and found the connection.
    /// <param name="drops">As in `SessionRecord`. How long it is up already, only a clock could tell that can be set back, so that is counted from now.</param>
    public void Adopted(ProfileState profile, int? drops)
    {
        if (drops is { } count) rounds[profile] = new Round(profile) { Phase = Phase.Up, Drops = count, UpAt = time.GetTimestamp() };
    }

    /// The user wants something else with this profile. A try that is running is the caller's to stop.
    public void End(ProfileState profile)
    {
        Drop(profile);
        Forget(profile);
        if (!rounds.Remove(profile)) return;
        profile.Reconnect = null;
        if (profile.Connection is not Connection.Reconnecting) return;
        profile.Connection = new Connection.None();
        profile.Log(time.GetLocalNow(), Texts.ActivityReconnectEnded);
    }

    /// Ends it together with a try that is running. A connection that is up stays.
    public void Cancel(ProfileState profile)
    {
        var isTrying = rounds.GetValueOrDefault(profile) is { Phase: Phase.Trying };
        End(profile);
        if (isTrying) _ = connector.Stop(profile);
    }

    public void CancelAll()
    {
        foreach (var profile in rounds.Keys.ToList()) Cancel(profile);
        DropAll();
    }

    /// Windows signs the user out, restarts, or ends the app for an update.
    public void WindowsEnds()
    {
        endingAt = time.GetTimestamp();
        CancelAll();
    }

    /// Windows is about to sleep: nothing begins that sleep would cut off, until Windows says that it woke up. The app can still run for a while, and
    /// again for a moment in between.
    public void FallsAsleep()
    {
        DropAll();
        connector.Sleeps();
        asleepAt = time.GetTimestamp();
        quietUntil = Math.Max(quietUntil, From(Asleep));
        foreach (var mine in rounds.Values)
            if (mine is { Phase: Phase.Waiting, Due: { } due }) mine.Due = Math.Max(due, quietUntil);
    }

    /// Windows says so, or the clock of the app has stood still. Often both.
    public void WokeUp()
    {
        // Also if Windows did not say before that it sleeps.
        DropAll();
        if (asleepAt == null && IsWithin(wokeAt, SameWaking)) return;
        connector.Sleeps();
        asleepAt = null;
        wokeAt = time.GetTimestamp();
        quietUntil = From(AfterWaking);
        network.Refresh();
        foreach (var mine in rounds.Values.Where(round => round.Phase != Phase.Up).ToList())
        {
            mine.Profile.Log(time.GetLocalNow(), Texts.ActivityWokeUp);
            StartOver(mine, AfterWaking);
        }
    }

    /// Several times a second.
    public void Tick()
    {
        Observe();
        // A try can end its round.
        foreach (var mine in rounds.Values.ToList())
            if (rounds.GetValueOrDefault(mine.Profile) == mine) Tick(mine);
    }

    private void Tick(Round mine)
    {
        if (mine.Phase == Phase.Up)
        {
            if (time.GetElapsedTime(mine.UpAt) < Short) return;
            rounds.Remove(mine.Profile);
            connector.Held(mine.Profile);
            return;
        }
        // It was gone when the wait began, and back before `Observe` saw that.
        if (mine is { Phase: Phase.Waiting, Due: null } && seen is { IsOnline: true }) Comes(mine);
        if (mine is { Phase: Phase.Waiting, Due: { } due })
        {
            if (time.GetTimestamp() < due) ShowSeconds(mine);
            else if (asleepAt == null) Try(mine);
            else
            {
                mine.Due = From(Asleep);
                Show(mine);
            }
        }
        if (rounds.GetValueOrDefault(mine.Profile) is { Phase: not Phase.Up } now) Note(now);
    }

    /// Right before a try sends something. It can have waited for its code for minutes, and be faster than the next `Tick`.
    private bool MayBegin()
    {
        Observe();
        return seen is { IsOnline: true } && asleepAt == null && time.GetTimestamp() >= quietUntil;
    }

    /// Whether the network of this PC changed shortly before, while there was a connection. For every profile.
    public bool HasMoved
    {
        get
        {
            Observe();
            return IsWithin(movedAt, JustMoved);
        }
    }

    /// Whether the PC has slept, and which network it has.
    private void Observe()
    {
        if (lastTick is { } last && time.GetElapsedTime(last) > Asleep)
        {
            // Not if Windows has said that it sleeps: then it says that it woke up, too.
            if (asleepAt == null) WokeUp();
            else asleepAt = time.GetTimestamp();
        }
        else if (asleepAt is { } since && time.GetElapsedTime(since) > NoSleep) WokeUp();
        lastTick = time.GetTimestamp();
        if (rounds.Count == 0 && !connector.IsBusy)
        {
            // Nobody asks what changes meanwhile.
            seen = null;
            return;
        }
        var now = network.State;
        if (now == seen) return;
        if (seen != null) movedAt = time.GetTimestamp();
        seen = now;
        foreach (var mine in rounds.Values.ToList())
        {
            if (now is { IsOnline: true } && mine.Phase != Phase.Up)
            {
                Comes(mine);
            }
            else if (mine.Phase == Phase.Waiting)
            {
                mine.Due = null;
                Show(mine);
            }
        }
    }

    // MARK: one round

    /// There is a network again, or another one.
    private void Comes(Round mine)
    {
        quietUntil = Math.Max(quietUntil, From(AfterNetwork));
        mine.Profile.Log(time.GetLocalNow(), Texts.ActivityNetwork);
        StartOver(mine, AfterNetwork);
    }

    private bool IsWithin(long? start, TimeSpan length) => start is { } at && time.GetElapsedTime(at) < length;
    private long From(TimeSpan delay) => time.GetTimestamp() + (long)(delay.TotalSeconds * time.TimestampFrequency);

    /// The next try is the first again, because what was wrong before says nothing about now.
    private void StartOver(Round mine, TimeSpan delay)
    {
        mine.Tries = 0;
        mine.IsFresh = true;
        if (mine.Phase == Phase.Waiting) Wait(mine, delay);
    }

    private void Wait(Round mine, TimeSpan? delay = null)
    {
        mine.Phase = Phase.Waiting;
        delay ??= mine.IsFresh || mine.Tries == 0 && IsWithin(wokeAt, JustAwake) ? AfterNetwork
            : mine.Tries < Delays.Length ? Delays[mine.Tries] : Later;
        mine.IsFresh = false;
        var now = network.State;
        // A change is for every profile, so `Observe` alone takes note of it.
        seen ??= now;
        mine.Due = now is { IsOnline: true } ? Math.Max(From(delay.Value), quietUntil) : null;
        Show(mine);
        mine.Profile.Log(
            time.GetLocalNow(), mine.Due is null ? Texts.ActivityNoNetwork : string.Format(Texts.ActivityReconnecting, Seconds(mine), mine.Tries + 1, MaxTries),
            Tone.Waiting);
        if (Seconds(mine) is { } seconds) log.Add(mine.Profile.Id, ActivityEvent.NextTry(time.GetUtcNow().AddSeconds(seconds)));
    }

    private int? Seconds(Round mine) => mine.Due is { } due
        ? Math.Max(1, (int)Math.Ceiling((due - time.GetTimestamp()) / (double)time.TimestampFrequency)) : null;

    private void Show(Round mine)
    {
        mine.Profile.Reconnect = new(mine.Tries + 1);
        ShowSeconds(mine);
        Note(mine);
    }

    /// For `passtunnel status`. A try that waits for its code waits there too: nothing has begun yet. The time of the next one is written anew when the clock
    /// was changed.
    private void Note(Round mine)
    {
        var isTrying = mine.Phase == Phase.Trying;
        var seconds = isTrying ? (mine.Profile.Connection as Connection.WaitingForCode)?.Seconds
            : mine.Due is { } due ? (due - time.GetTimestamp()) / (double)time.TimestampFrequency : (double?)null;
        var phase = seconds != null ? ReconnectRecord.Waiting : isTrying ? ReconnectRecord.Connecting : ReconnectRecord.NoNetwork;
        var next = ReconnectRecord.New(mine.Profile.Id, phase, isTrying ? Math.Max(1, mine.Tries) : mine.Tries + 1, MaxTries) with
        {
            NextTryAt = seconds is { } left ? time.GetUtcNow().AddSeconds(left) : null
        };
        // The seconds of a code are whole ones.
        if (noted.GetValueOrDefault(next.Profile) is { } last && last with { NextTryAt = next.NextTryAt } == next
            && !((next.NextTryAt - last.NextTryAt)?.Duration() >= TimeSpan.FromSeconds(2))) return;
        Note(next);
    }

    private void Note(ReconnectRecord record)
    {
        noted[record.Profile] = record;
        ReconnectRecord.Save(files, noted.Values);
    }

    private void Forget(ProfileState profile)
    {
        if (noted.Remove(profile.Id)) ReconnectRecord.Save(files, noted.Values);
    }

    private void ShowSeconds(Round mine)
    {
        var next = new Connection.Reconnecting(Seconds(mine));
        if (mine.Profile.Connection is not Connection.Reconnecting before || before != next) mine.Profile.Connection = next;
    }

    private void Try(Round mine)
    {
        // Something else has begun with this profile, which nobody told this one.
        if (connector.Has(mine.Profile))
        {
            End(mine.Profile);
            return;
        }
        var opened = Open(mine.Profile);
        if (NeedsConfirmation(mine.Profile))
        {
            failed(mine.Profile, new(FailureKind.Dropped, Stopped: StopReason.NeedsConfirmation));
            return;
        }
        mine.Phase = Phase.Trying;
        mine.Tries++;
        mine.Due = null;
        mine.Profile.Reconnect = new(mine.Tries);
        log.Add(mine.Profile.Id, ActivityEvent.Reconnecting(mine.Tries, MaxTries));
        if (!connector.Reconnect(mine.Profile, MayBegin, mine.Drops, opened)) End(mine.Profile);
    }

    private void GiveUp(Round mine, Failure failure, StopReason reason)
    {
        var profile = mine.Profile;
        rounds.Remove(profile);
        Drop(profile);
        profile.Reconnect = null;
        profile.Connection = new Connection.Failed(failure with { Stopped = reason });
        profile.Log(time.GetLocalNow(), FailureCard.WhyStopped(reason), Tone.Bad);
        Note(ReconnectRecord.New(profile.Id, ReconnectRecord.GaveUp, mine.Tries, MaxTries) with { StoppedAt = time.GetUtcNow(), Stopped = WordOf(reason) });
    }

    /// For `passtunnel status`. They stay as they are.
    internal static string WordOf(StopReason reason) => reason switch
    {
        StopReason.TriesUsed => "tries_used",
        StopReason.Refused => "sign_in_refused",
        StopReason.InDoubt => "sign_in_in_doubt",
        StopReason.AskedAgain => "sign_in_expired",
        StopReason.Unstable => "unstable",
        StopReason.OtherConnection => "in_use",
        StopReason.NotLost => "not_lost",
        StopReason.Unwanted => "unwanted",
        StopReason.CodesInDoubt => "codes_in_doubt",
        StopReason.NeedsConfirmation => "needs_confirmation",
        _ => "no_use"
    };
}
