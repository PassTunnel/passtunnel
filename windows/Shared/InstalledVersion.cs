using System.Reflection;

namespace PassTunnel.Shared;

/// What the installer has written down in `HKLM\SOFTWARE\PassTunnel`, where only administrators can change it, and what may take its place.
/// <param name="Version">The version before, when the last installation was cut off. Null: nothing is installed.</param>
/// <param name="IsUnfinished">The last installation was cut off, or is at work.</param>
public sealed record InstalledVersion(ReleaseVersion? Version, bool IsUnfinished)
{
    public const string Key = @"SOFTWARE\PassTunnel";

    /// Beside `Version`, while an installation is not finished: the version before, or no text when there was none.
    public const string Unfinished = "Unfinished";

    /// An installer has this file open as long as it runs, and it is gone with it. In the folder beside the installed one, which administrators alone can open.
    public const string Lock = "lock";

    /// <summary>Whether an installer is just exchanging the files, and may still go back.</summary>
    /// <param name="folder">The installed one.</param>
    public static bool IsAtWork(Func<string, object?> get, string folder) => Read(get).IsUnfinished && File.Exists(Path.Combine(Path.TrimEndingDirectorySeparator(folder) + ".setup", Lock));

    /// <param name="get">Null for a value that is not there.</param>
    public static InstalledVersion Read(Func<string, object?> get)
    {
        var before = get(Unfinished);
        return new(ReleaseVersion.Parse((before as string ?? get("Version") as string) ?? ""), before != null);
    }

    /// Strictly newer. After an installation that was cut off, the installer goes back to the version before by itself. Newer files can be there then, and
    /// nothing older may take their place, but the same version can: it finishes the work.
    /// <param name="files">The version of the program that asks, which is one of the installed ones.</param>
    public bool GivesWayTo(ReleaseVersion version, ReleaseVersion? files) => Version != null && version > Version && !(IsUnfinished && version < files);

    /// The build adds the commit after a "+".
    public static ReleaseVersion? Of(Assembly program) =>
        ReleaseVersion.Parse(program.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]);
}

/// How the last update ended: `1.9.0 0 2026-12-23T10:00:00Z`, with `-` in the middle while it works.
public static class UpdateResult
{
    /// `Last`: of the last one that was started. `Done`: version and time of the last one that worked.
    public const string Last = "LastUpdate", Done = "Updated";

    /// There as long as the setup of a silent update has looked at everything and waits only for the app to end, which then ends itself (issue #462).
    public const string WaitsForApp = "WaitsForApp";

    /// The setup's exit code when the app or the command did not end for it.
    public const int AppOpen = 28;

    /// The setup's exit codes for a bad moment: files in use, a connection, an open app. Nothing has failed and nothing was changed then.
    public static bool IsOnlyLater(int code) => code is 25 or 27 or AppOpen;
}
