using System.Text.Json;

namespace PassTunnel.App.Live;

/// The sign-ins to Cisco AnyConnect servers that the service never hears of, because they go on or failed in the app: for `passtunnel status`. Nothing in the
/// app reads the file.
/// <param name="Process">The app that wrote it, with its start: without that one, nobody signs in.</param>
/// <param name="Failure">As `kind` in docs/CLI-JSON.md. Null while the sign-in goes on.</param>
/// <param name="Sent">Whether the server got the password or a code, or may have.</param>
/// <param name="ServerCert">The key that the server showed, if it is about that.</param>
internal sealed record SignInRecord(
    string Profile, int Process, DateTimeOffset Started, DateTimeOffset At, string? Failure = null, bool Sent = false, string? ServerCert = null)
{
    private const string FileName = "sign-ins.json";

    public static SignInRecord New(string profile, DateTimeOffset at) => new(profile, AppProcess.Id, AppProcess.Started, at);
    public bool IsAlive => AppProcess.IsAlive(Process, Started);

    public static IReadOnlyList<SignInRecord> Load(IFiles files)
    {
        try { return Read(files); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// Nothing in one that is damaged: the command makes nothing of it either.
    private static IReadOnlyList<SignInRecord> Read(IFiles files)
    {
        try { return files.Read(FileName) is { } data ? JsonSerializer.Deserialize<SignInRecord[]>(data) ?? [] : []; }
        catch (Exception e) when (e is not (IOException or UnauthorizedAccessException) && ProfileStore.IsDamage(e)) { return []; }
    }

    /// Of a profile that is deleted, or before a new one gets the name of one that was.
    /// <returns>Whether nothing of it is left.</returns>
    public static bool Forget(IFiles files, string profile)
    {
        Put(files, profile, null);
        try { return Read(files).All(record => record.Profile != profile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Replaces what there is of this profile.
    /// <param name="next">Null: nothing to say.</param>
    public static void Put(IFiles files, string profile, SignInRecord? next)
    {
        try
        {
            var all = Load(files);
            var others = all.Where(record => record.Profile != profile).ToList();
            if (next == null && others.Count == all.Count) return;
            SignInRecord[] now = next == null ? [.. others] : [.. others, next];
            if (now.Length == 0) files.Delete(FileName);
            else files.Write(FileName, JsonSerializer.SerializeToUtf8Bytes(now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Only the command line misses it. */ }
    }
}

/// This app, and whether the one that wrote a file still runs. Windows gives the number of a process that has ended to another one.
internal static class AppProcess
{
    public static int Id { get; }
    public static DateTimeOffset Started { get; }

    static AppProcess()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        (Id, Started) = (process.Id, process.StartTime.ToUniversalTime());
    }

    public static bool IsAlive(int id, DateTimeOffset started)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return Math.Abs((process.StartTime.ToUniversalTime() - started).TotalSeconds) < 2;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}
