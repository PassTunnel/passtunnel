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
        try { return Read(files); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// None if the file is damaged.
    /// <exception cref="IOException">Nobody knows what is in it. So is `UnauthorizedAccessException`.</exception>
    private static IReadOnlyList<SessionRecord> Read(IFiles files)
    {
        if (files.Read(FileName) is not { } data) return [];
        try
        {
            // Up to version 1.9.1 there was one, without a list around it.
            return data is [(byte)'{', ..] ? [JsonSerializer.Deserialize<SessionRecord>(data)!] : [.. (JsonSerializer.Deserialize<SessionRecord?[]>(data) ?? []).OfType<SessionRecord>()];
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return []; }
    }

    /// Of this one connection. That of another one says nothing about it.
    public static SessionRecord? Find(IFiles files, string profile, string? session) =>
        session == null ? null : Load(files).FirstOrDefault(record => record.Profile == profile && record.Session == session);

    /// <param name="isUp">The service has one connection for each profile. So once this one is up, any before it is over. One after it is not: whoever writes this
    /// can have asked the service a while ago. If somebody wanted the end of this very one, that stays so, whatever this process knows.</param>
    /// <returns>False when an older record of this connection may still be there.</returns>
    public bool Save(IFiles files, bool isUp) =>
        Change(files, record => record.Profile == Profile && (record.Session == Session || isUp && record.SentAt <= SentAt), this, IsUnwanted);

    /// <param name="isUnwanted">Nobody wants this connection any more, and its record says otherwise.</param>
    public static bool Forget(IFiles files, string profile, string? session, bool isUnwanted = false) =>
        Change(files, record => record.Profile == profile && record.Session == session, null, isUnwanted);

    private static bool Change(IFiles files, Predicate<SessionRecord> isOver, SessionRecord? next, bool isUnwanted)
    {
        try
        {
            using var alone = files.Alone();
            List<SessionRecord> all = next == null ? [] : [next];
            try
            {
                var before = Read(files);
                if (next is { IsUnwanted: false } && before.Any(record => record.Profile == next.Profile && record.Session == next.Session && record.IsUnwanted))
                    all = [next with { IsUnwanted = true }];
                all = [.. before.Where(record => !isOver(record)), .. all];
                if (all.Count == 0) files.Delete(FileName);
                else if (!all.SequenceEqual(before)) files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(all));
            }
            // An app that starts again would believe what is still there, and connect again after a loss. Without any record it does not. The others get theirs
            // back if that works now: a full disk has room again.
            catch (Exception) when (isUnwanted)
            {
                files.Delete(FileName);
                try { if (all.Count > 0) files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(all)); }
                catch (Exception) { /* Then they count as those of a stranger, which nobody connects again by himself. */ }
            }
            return true;
        }
        // The records of everybody are in it, so whoever cannot get, read or write it leaves it as it is. A record too many says nothing about another connection,
        // and a connection without a record counts as one of a stranger.
        catch (Exception) { return false; }
    }
}
