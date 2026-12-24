using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PassTunnel.Setup;

/// The person in front of the screen. The installer itself can run as somebody else, whose name was typed at the question for an administrator.
internal static class Person
{
    /// Null: nobody is signed in where the installer runs, as with remote management.
    public static User? SignedIn()
    {
        var token = ShellToken();
        if (token != 0)
        {
            try
            {
                using var identity = new WindowsIdentity(token);
                return new(identity.Name, identity.User!.Value);
            }
            finally { Native.CloseHandle(token); }
        }
        // Without Windows' own desktop. A process of a service is in session 0, where nobody is.
        const int userName = 5, domainName = 7;
        if (!Native.ProcessIdToSessionId((uint)Environment.ProcessId, out var session)) return null;
        var name = Read(session, userName);
        return string.IsNullOrEmpty(name) ? null : Find($"{Read(session, domainName)}\\{name}");
    }

    /// A person, and no group, computer or service. The name comes back as Windows writes it, and a wrong one is never repeated.
    public static User Find(string name)
    {
        const int isUser = 1;
        if (!UserName.IsPlain(name)) throw new SetupFailed(ExitCode.Usage, "The name of the user has characters that no user name has.");
        var sid = new byte[SecurityIdentifier.MaxBinaryLength];
        var domain = new char[256];
        var (sidSize, domainSize) = (sid.Length, domain.Length);
        if (!Native.LookupAccountNameW(null, name, sid, ref sidSize, domain, ref domainSize, out var kind))
            throw new SetupFailed(ExitCode.Usage, "Windows does not know this user.");
        if (kind != isUser) throw new SetupFailed(ExitCode.Usage, "This is the name of a group or of something else, not of a user.");
        var found = new SecurityIdentifier(sid, 0);
        try { return new(((NTAccount)found.Translate(typeof(NTAccount))).Value, found.Value); }
        catch (Exception e) when (e is IdentityNotMappedException or SystemException) { throw new SetupFailed(ExitCode.Usage, "Windows does not know this user."); }
    }

    /// Whether programs can be started as the person at the desktop.
    public static bool HasDesktop
    {
        get
        {
            var token = ShellToken();
            if (token != 0) Native.CloseHandle(token);
            return token != 0;
        }
    }

    /// Starts a program with the rights of that person, never with the installer's.
    public static void Start(string path) => Launch(path, null, waits: false);

    /// <returns>Its exit code.</returns>
    public static int Run(string path, string argument) => Launch(path, argument, waits: true);

    /// Opens files in the folder for local data of that person, with that person's rights.
    /// <param name="folder">Below that one, and then the folder in it.</param>
    public static List<FileStream> Open(string folder, string inner, IReadOnlyList<string> names)
    {
        var token = ShellToken();
        if (token == 0) throw new InvalidOperationException("nobody is signed in at a desktop here");
        try
        {
            var localData = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
            var error = Native.SHGetKnownFolderPath(localData, 0, token, out var path);
            var root = Marshal.PtrToStringUni(path);
            Marshal.FreeCoTaskMem(path);
            if (error != 0 || root == null) throw Native.Failed("the folder of the person", error);
            using var handle = new SafeAccessTokenHandle(token);
            // Closed with `handle`.
            token = 0;
            return WindowsIdentity.RunImpersonated(handle, () =>
            {
                var files = new List<FileStream>();
                try
                {
                    foreach (var name in names) files.Add(new(Path.Combine(root, folder, inner, name), FileMode.Open, FileAccess.Read, FileShare.Read));
                    return files;
                }
                catch
                {
                    files.ForEach(file => file.Dispose());
                    throw;
                }
            });
        }
        finally { if (token != 0) Native.CloseHandle(token); }
    }

    private static int Launch(string path, string? argument, bool waits)
    {
        // A program keeps the folder it starts in busy.
        var directory = Environment.SystemDirectory;
        var token = ShellToken();
        if (token == 0) throw new InvalidOperationException("nobody is signed in at a desktop here, or Windows does not let the installer start a program for that person");
        nint environment = 0;
        try
        {
            const uint withProfile = 1, unicodeEnvironment = 0x400, noWindow = 0x08000000, forEver = uint.MaxValue;
            if (!Native.CreateEnvironmentBlock(out environment, token, false)) throw Native.Failed("the environment of the user");
            var startup = new Native.StartupInfo { Size = Marshal.SizeOf<Native.StartupInfo>() };
            var command = (argument == null ? $"\"{path}\"" : $"\"{path}\" {argument}") + '\0';
            if (!Native.CreateProcessWithTokenW(token, withProfile, path, command.ToCharArray(), unicodeEnvironment | (waits ? noWindow : 0), environment, directory, ref startup, out var process))
                throw Native.Failed(Path.GetFileName(path));
            Native.CloseHandle(process.Thread);
            try
            {
                if (!waits) return 0;
                _ = Native.WaitForSingleObject(process.Process, forEver);
                return Native.GetExitCodeProcess(process.Process, out var code) ? (int)code : throw Native.Failed(Path.GetFileName(path));
            }
            finally { Native.CloseHandle(process.Process); }
        }
        finally
        {
            if (environment != 0) Native.DestroyEnvironmentBlock(environment);
            Native.CloseHandle(token);
        }
    }

    /// For SYSTEM, which has no desktop itself: starts a program in the Windows session of a user, with that user's usual rights.
    /// <param name="sid">Nothing is started if somebody else is signed in there by now.</param>
    public static void StartIn(uint session, string sid, string path, string argument)
    {
        // The second: Windows refuses a program of another session in the job of `Offspring`. It counts for nothing without a job.
        const uint unicodeEnvironment = 0x400, leavesJob = 0x1000000;
        if (!Native.WTSQueryUserToken(session, out var token)) throw Native.Failed("the user of the session");
        nint environment = 0, desktop = 0;
        try
        {
            using (var user = new WindowsIdentity(token))
                if (user.User?.Value != sid) throw new InvalidOperationException("somebody else is signed in there now");
            if (!Native.CreateEnvironmentBlock(out environment, token, false)) throw Native.Failed("the environment of the user");
            desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
            var startup = new Native.StartupInfo { Size = Marshal.SizeOf<Native.StartupInfo>(), Desktop = desktop };
            if (!Native.CreateProcessAsUserW(token, path, $"\"{path}\" {argument}\0".ToCharArray(), 0, 0, false, unicodeEnvironment | leavesJob, environment, Environment.SystemDirectory, ref startup, out var process))
                throw Native.Failed(Path.GetFileName(path));
            Native.CloseHandle(process.Thread);
            Native.CloseHandle(process.Process);
        }
        finally
        {
            Marshal.FreeHGlobal(desktop);
            if (environment != 0) Native.DestroyEnvironmentBlock(environment);
            Native.CloseHandle(token);
        }
    }

    /// Lets an administrator open the processes of other users, unless the rules of the company take that away.
    public static void ReachOthers()
    {
        try { Process.EnterDebugMode(); }
        catch (Win32Exception) { }
    }

    /// Of the desktop's own process, which has the person's usual rights. 0: there is none.
    private static nint ShellToken()
    {
        const uint queryLimited = 0x1000, duplicate = 0x2, impersonate = 0x4, query = 0x8, assignPrimary = 0x1, adjustDefault = 0x80, adjustSession = 0x100;
        const int impersonation = 2, primary = 1;
        var window = Native.GetShellWindow();
        if (window == 0) return 0;
        // It can belong to somebody else than the administrator this runs as.
        ReachOthers();
        _ = Native.GetWindowThreadProcessId(window, out var id);
        var process = Native.OpenProcess(queryLimited, false, id);
        if (process == 0) return 0;
        try
        {
            if (!Native.OpenProcessToken(process, duplicate | query, out var token)) return 0;
            try
            {
                return Native.DuplicateTokenEx(token, duplicate | impersonate | query | assignPrimary | adjustDefault | adjustSession, 0, impersonation, primary, out var copy) ? copy : 0;
            }
            finally { Native.CloseHandle(token); }
        }
        finally { Native.CloseHandle(process); }
    }

    private static string? Read(uint session, int what)
    {
        if (!Native.WTSQuerySessionInformationW(0, session, what, out var text, out _)) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Native.WTSFreeMemory(text); }
    }
}
