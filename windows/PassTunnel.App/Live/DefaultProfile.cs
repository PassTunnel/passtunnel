using System.Text.Json;

namespace PassTunnel.App.Live;

/// The profile that a command means when it names none. The app has no use for it.
public static class DefaultProfile
{
    private const string FileName = "default.json";

    private sealed record Saved(string Profile);

    /// Null when there is none. It can be one that is no longer there.
    public static string? Read(IFiles files)
    {
        try { return files.Read(FileName) is { } data ? JsonSerializer.Deserialize<Saved>(data)?.Profile : null; }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return null; }
    }

    public static void Set(IFiles files, string profile)
    {
        using var alone = files.Alone();
        files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(new Saved(profile)));
    }

    /// The profile is gone, and a new one can get its id.
    public static void Forget(IFiles files, string profile)
    {
        try
        {
            if (Read(files) != profile) return;
            using var alone = files.Alone();
            if (Read(files) == profile) files.Delete(FileName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
