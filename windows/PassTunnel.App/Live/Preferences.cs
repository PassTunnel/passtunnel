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

/// What an app that starts again has to know of a connection that is still up. The file has a list of
/// them, one for each profile.
/// <param name="Session">`Reply.SessionId`. Up to version 1.9.1 there was none.</param>
/// <param name="IsUnwanted">The user asked for its end, and the service did not confirm it.</param>
/// <param name="Drops">Set while it is new and was made without the user: how often in a row one before it did not hold.</param>
/// <param name="Target">Cisco AnyConnect: whom it is with. The profile can have another server by now. Up to version 1.9.2 there was none.</param>
/// <param name="IsEdited">`ProfileState.IsEdited`.</param>
public sealed record SessionRecord(
    string Profile, string? Session, DateTimeOffset SentAt, bool IsUnwanted = false, int? Drops = null, SignInTarget? Target = null, bool IsEdited = false)
{
    private const string FileName = "session.json";
    private static readonly JsonSerializerOptions Strict = new() { RespectNullableAnnotations = true };

    public static Dictionary<string, SessionRecord> Load(IFiles files)
    {
        try
        {
            if (files.Read(FileName) is not { } data) return [];
            // Up to version 1.9.1 there was one, without a list around it.
            var all = data is [(byte)'{', ..] ? [JsonSerializer.Deserialize<SessionRecord>(data, Strict)!] : JsonSerializer.Deserialize<SessionRecord[]>(data, Strict)!;
            return all.DistinctBy(record => record.Profile).ToDictionary(record => record.Profile);
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return []; }
    }

    public static void Save(IFiles files, IReadOnlyCollection<SessionRecord> all)
    {
        if (all.Count == 0) files.Delete(FileName);
        else files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(all));
    }

    public static void Delete(IFiles files) => files.Delete(FileName);
}
