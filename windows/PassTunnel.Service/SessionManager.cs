using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

//// One run of a tunnel (`Session`, `ConnectSession`).
internal interface ISession
{
    string Owner { get; }

    /// What `status` says.
    Reply Status { get; }

    /// The reply to `connect`: connected, or why not (then everything is already cleaned up).
    Task<Reply> Connected { get; }
    Task<Reply> Ended { get; }

    /// The first reason counts.
    void RequestStop(string reason);
    void Start(Action<Reply> onEnd);
}

/// The tunnels of the machine, as many as there are adapters of OpenVPN for, and one of them can be of AnyConnect. All belong to the one user who started the first, and end when that user signs out of
/// Windows: otherwise the next user of the computer could neither end them nor connect. They also end when that user may no longer use the service.
/// `adapters` is `TunnelAdapter.There`, `userOf` is `WindowsSession.UserOf`, `members` is `Membership.Read`, and `isBeingInstalled` is
/// `UpdateDesk.IsBeingInstalled`. `make` gets the owner, the number of the adapter and the profile besides what comes from the request, and `makeConnect`, for AnyConnect, the owner and the profile.
/// `connectProblem` is `TapAdapter.Problem`, and `readTarget` is `ConnectTarget.From`, unless the checks want to keep what it returns.
internal sealed class SessionManager(
    PassTunnelCore core, Func<string, CheckedConfig, Credentials?, int, string?, ISession> make, Func<int[]> adapters, Func<uint, string?> userOf,
    Func<IReadOnlySet<string>?> members, Func<bool> isBeingInstalled, Func<string, ConnectTarget, string, ISession> makeConnect, Func<string?> connectProblem,
    Func<Request, ConnectTarget>? readTarget = null)
{
    /// <param name="Owner">With the Windows session it was started in.</param>
    /// <param name="SignedIn">Who was signed in there then. Empty for one without a sign-in, as that of a service or a scheduled task.</param>
    private sealed record Current(ISession Session, Caller Owner, string? SignedIn, string? ProfileId, int Adapter, string? Meant)
    {
        /// So that whoever agrees to the end of one ends no later one. The app's, if it has made one.
        public string Id { get; } = Meant ?? Guid.NewGuid().ToString("N");

        /// Its own, once it is over: another one can end at the same time.
        public SessionEnd? End { get; set; }
    }

    /// In place of the number of an adapter of OpenVPN.
    private const int ConnectAdapter = 0;

    /// The app's are at most 24 characters long.
    private const int MaxProfileId = 64;

    /// Of each user. A program can make up as many profiles as it likes.
    internal const int MaxEnds = 64;

    private readonly object gate = new();

    /// Checking a config costs processor time. As many at once for each user as can connect at once.
    private readonly Quota checks = new(perUser: TunnelAdapter.Most, total: 2 * TunnelAdapter.Most);

    /// The oldest first.
    private readonly List<Current> sessions = [];
    private bool stopping;

    /// How the last session of each user ended, and the last one of each profile, for that user alone. Short replies, until the service stops.
    private readonly Dictionary<string, (Reply Last, SessionEnd[] OfProfiles)> ends = [];

    /// Before every request, whatever it asks for.
    /// <exception cref="RefusedException">This client may ask for nothing, or Windows does not say whether it may.</exception>
    public void Admit(Caller caller)
    {
        if (caller.IsRestricted) throw new RefusedException("restricted_client");
        if (members() is not { } now) throw new RefusedException("membership_unknown");
        if (!Membership.Has(now, caller)) throw new RefusedException("not_a_member");
    }

    public async Task<Reply> Handle(Caller caller, Request request)
    {
        var user = caller.User;
        switch (request.Op)
        {
            case "status":
                var problem = request.All == true ? connectProblem() : null;
                lock (gate)
                {
                    // Of somebody else's connection, not even that there is one. `connect` has to say it.
                    Reply[] own = [.. sessions.Where(session => session.Session.Owner == user).Select(session => For(user, session, session.Session.Status with { SessionId = session.Id }))];
                    var ended = ends.GetValueOrDefault(user);
                    var reply = own.FirstOrDefault() ?? ended.Last ?? new Reply("disconnected");
                    return request.All == true ? Fit(reply with { Sessions = own, Ends = ended.OfProfiles ?? [], AnyConnectProblem = problem }) : reply;
                }
            case "connect":
                return await Connect(caller, request);
            case "disconnect":
                Current[] ending;
                lock (gate)
                {
                    if (sessions.Count == 0) return new Reply("not_connected");
                    ending = [.. sessions.Where(session => session.Session.Owner == user)];
                    if (ending.Length == 0) return new Reply("not_owner");
                    if (request.SessionId is { } meant) ending = [.. ending.Where(session => session.Id == meant)];
                    if (ending.Length == 0) return new Reply("not_connected");
                }
                foreach (var session in ending) session.Session.RequestStop(Reasons.Requested);
                await Task.WhenAll(ending.Select(session => session.Session.Ended));
                return For(user, ending[0], await ending[0].Session.Ended);
            default:
                return new Reply("bad_request");
        }
    }

    /// The words in it are the servers', and those of several can be too many for one message. Then what nobody misses goes first. The routes always stay.
    internal static Reply Fit(Reply reply)
    {
        static string[]? Shorten(string[]? words) => words is { Length: > 1 } ? [words[0].Length > 100 ? words[0][..100] : words[0], $"{words.Length - 1} more"] : words;
        static SessionEnd Shortest(SessionEnd end) => end with { Detail = null, Server = end.Server is { Message: not null } server ? server with { Message = null } : end.Server };
        Func<Reply, Reply>[] steps =
        [
            whole => whole with { Ends = [.. whole.Ends!.SkipLast(8).Select(Shortest), .. whole.Ends!.TakeLast(8)] },
            whole => whole with { Ends = [.. whole.Ends!.Select(Shortest)] },
            // `Sessions` has it too.
            whole => whole.Sessions!.Length == 0 ? whole : whole with { Detail = null, LeftOut = null, Tunnel = null },
            whole => whole with { Detail = null, Sessions = [.. whole.Sessions!.Select(session => session with { Detail = null, LeftOut = Shorten(session.LeftOut) })] }
        ];
        foreach (var step in steps)
        {
            if (Frame.Fits(reply)) break;
            reply = step(reply);
        }
        return reply;
    }

    /// Why an update cannot begin now, or null. The setup looks again before it stops the service.
    public Reply? ObstacleToUpdate(string user)
    {
        lock (gate) return Obstacle(user, null);
    }

    public void Shutdown()
    {
        Current[] ending;
        lock (gate)
        {
            stopping = true;
            ending = [.. sessions];
        }
        foreach (var session in ending) session.Session.RequestStop(Reasons.Requested);
        Task.WaitAll([.. ending.Select(session => session.Session.Ended)]);
    }

    /// Windows says that somebody has signed out of a session.
    public void SignedOut(uint place)
    {
        lock (gate)
            foreach (var session in sessions.Where(session => session.Owner.WindowsSession == place)) session.Session.RequestStop(Reasons.SignedOut);
    }

    /// For what nobody tells the service: a sign-out that came before the session was there, for example, and an owner who was removed from the
    /// group. Called every few seconds. If Windows does not say, the sessions go on.
    public void CheckOwner()
    {
        Current[] seen;
        lock (gate) seen = [.. sessions];
        if (seen.Length == 0) return;
        var now = new Lazy<IReadOnlySet<string>?>(members);
        foreach (var session in seen)
        {
            if (session.SignedIn != null && userOf(session.Owner.WindowsSession) is { } user && user != session.SignedIn) session.Session.RequestStop(Reasons.SignedOut);
            // The owner cannot end it any more either.
            else if (now.Value is { } those && !Membership.Has(those, session.Owner)) session.Session.RequestStop(Reasons.NotAMember);
        }
    }

    private async Task<Reply> Connect(Caller caller, Request request)
    {
        var user = caller.User;
        // Only given back to this user. It is no path and gives no right.
        var id = request.ProfileId;
        if (id != null && (id.Length is 0 or > MaxProfileId || id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')))
            return new Reply("bad_request");
        // Nor is this: whoever knows the one of another user can do nothing with it.
        var name = request.SessionId;
        if (name != null && (name.Length != 32 || name.Any(c => !char.IsAsciiHexDigitLower(c)))) return new Reply("bad_request");
        // Before anything that takes time, in which the user could sign out.
        var signedIn = userOf(caller.WindowsSession);
        if (request.AnyConnect != null)
        {
            ConnectTarget target;
            try { target = (readTarget ?? ConnectTarget.From)(request); }
            finally { request.Wipe(); }
            // There is one adapter for it.
            return await Begin(() => sessions.FirstOrDefault(session => session.Adapter == ConnectAdapter) is { } other ? new Reply(ConnectCodes.OneAnyConnect, other.ProfileId) : null,
                () => ConnectAdapter, _ => makeConnect(user, target, id!), target.Dispose);
        }
        // Before the config is checked, which is the expensive part.
        lock (gate)
            if (Refusal() is { } refusal) return refusal;
        // Windows takes its time to list them.
        var there = adapters();
        lock (gate)
            if (IsFull || FreeOf(there) == null) return new Reply(ConnectCodes.TooMany);
        if (!checks.TryTake(user)) return new Reply("busy");
        CheckedConfig config;
        Credentials? credentials;
        try { (config, credentials) = Prepare(request, () => ConfigPolicy.Check(core, request.Config ?? [])); }
        finally { checks.Return(user); }
        return await Begin(() => null, () => FreeOf(there), adapter => make(user, config, credentials, adapter, id), () =>
        {
            config.Wipe();
            credentials?.Dispose();
        });

        // From its start on, the session does what `wipe` does.
        async Task<Reply> Begin(Func<Reply?> obstacle, Func<int?> find, Func<int, ISession> create, Action wipe)
        {
            Current? session = null;
            try
            {
                lock (gate)
                {
                    if ((Refusal() ?? obstacle()) is { } refusal) return refusal;
                    if (IsFull || find() is not { } adapter) return new Reply(ConnectCodes.TooMany);
                    var started = new Current(create(adapter), caller, signedIn, id, adapter, name);
                    started.Session.Start(end => Ended(user, started, end));
                    sessions.Add(started);
                    session = started;
                }
            }
            finally
            {
                if (session == null) wipe();
            }
            Log.Write($"session started for {user}");
            return For(user, session, await session.Session.Connected with { SessionId = session.Id });
        }

        Reply? Refusal() => name != null && IsKnown(user, name) ? new Reply("bad_request") : Obstacle(user, id);
    }

    /// Of this user alone, so that the answer says nothing about others.
    private bool IsKnown(string user, string session) =>
        sessions.Any(other => other.Session.Owner == user && other.Id == session) || ends.GetValueOrDefault(user).OfProfiles?.Any(end => end.SessionId == session) == true;

    private void Ended(string user, Current session, Reply end)
    {
        // The owner alone gets the server's words (`ConnectEvent.ForLog`).
        Log.Write($"session ended: {end with { Server = end.Server is { } server ? server with { Message = null } : null }}");
        lock (gate)
        {
            sessions.Remove(session);
            // Nothing has begun.
            if (end.Code == UpdateCodes.Updating) return;
            var known = ends.GetValueOrDefault(user).OfProfiles ?? [];
            if (session.ProfileId is { } id)
            {
                session.End = new(id, DateTimeOffset.UtcNow, end.Code, end.Reason, session.Session.Status.ConnectMilliseconds, end.SignInSent);
                known = [.. known.Where(other => other.ProfileId != id).Append(session.End with { Detail = end.Detail, SessionId = session.Id, Server = end.Server }).TakeLast(MaxEnds)];
            }
            ends[user] = (end with { LastEnd = session.End }, known);
        }
    }

    /// As many of all kinds together as there can be with OpenVPN.
    private bool IsFull => sessions.Count >= TunnelAdapter.Most;

    /// The number of the first of OpenVPN's adapters that no session has. Without any, the first session says that it is missing.
    private int? FreeOf(int[] there)
    {
        if (there.Length == 0 && sessions.All(session => session.Adapter == ConnectAdapter)) return 1;
        return there.Where(number => sessions.All(session => session.Adapter != number)).Select(number => (int?)number).FirstOrDefault();
    }

    /// With which profile it is and how this user's last session ended. An app that does not name the profile is older than these fields, and would
    /// refuse a reply that has them.
    private Reply For(string user, Current session, Reply reply)
    {
        if (session.ProfileId == null) return reply with { Since = null, ConnectMilliseconds = null, SessionId = null };
        lock (gate) return reply with { ProfileId = session.ProfileId, LastEnd = session.End ?? ends.GetValueOrDefault(user).Last?.LastEnd };
    }

    /// Takes what a session needs out of the request and wipes the request, which would otherwise live until the session is
    /// connected.
    internal static (CheckedConfig, Credentials?) Prepare(Request request, Func<CheckedConfig> check)
    {
        CheckedConfig? config = null;
        try
        {
            config = check();
            var prepared = (config, Credentials.From(request));
            config = null;
            return prepared;
        }
        finally
        {
            config?.Wipe();
            request.Wipe();
        }
    }

    /// <param name="profile">What is to be connected, or null: then any session is in the way.</param>
    private Reply? Obstacle(string user, string? profile) =>
        stopping ? new Reply("service_stopping")
        : sessions.Any(session => session.Session.Owner != user) ? new Reply(ConnectCodes.InUse)
        : sessions.Any(session => profile == null || session.ProfileId == profile) ? new Reply(ConnectCodes.AlreadyConnected)
        // It may have to go back, and for that stop the service again. Asked each time: it ends with the installer, however that ends.
        : isBeingInstalled() ? new Reply(UpdateCodes.Updating)
        : null;
}
