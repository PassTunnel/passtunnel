using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.Shared;

namespace PassTunnel.App.Windows;

/// Has the installed PassTunnel.Setup do the rest as administrator. It lies where only administrators can change it, and it takes no path
/// from here: it looks for the two files itself and starts the installer only if it is the one with the version and the hash that it is told.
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

    /// As PassTunnel.Setup decides it too, which has the rights to. The service tells nobody about somebody else's connection, but Windows
    /// tells everybody which programs run.
    public bool HasConnection => Runs(Path.Combine(Folder, "openvpn", "openvpn.exe"));

    /// Any program can have the same name, but not the same path: only administrators can write in these folders. One whose path Windows does not say counts.
    private static bool Runs(string program)
    {
        var end = @"\" + program[Path.GetPathRoot(program)!.Length..];
        var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program));
        try { return found.Any(process => PathOf(process.Id) is not { } path || path.EndsWith(end, StringComparison.OrdinalIgnoreCase)); }
        finally { foreach (var process in found) process.Dispose(); }
    }

    /// With Windows' own name for the drive: `\Device\HarddiskVolume3\Program Files\...`. Opening the process of another user needs rights, and this does not.
    private static unsafe string? PathOf(int process)
    {
        const int processImageName = 88;
        var name = new char[1024];
        fixed (char* buffer = name)
        {
            var question = new ProcessImageName { Process = process, Size = (ushort)(name.Length * sizeof(char)), Text = buffer };
            return NtQuerySystemInformation(processImageName, ref question, sizeof(ProcessImageName), out _) == 0 ? new(name, 0, question.Length / sizeof(char)) : null;
        }
    }

    public Task<UpdateProblem?> Start(UpdateStatement chosen, bool endsConnection) => Task.Run(() =>
    {
        const int cancelled = 1223, wrongFile = 23, notNewer = 20, inUse = 25;
        try
        {
            using var setup = Process.Start(new ProcessStartInfo(Setup, $"update {chosen.Version} {chosen.Sha256}{(endsConnection ? " --ends-connection" : "")}")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory
            });
            if (setup == null) return UpdateProblem.Failed;
            // It ends by itself after some minutes. Until then nobody knows whether the installer starts.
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

    public LastUpdate? Last
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\PassTunnel");
                // The copy of the setup that waits for the installer, and the installer.
                return LastUpdate.Read(key?.GetValue("LastUpdate") as string, Runs(Path.Combine(Folder + ".update", "PassTunnel.Setup.exe")) || Runs(Path.Combine(Folder + ".update", "installer.exe")));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    /// SYSTEM_PROCESS_ID_INFORMATION, with its UNICODE_STRING.
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ProcessImageName
    {
        public nint Process;
        public ushort Length, Size;
        public char* Text;
    }

    [DllImport("ntdll")] private static extern int NtQuerySystemInformation(int what, ref ProcessImageName question, int size, out int length);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
