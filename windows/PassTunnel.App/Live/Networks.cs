using System.Text.Json;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the connection of each profile had the last time: its address, networks and DNS. Most of that comes from the server, so before a connect nothing
/// else tells whether it would overlap with a connection that is up. For that question alone: the service decides about each connect anew.
public sealed class Networks
{
    private const string FileName = "networks.json";

    private readonly IFiles files;
    private readonly Dictionary<string, TunnelInfo> known = [];

    public Networks(IFiles files)
    {
        this.files = files;
        try
        {
            if (files.Read(FileName) is { } data) known = JsonSerializer.Deserialize<Dictionary<string, TunnelInfo>>(data, Strict) ?? [];
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { /* Then nobody is asked until the next connect. */ }
    }

    private static readonly JsonSerializerOptions Strict = new() { RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };

    public TunnelInfo? Find(string profile) => known.GetValueOrDefault(profile);

    /// <param name="isWhole">Whether it has all that the server wanted. Otherwise what it had before still counts: a route is left out because
    /// of another connection, for example, and that is what the question is about.</param>
    public void Remember(string profile, TunnelInfo tunnel, bool isWhole)
    {
        if (!isWhole && Find(profile) is { } before && !IsFull(tunnel)) tunnel = tunnel with { Routes = [.. tunnel.Routes.Union(before.Routes.Where(route => route != All))] };
        if (Find(profile) is { } last && IsSame(last, tunnel)) return;
        known[profile] = tunnel;
        Save();
    }

    /// The profile is gone, or its file is another one.
    public void Forget(string profile)
    {
        if (known.Remove(profile)) Save();
    }

    private const string All = "0.0.0.0/0";
    private static bool IsFull(TunnelInfo tunnel) => tunnel.Routes is [All];

    private static bool IsSame(TunnelInfo one, TunnelInfo other) =>
        one.Address == other.Address && one.Routes.SequenceEqual(other.Routes) && one.DnsServers.SequenceEqual(other.DnsServers) && one.DnsDomains.SequenceEqual(other.DnsDomains);

    private void Save()
    {
        try { files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(known)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* It holds until the app ends. */ }
    }
}
