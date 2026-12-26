using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.Shared;

namespace PassTunnel.App.Live;

/// The settings on disk. "Start with Windows" is not here: Windows itself knows it.
public sealed record Preferences(bool WaitForFreshCode = true, bool NotifyOnDrop = true, int ClearCodeSeconds = 60, AppTheme Theme = AppTheme.System,
    bool CheckForUpdates = true, bool? Betas = null, bool InstallsAutomatically = true)
{
    /// Whether the app also tells about betas. Whoever has not chosen gets more of what is installed: only a beta tells about the next one.
    public bool GetsBetas(ReleaseVersion own) => Betas ?? own.IsBeta;

    public static readonly IReadOnlyList<int> ClearCodeChoices = [30, 60, 120];

    private const string FileName = "settings.json";

    /// A file that cannot be read gives the settings of a new app.
    public static Preferences Load(IFiles files)
    {
        try
        {
            return files.Read(FileName) is { } data && JsonSerializer.Deserialize<Preferences>(data) is { } read
                && ClearCodeChoices.Contains(read.ClearCodeSeconds) && Enum.IsDefined(read.Theme) ? read : new();
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return new(); }
    }

    public void Save(IFiles files) => files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(this));
}

/// What an app that starts again has to know of a connection that is still up, and what the app and the command line have to know of each other's. The
/// file has a list of them. Both can begin with the same profile at the same moment, and then the service takes one: so each writes only its own.
/// <param name="Session">`Reply.SessionId`. Up to version 1.9.1 there was none.</param>
/// <param name="IsUnwanted">The user asked for its end, and the service did not confirm it.</param>
/// <param name="Drops">Set while it is new and was made without the user: how often in a row one before it did not hold.</param>
public sealed record SessionRecord(string Profile, string? Session, DateTimeOffset SentAt, bool IsUnwanted = false, int? Drops = null)
{
    private const string FileName = "session.json";

    public static IReadOnlyList<SessionRecord> Load(IFiles files)
    {
        try
        {
            if (files.Read(FileName) is not { } data) return [];
            // Up to version 1.9.1 there was one, without a list around it.
            return data is [(byte)'{', ..] ? [JsonSerializer.Deserialize<SessionRecord>(data)!] : JsonSerializer.Deserialize<SessionRecord[]>(data)!;
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return []; }
    }

    /// Of this one connection. That of another one says nothing about it.
    public static SessionRecord? Find(IFiles files, string profile, string? session) =>
        session == null ? null : Load(files).FirstOrDefault(record => record.Profile == profile && record.Session == session);

    /// <param name="isUp">The service has one connection for each profile. So once this one is up, any other is over.</param>
    public void Save(IFiles files, bool isUp) => Change(files, record => record.Profile == Profile && (isUp || record.Session == Session), this);
    public static void Forget(IFiles files, string profile, string? session) => Change(files, record => record.Profile == profile && record.Session == session);

    private static void Change(IFiles files, Predicate<SessionRecord> isOver, SessionRecord? next = null)
    {
        IDisposable alone;
        try { alone = files.Alone(); }
        // The records of everybody are in it, so whoever does not get the files leaves it as it is. A connection without a record counts as one of a stranger.
        catch (Exception) { return; }
        using (alone)
            try
            {
                var before = Load(files);
                var all = before.Where(record => !isOver(record)).ToList();
                if (next != null) all.Add(next);
                if (all.Count == 0) files.Delete(FileName);
                else if (!all.SequenceEqual(before)) files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(all));
            }
            catch (Exception)
            {
                // Only an app that starts again misses them. It must not take a connection for an earlier one.
                try { files.Delete(FileName); }
                catch (Exception) { /* The next start asks the service before it believes a record. */ }
            }
    }
}
