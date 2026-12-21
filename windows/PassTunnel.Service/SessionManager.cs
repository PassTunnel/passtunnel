using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// One tunnel for the whole machine. It belongs to the user who started it.
internal sealed class SessionManager(StateDirectory state, PassTunnelCore core)
{
    private readonly object gate = new();

    /// One config at a time for each user: checking one costs processor time.
    private readonly Quota checks = new(perUser: 1, total: 8);
    private Session? current;
    private bool stopping;
    private string? lastOwner;
    private Reply lastEnd = new("disconnected");

    public async Task<Reply> Handle(string user, Request request)
    {
        switch (request.Op)
        {
            case "status":
                lock (gate)
                {
                    if (current == null) return lastOwner == user ? lastEnd : new Reply("disconnected");
                    return current.Owner == user ? current.Status : new Reply("in_use");
                }
            case "connect":
                return await Connect(user, request);
            case "disconnect":
                Session session;
                lock (gate)
                {
                    if (current == null) return new Reply("not_connected");
                    if (current.Owner != user) return new Reply("not_owner");
                    session = current;
                }
                session.RequestStop();
                return await session.Ended;
            default:
                return new Reply("bad_request");
        }
    }

    public void Shutdown()
    {
        Session? session;
        lock (gate)
        {
            stopping = true;
            session = current;
        }
        session?.RequestStop();
        session?.Ended.Wait();
    }

    private async Task<Reply> Connect(string user, Request request)
    {
        // Before the config is checked, which is the expensive part.
        lock (gate)
            if (Obstacle(user) is { } obstacle) return obstacle;
        if (!checks.TryTake(user)) return new Reply("busy");
        CheckedConfig config;
        Credentials? credentials;
        try { (config, credentials) = Prepare(request, () => ConfigPolicy.Check(core, request.Config ?? [])); }
        finally { checks.Return(user); }

        Session? session = null;
        try
        {
            lock (gate)
            {
                if (Obstacle(user) is { } obstacle) return obstacle;
                var started = new Session(user, config, credentials, state);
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
                session = current = started;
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
        : current != null ? new Reply(current.Owner == user ? "already_connected" : "in_use")
        : null;
}
