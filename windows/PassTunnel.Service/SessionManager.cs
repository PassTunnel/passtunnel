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
/// next user of the computer could neither end it nor connect. `userOf` is `WindowsSession.UserOf`.
internal sealed class SessionManager(
    PassTunnelCore core, Func<string, CheckedConfig, Credentials?, ISession> make, Func<uint, string?> userOf)
{
    /// <param name="Place">The Windows session it was started in.</param>
    /// <param name="SignedIn">Who was signed in there then. Empty for one without a sign-in, as that of a service or a scheduled task.</param>
    private sealed record Current(ISession Session, uint Place, string? SignedIn);

    private readonly object gate = new();

    /// One config at a time for each user: checking one costs processor time.
    private readonly Quota checks = new(perUser: 1, total: 8);
    private Current? current;
    private bool stopping;
    private string? lastOwner;
    private Reply lastEnd = new("disconnected");

    public async Task<Reply> Handle(Caller caller, Request request)
    {
        var user = caller.User;
        switch (request.Op)
        {
            case "status":
                lock (gate)
                {
                    if (current == null) return lastOwner == user ? lastEnd : new Reply("disconnected");
                    return current.Session.Owner == user ? current.Session.Status : new Reply("in_use");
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
                return await session.Ended;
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
            if (current?.Place == place) current.Session.RequestStop(Reasons.SignedOut);
    }

    /// For a sign-out that nobody told the service of, for example because it came before the session was there. Called every few seconds.
    /// If Windows does not say who is signed in, the session goes on.
    public void CheckSignedIn()
    {
        Current? seen;
        lock (gate) seen = current;
        if (seen?.SignedIn != null && userOf(seen.Place) is { } now && now != seen.SignedIn) seen.Session.RequestStop(Reasons.SignedOut);
    }

    private async Task<Reply> Connect(Caller caller, Request request)
    {
        var user = caller.User;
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
                    Log.Write($"session ended: {end}");
                    lock (gate)
                    {
                        current = null;
                        lastOwner = user;
                        lastEnd = end;
                    }
                });
                current = new Current(started, caller.WindowsSession, signedIn);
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
        return await session.Connected;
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
