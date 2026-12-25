using System.Text.Json;

namespace PassTunnel.App.Live;

/// What the app does about a connection that was lost, for `passtunnel status`. Nothing in the app reads it, so nothing goes on after a restart. The file
/// has a list of them, one for each profile.
/// <param name="Process">The app that wrote it, with its start: without that one, nobody reconnects.</param>
/// <param name="Try">The one that waits or runs, counted from 1.</param>
/// <param name="NextTryAt">Null while it runs, and without a network.</param>
/// <param name="Stopped">Why it gave up, in the words of `Reconnector.WordOf`.</param>
internal sealed record ReconnectRecord(
    string Profile, int Process, DateTimeOffset Started, string Phase, int Try, int Of, DateTimeOffset? NextTryAt = null, DateTimeOffset? StoppedAt = null,
    string? Stopped = null)
{
    public const string Waiting = "waiting", NoNetwork = "no_network", Connecting = "connecting", GaveUp = "stopped";
    private const string FileName = "reconnect.json";

    public static ReconnectRecord New(string profile, string phase, int number, int of) => new(profile, AppProcess.Id, AppProcess.Started, phase, number, of);

    public static IReadOnlyList<ReconnectRecord> Load(IFiles files)
    {
        try { return files.Read(FileName) is { } data ? JsonSerializer.Deserialize<ReconnectRecord[]>(data) ?? [] : []; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return []; }
    }

    public static void Save(IFiles files, IReadOnlyCollection<ReconnectRecord> all)
    {
        if (all.Count == 0)
        {
            Delete(files);
            return;
        }
        try { files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(all)); }
        // Better nothing than what is no longer so.
        catch (Exception) { Delete(files); }
    }

    public static void Delete(IFiles files)
    {
        try { files.Delete(FileName); }
        catch (Exception) { /* The command asks whether the app of it still runs. */ }
    }

    public bool IsAlive => AppProcess.IsAlive(Process, Started);
}
