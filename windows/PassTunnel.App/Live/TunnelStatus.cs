using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// The pipe supplies the identity as well as the state. A file left by a previous app cannot identify a tunnel.
internal sealed record TunnelStatus(string State, DateTimeOffset? Since, string? Ip, long? ConnectMilliseconds, SessionEnd? LastEnd)
{
    public static Task<Reply> Read(IService service, TimeProvider time) =>
        service.Send(new Request("status")).WaitAsync(TimeSpan.FromSeconds(10), time);

    public static TunnelStatus For(StoredProfile profile, Reply reply)
    {
        var last = !profile.IsAccount && reply.LastEnd?.ProfileId == profile.Id ? reply.LastEnd : null;
        if (!profile.IsAccount && reply.ProfileId == profile.Id)
        {
            if (reply.Code == "connected")
                return new("connected", reply.Since, reply.Tunnel?.Address, reply.ConnectMilliseconds, last);
            if (reply.Code == "connecting") return new("connecting", null, null, null, last);
        }
        return new("disconnected", null, null, null, last);
    }
}
