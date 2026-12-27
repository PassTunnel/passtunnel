using System.Text.Json;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the connection of each profile had the last time: its address, networks and DNS. Most of that comes from the server, so before a connect nothing
/// else tells whether it would overlap with a connection that is up. For that question alone: the service decides about each connect anew.
public sealed class Networks
{
    private const string FileName = "networks.json";

    private readonly IFiles files;
    private Dictionary<string, Last> known = [];

    /// What this process knows and could not write, with what was there before. Null for a profile that is gone. It holds until the app ends, or somebody else
    /// writes something newer.
    private readonly Dictionary<string, (Last? Before, Last? Now)> unsaved = [];

    /// <param name="IsWhole">Whether it has all that the server wanted, together with what is known from before. Otherwise the file of the profile can have more.</param>
    public sealed record Last(TunnelInfo Tunnel, bool IsWhole);

    public Networks(IFiles files)
    {
        this.files = files;
        Read();
    }

    /// The app and the command line both write it.
    /// <returns>Whether this is all that is there. Otherwise somebody else can have written more, and what is known here must not take its place.</returns>
    private bool Read()
    {
        var isAll = true;
        try
        {
            if (files.Read(FileName) is { } data) known = JsonSerializer.Deserialize<Dictionary<string, Last>>(data, Strict) ?? [];
        }
        // Nobody is asked until the next connect then. A damaged one has nothing for anybody.
        catch (Exception e) when (ProfileStore.IsDamage(e)) { isAll = e is not (IOException or UnauthorizedAccessException); }
        foreach (var (profile, (before, last)) in unsaved.ToList())
        {
            var there = Find(profile);
            // The second one if the file could not be read.
            if (IsSame(there, before) || IsSame(there, last)) Set(profile, last);
            else unsaved.Remove(profile);
        }
        return isAll;
    }

    private void Set(string profile, Last? last)
    {
        if (last == null) known.Remove(profile);
        else known[profile] = last;
    }

    private static readonly JsonSerializerOptions Strict = new() { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    public Last? Find(string profile) => known.GetValueOrDefault(profile);

    /// <param name="isWhole">Whether it has all that the server wanted. Otherwise what it had before still counts: a route or a name is left out because
    /// of another connection, for example, and that is what the question is about.</param>
    public void Remember(string profile, TunnelInfo tunnel, bool isWhole)
    {
        using var alone = Alone();
        var mayWrite = Read() && alone != null;
        var before = Find(profile);
        if (!isWhole && before != null) (tunnel, isWhole) = (Together(tunnel, before.Tunnel), before.IsWhole);
        if (IsSame(before, new(tunnel, isWhole))) return;
        Change(profile, new(tunnel, isWhole), mayWrite);
    }

    /// The profile is gone, or its file is another one.
    /// <param name="isHeld">Whoever asks for this holds the files.</param>
    public void Forget(string profile, bool isHeld = false)
    {
        using var alone = isHeld ? null : Alone();
        var mayWrite = Read() && (isHeld || alone != null);
        if (known.ContainsKey(profile)) Change(profile, null, mayWrite);
    }

    private void Change(string profile, Last? last, bool mayWrite)
    {
        unsaved[profile] = (unsaved.TryGetValue(profile, out var old) ? old.Before : Find(profile), last);
        Set(profile, last);
        // This would take away what the other one has written, or is about to write.
        if (!mayWrite) return;
        try
        {
            files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(known));
            unsaved.Clear();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private IDisposable? Alone()
    {
        try { return files.Alone(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static TunnelInfo Together(TunnelInfo tunnel, TunnelInfo before)
    {
        if (!IsFull(tunnel)) tunnel = tunnel with { Routes = [.. tunnel.Routes.Union(before.Routes.Where(route => route != All))] };
        if (before.DnsServers.Length == 0) return tunnel;
        if (tunnel.DnsServers.Length == 0) return tunnel with { DnsServers = before.DnsServers, DnsDomains = before.DnsDomains };
        // Without a domain it is for every name.
        return tunnel with { DnsDomains = tunnel.DnsDomains.Length == 0 || before.DnsDomains.Length == 0 ? [] : [.. tunnel.DnsDomains.Union(before.DnsDomains)] };
    }

    private const string All = "0.0.0.0/0";
    private static bool IsFull(TunnelInfo tunnel) => tunnel.Routes is [All];

    private static bool IsSame(Last? one, Last? other) => one == null || other == null ? one == other : one.IsWhole == other.IsWhole && IsSame(one.Tunnel, other.Tunnel);

    private static bool IsSame(TunnelInfo one, TunnelInfo other) =>
        one.Address == other.Address && one.Routes.SequenceEqual(other.Routes) && one.DnsServers.SequenceEqual(other.DnsServers) && one.DnsDomains.SequenceEqual(other.DnsDomains);
}
