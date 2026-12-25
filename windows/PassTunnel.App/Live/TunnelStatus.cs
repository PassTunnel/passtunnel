using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the service says about one profile, for the window and the command line alike. Which profiles are connected is the service's word alone.
internal sealed record TunnelStatus(string State, DateTimeOffset? Since, string? Ip, long? ConnectMilliseconds, SessionEnd? LastEnd)
{
    /// Every connection of this user, and how the last one of each profile ended. What the reply says besides is about one of them.
    /// <exception cref="ServiceFailure">There is no reply, or one that says nothing of this. Nobody may take that for the end of a connection.</exception>
    public static async Task<Reply> Read(IService service, TimeProvider time)
    {
        var reply = await service.Send(new Request("status", All: true)).WaitAsync(TimeSpan.FromSeconds(10), time);
        return reply.Sessions != null ? reply : throw new ServiceFailure(null, false);
    }

    /// Null when there is none.
    public static Reply? SessionOf(string profile, Reply reply) => reply.Sessions?.FirstOrDefault(session => session.ProfileId == profile);

    public static SessionEnd? EndOf(string profile, Reply reply) => reply.Ends?.FirstOrDefault(end => end.ProfileId == profile);

    /// The service gives the detail of an end only in `Ends`, and not always.
    public static bool IsSame(SessionEnd one, SessionEnd? other) => one with { Detail = null } == (other == null ? null : other with { Detail = null });

    public static TunnelStatus For(StoredProfile profile, Reply reply)
    {
        if (profile.IsAccount) return new("disconnected", null, null, null, null);
        var last = EndOf(profile.Id, reply);
        return SessionOf(profile.Id, reply) switch
        {
            { Code: "connected" } session => new("connected", session.Since, session.Tunnel?.Address, session.ConnectMilliseconds, last),
            { Code: "connecting" } => new("connecting", null, null, null, last),
            _ => new("disconnected", null, null, null, last)
        };
    }
}
