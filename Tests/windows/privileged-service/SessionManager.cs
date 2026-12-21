namespace PassTunnel.WindowsPrototype;

/// One tunnel for the whole machine. It belongs to the user who started it.
internal sealed class SessionManager(StateDirectory state)
{
    private readonly object gate = new();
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
                return await Connect(user, ConfigPolicy.Parse(request.Config ?? ""));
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

    private async Task<Reply> Connect(string user, Profile profile)
    {
        Session session;
        lock (gate)
        {
            if (stopping) return new Reply("service_stopping");
            if (current != null) return new Reply(current.Owner == user ? "already_connected" : "in_use");
            session = current = new Session(user, profile, state);
            session.Start(end =>
            {
                Log.Write($"session ended: {end}");
                lock (gate)
                {
                    current = null;
                    lastOwner = user;
                    lastEnd = end;
                }
            });
        }
        Log.Write($"session started for {user}");
        return await session.Connected;
    }
}
