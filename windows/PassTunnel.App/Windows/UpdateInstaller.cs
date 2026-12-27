using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;

namespace PassTunnel.App.Windows;

/// Hands an update to the service, or has the installed PassTunnel.Setup do the rest as administrator. It lies where only administrators can change it, and it takes no path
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
    /// One question too many is better than none.
    public bool HasConnection => Runs(Path.Combine(Folder, "openvpn", "openvpn.exe"), ifUnknown: true);

    public bool IsOpenElsewhere
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            var session = self.SessionId;
            return Runs(Path.Combine(Folder, "PassTunnel.exe"), ifUnknown: true, process => process.SessionId != session);
        }
    }

    /// Any program can have the same name, but not the same path: only administrators can write in these folders.
    /// <param name="ifUnknown">What a process with this name counts as when Windows does not say its path.</param>
    private static unsafe bool Runs(string program, bool ifUnknown, Func<Process, bool>? which = null)
    {
        // `C:` is `\Device\HarddiskVolume3`. A drive can have several names, each with a zero behind it, and the first one counts.
        var name = new char[1024];
        fixed (char* buffer = name)
            if (QueryDosDeviceW(program[..2], buffer, (uint)name.Length) == 0) return ifUnknown;
        var whole = new string(name, 0, Array.IndexOf(name, '\0')) + program[2..];
        var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(program));
        try { return found.Any(process => which?.Invoke(process) != false && (PathOf(process.Id)?.Equals(whole, StringComparison.OrdinalIgnoreCase) ?? ifUnknown)); }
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

    public async Task<Reply> Hand(byte[] statement, bool inBackground, Stream installer)
    {
        try
        {
            return await Task.Run(() =>
            {
                UpdateWindow.Prepare();
                return PipeClient.Update(statement, inBackground, installer);
            });
        }
        catch (Exception e) { throw PipeService.Explain(e, ServiceManager.IsInstalled); }
    }

    public Task<UpdateProblem?> Start(UpdateStatement chosen, bool endsConnection) => Task.Run(() =>
    {
        const int cancelled = 1223, wrongFile = 23, notNewer = 20, inUse = 25;
        UpdateWindow.Prepare();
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

    // The copy of the setup that waits for the installer, and the installer.
    public LastUpdate? Last => Recorded(values => LastUpdate.Read(() => values(UpdateResult.Last) as string,
        () => new[] { "PassTunnel.Setup.exe", "installer.exe" }.Any(program => Runs(Path.Combine(Folder + ".update", program), ifUnknown: false))));

    public bool WaitsForApp => Recorded(values => values(UpdateResult.WaitsForApp)) != null;

    /// For an app that has just been started. It would be in the way of the files, and the update would fail.
    public static bool IsAtWork => new UpdateInstaller() is { IsInstalled: true, Last.ExitCode: null };

    public LastUpdate? Updated => Recorded(values => LastUpdate.ReadDone(values(UpdateResult.Done) as string));

    /// Not while an installer is still at it.
    public ReleaseVersion? Unfinished => Recorded(values => InstalledVersion.Read(values) is { IsUnfinished: true, Version: { } before } ? before : null) is { } version && Last is not { ExitCode: null } ? version : null;

    private static T? Recorded<T>(Func<Func<string, object?>, T?> read) where T : class
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(InstalledVersion.Key);
            return key == null ? null : read(name => key.GetValue(name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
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
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern unsafe uint QueryDosDeviceW(string drive, char* target, uint size);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("kernel32", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
