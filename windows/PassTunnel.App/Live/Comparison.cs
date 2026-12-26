using System.Security.Cryptography;
using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What a VPN would take that others have, for the window and the command line alike. It goes by the file of the profile and by what the server
/// gave it the last time.
/// <param name="knowsLast">Without it only the file counts: the server may give something else now.</param>
internal sealed class Comparison(ProfileStore store, Library library, Networks networks, bool knowsLast = true)
{
    /// What the profile would take that each of these tunnels has, in their order.
    /// <param name="tunnels">Each with what the service has left out. Null for one that is not up: what that gets is decided when it comes.</param>
    public IReadOnlyList<TunnelOverlap> With(string profile, IReadOnlyList<(string? Profile, TunnelInfo Tunnel, IReadOnlyList<string>? LeftOut)> tunnels)
    {
        if (tunnels.Count == 0 || store.Find(profile) is not { IsAccount: false } stored) return [];
        byte[]? config = null;
        try
        {
            config = store.Config(stored);
            var last = knowsLast ? networks.Find(profile) : null;
            return [.. tunnels.Select(other => With(config, last, other.Profile, other.Tunnel, other.LeftOut))];
        }
        // Nothing to ask about then. The connect says what is wrong with the profile.
        catch (Exception e) when (e is CryptographicException or RefusedInput or CoreException or InvalidDataException or JsonException) { return []; }
        finally { SecretBytes.Wipe(config); }
    }

    private TunnelOverlap With(byte[] config, Networks.Last? last, string? other, TunnelInfo tunnel, IReadOnlyList<string>? leftOut)
    {
        // Its own lines say what goes past it, if the service did not leave that out.
        byte[]? otherConfig = null;
        try
        {
            try { otherConfig = leftOut != null && other != null && store.Find(other) is { IsAccount: false } stored ? store.Config(stored) : null; }
            catch (Exception e) when (e is CryptographicException or InvalidDataException) { }
            return library.Overlap(config, last?.Tunnel, last is { IsWhole: false }, tunnel, leftOut ?? [], otherConfig);
        }
        finally { SecretBytes.Wipe(otherConfig); }
    }

    /// The same for all connections in a reply to `status`, except one of the profile itself.
    public IReadOnlyList<(Reply Other, TunnelOverlap Overlap)> With(string profile, Reply reply)
    {
        var others = reply.Sessions!.Where(session => session is { Code: "connected", Tunnel: not null } && session.ProfileId != profile).ToList();
        return [.. others.Zip(With(profile, [.. others.Select(session => (session.ProfileId, session.Tunnel!, (IReadOnlyList<string>?)(session.LeftOut ?? [])))]))];
    }

    /// For a connect that nobody can be asked about any more. From what the service has just said: another program can have connected too.
    public Failure? Conflict(string profile, Reply reply)
    {
        foreach (var (other, overlap) in With(profile, reply))
        {
            var name = other.ProfileId == null ? null : store.Find(other.ProfileId)?.Name;
            if (overlap.AddressNetwork != null) return Failures.SameNetwork(name);
            if (overlap.TrafficConflict) return Failures.BothTakeAllTraffic(name);
        }
        return null;
    }
}
