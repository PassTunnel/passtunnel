using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One run of a tunnel (`Session`).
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

/// One tunnel for the whole machine. It belongs to the user who started it, and ends when that user signs out of Windows: otherwise the
/// next user of the computer could neither end it nor connect. It also ends when that user may no longer use the service.
/// `userOf` is `WindowsSession.UserOf`, and `members` is `Membership.Read`.
internal sealed class SessionManager(
    PassTunnelCore core, Func<string, CheckedConfig, Credentials?, ISession> make, Func<uint, string?> userOf, Func<IReadOnlySet<string>?> members)
{
    /// <param name="Owner">With the Windows session it was started in.</param>
    /// <param name="SignedIn">Who was signed in there then. Empty for one without a sign-in, as that of a service or a scheduled task.</param>
    private sealed record Current(ISession Session, Caller Owner, string? SignedIn, string? ProfileId);

    private readonly object gate = new();

    /// One config at a time for each user: checking one costs processor time.
    private readonly Quota checks = new(perUser: 1, total: 8);
    private Current? current;
    private bool stopping;
    private readonly Dictionary<string, Reply> ends = [];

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
                lock (gate)
                {
                    var previous = ends.GetValueOrDefault(user);
                    if (current == null || current.Session.Owner != user) return previous ?? new Reply("disconnected");
                    return current.Session.Status with { ProfileId = current.ProfileId, LastEnd = previous?.LastEnd };
                }
            case "connect":
                return await Connect(caller, request);
            case "disconnect":
                ISession session;
                lock (gate)
                {
                    if (current == null) return new Reply("not_connected");
                    if (current.Session.Owner != user) return new Reply("not_owner");
                    session = current.Session;
                }
                session.RequestStop(Reasons.Requested);
                return WithHistory(user, await session.Ended);
            default:
                return new Reply("bad_request");
        }
    }

    public void Shutdown()
    {
        ISession? session;
        lock (gate)
        {
            stopping = true;
            session = current?.Session;
        }
        session?.RequestStop(Reasons.Requested);
        session?.Ended.Wait();
    }

    /// Windows says that somebody has signed out of a session.
    public void SignedOut(uint place)
    {
        lock (gate)
            if (current?.Owner.WindowsSession == place) current.Session.RequestStop(Reasons.SignedOut);
    }

    /// For what nobody tells the service: a sign-out that came before the session was there, for example, and an owner who was removed from the
    /// group. Called every few seconds. If Windows does not say, the session goes on.
    public void CheckOwner()
    {
        Current? seen;
        lock (gate) seen = current;
        if (seen == null) return;
        if (seen.SignedIn != null && userOf(seen.Owner.WindowsSession) is { } user && user != seen.SignedIn) seen.Session.RequestStop(Reasons.SignedOut);
        // The owner cannot end it any more either.
        else if (members() is { } now && !Membership.Has(now, seen.Owner)) seen.Session.RequestStop(Reasons.NotAMember);
    }

    private async Task<Reply> Connect(Caller caller, Request request)
    {
        var user = caller.User;
        // A label for this caller alone. Never a path, an authority or part of the log.
        var id = request.ProfileId;
        if (id != null && (id.Length is 0 or > 64 || id.StartsWith('-') || id.EndsWith('-') || id.Contains("--")
            || id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')))
            return new Reply("bad_request");
        // Before anything that takes time, in which the user could sign out.
        var signedIn = userOf(caller.WindowsSession);
        // Before the config is checked, which is the expensive part.
        lock (gate)
            if (Obstacle(user) is { } obstacle) return obstacle;
        if (!checks.TryTake(user)) return new Reply("busy");
        CheckedConfig config;
        Credentials? credentials;
        try { (config, credentials) = Prepare(request, () => ConfigPolicy.Check(core, request.Config ?? [])); }
        finally { checks.Return(user); }

        ISession? session = null;
        try
        {
            lock (gate)
            {
                if (Obstacle(user) is { } obstacle) return obstacle;
                var started = make(user, config, credentials);
                started.Start(end =>
                {
                    Log.Write($"session ended: {end.Code} {end.Reason}");
                    lock (gate)
                    {
                        current = null;
                        var last = id == null ? null : new SessionEnd(id, DateTimeOffset.UtcNow, end.Code, end.Reason,
                            started.Status.ConnectMilliseconds, end.SignInSent);
                        ends[user] = new Reply(end.Code, SignInSent: end.SignInSent, Reason: end.Reason, LastEnd: last);
                    }
                });
                current = new Current(started, caller, signedIn, id);
                session = started;
            }
        }
        finally
        {
            // From its start on, the session wipes them.
            if (session == null)
            {
                config.Wipe();
                credentials?.Dispose();
            }
        }
        Log.Write($"session started for {user}");
        return WithHistory(user, await session.Connected) with { ProfileId = id };
    }

    private Reply WithHistory(string user, Reply reply)
    {
        lock (gate) return reply with { LastEnd = ends.GetValueOrDefault(user)?.LastEnd };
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

    private Reply? Obstacle(string user) =>
        stopping ? new Reply("service_stopping")
        : current != null ? new Reply(current.Session.Owner == user ? "already_connected" : "in_use")
        : null;
}
