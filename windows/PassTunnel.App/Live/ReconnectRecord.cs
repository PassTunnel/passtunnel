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

    private static readonly (int Id, DateTimeOffset Started) self = Self();

    private static (int, DateTimeOffset) Self()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime());
    }

    public static ReconnectRecord New(string profile, string phase, int number, int of) => new(profile, self.Id, self.Started, phase, number, of);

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

    /// Whether the app that wrote it still runs. Windows gives the number of a process that has ended to another one.
    public bool IsAlive
    {
        get
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(Process);
                return Math.Abs((process.StartTime.ToUniversalTime() - Started).TotalSeconds) < 2;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }
    }
}
