using System.Text.Json;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// The settings on disk. "Start with Windows" is not here: Windows itself knows it.
public sealed record Preferences(bool WaitForFreshCode = true, bool NotifyOnDrop = true, int ClearCodeSeconds = 60, AppTheme Theme = AppTheme.System,
    bool CheckForUpdates = true)
{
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

/// Which profile the service is connecting, for an app that starts again while the connection is up. The service does not know profiles.
public sealed record SessionRecord(string Profile, DateTimeOffset Since, DateTimeOffset SentAt)
{
    private const string FileName = "session.json";

    public static SessionRecord? Load(IFiles files)
    {
        try { return files.Read(FileName) is { } data ? JsonSerializer.Deserialize<SessionRecord>(data) : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return null; }
    }

    public void Save(IFiles files) => files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(this));
    public static void Delete(IFiles files) => files.Delete(FileName);
}
