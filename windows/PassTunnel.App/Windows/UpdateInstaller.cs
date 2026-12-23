using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.Shared;

namespace PassTunnel.App.Windows;

/// Has the installed PassTunnel.Setup do the rest as administrator. It lies where only administrators can change it, and it takes no path and no version
/// from here: it looks for the two files itself, copies them to a place that nobody else can write to, and checks them there again.
internal sealed class UpdateInstaller : IUpdateInstaller
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PassTunnel");
    private static readonly string Setup = Path.Combine(Folder, "PassTunnel.Setup.exe");

    public static Updater OfThisBuild => new(GitHubReleases.OfThisBuild, new UpdateFolder(DiskFiles.DefaultRoot), new UpdateInstaller(), UpdateKey.Built, SettingsState.AppVersion);

    public bool IsInstalled => string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Folder, StringComparison.OrdinalIgnoreCase) && File.Exists(Setup);

    /// The setup takes the files of the person whose desktop it is. With `runas`, that can be somebody else than the user of this program.
    public bool HasDesktop
    {
        get
        {
            const uint queryLimited = 0x1000, query = 0x8;
            var window = GetShellWindow();
            if (window == 0) return false;
            _ = GetWindowThreadProcessId(window, out var id);
            var process = OpenProcess(queryLimited, false, id);
            if (process == 0) return false;
            try
            {
                if (!OpenProcessToken(process, query, out var token)) return false;
                try
                {
                    using var theirs = new System.Security.Principal.WindowsIdentity(token);
                    using var mine = System.Security.Principal.WindowsIdentity.GetCurrent();
                    return theirs.User == mine.User;
                }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }
    }

    public Task<UpdateProblem?> Start() => Task.Run(() =>
    {
        const int cancelled = 1223, wrongFile = 23, notNewer = 20, inUse = 25;
        try
        {
            using var setup = Process.Start(new ProcessStartInfo(Setup, "update")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory
            });
            if (setup == null) return UpdateProblem.Failed;
            setup.WaitForExit();
            return setup.ExitCode switch
            {
                0 => (UpdateProblem?)null,
                wrongFile or notNewer => UpdateProblem.NotGenuine,
                inUse => UpdateProblem.Busy,
                _ => UpdateProblem.Failed
            };
        }
        catch (Win32Exception e) { return e.NativeErrorCode == cancelled ? UpdateProblem.Declined : UpdateProblem.Failed; }
        catch (InvalidOperationException) { return UpdateProblem.Failed; }
    });

    /// `1.9.0 0 2026-12-23T10:00:00Z`, with `-` in the middle while it works.
    public LastUpdate? Last
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\PassTunnel");
                if ((key?.GetValue("LastUpdate") as string)?.Split(' ') is not [var name, var result, var at] || ReleaseVersion.Parse(name) is not { } version
                    || !DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return null;
                if (int.TryParse(result, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)) return new(version, code, time);
                // Of one that was ended in the middle nobody has written the end.
                var setups = Process.GetProcessesByName("PassTunnel.Setup");
                foreach (var setup in setups) setup.Dispose();
                return new(version, setups.Length == 0 ? 1 : null, time);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
