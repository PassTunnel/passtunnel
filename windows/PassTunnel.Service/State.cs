using System.Security.AccessControl;
using System.Security.Principal;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// Files that only administrators can change: what SYSTEM runs must not be replaceable by a user.
internal static class TrustedPath
{
    private static readonly SecurityIdentifier[] Administrators =
    [
        new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464") // TrustedInstaller
    ];

    private const FileSystemRights Changing =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    private const int GenericWriteOrAll = 0x50000000;

    /// With `secret`, others may not even read.
    public static void Check(FileSystemInfo path, bool secret = false)
    {
        if (!path.Exists) throw Refuse("does not exist");
        if (path.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Refuse("is a link");
        FileSystemSecurity security = path is DirectoryInfo directory
            ? directory.GetAccessControl()
            : ((FileInfo)path).GetAccessControl();
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !Administrators.Contains(owner))
            throw Refuse("has another owner");
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny
                || rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                || Administrators.Contains((SecurityIdentifier)rule.IdentityReference)) continue;
            if (secret || (rule.FileSystemRights & Changing) != 0 || ((int)rule.FileSystemRights & GenericWriteOrAll) != 0)
                throw Refuse($"is open to {rule.IdentityReference}");
        }

        RefusedException Refuse(string why) => new("untrusted_path", $"{path.FullName} {why}");
    }
}

/// One of the adapters, with the files of the session that uses it. A session has all of it for itself.
/// The first one's files have the names from when there was only one, so what an older version has left is still undone.
internal sealed class Slot(int number, string folder, INetwork network)
{
    public int Number => number;
    public string AdapterName => TunnelAdapter.NameOf(number);
    public string LogPath { get; } = Path.Combine(folder, number == 1 ? "openvpn.log" : $"openvpn-{number}.log");
    public Journal Journal { get; } = new(Path.Combine(folder, number == 1 ? "journal.json" : $"journal-{number}.json"), network);
}

/// Where the service keeps its logs and the journals; never a config or a password. It is below the
/// install directory, where a standard user can create nothing, and not in ProgramData, where they can.
internal sealed class StateDirectory
{
    public string DirectoryPath { get; } = Path.Combine(AppContext.BaseDirectory, "state");

    /// Every session has it open for as long as it lasts, whichever log it writes itself (`Sign`).
    private string SignPath => Path.Combine(DirectoryPath, "openvpn.log");

    /// An installer on its way to PassTunnel.Setup, which looks for it here.
    public string UpdatePath => Path.Combine(DirectoryPath, "update");
    public Connections Connections { get; }

    /// By this the setup sees that somebody connects or is connected, also before openvpn.exe runs. While it has the file open itself, nobody can begin
    /// (`KeepFromConnecting` in PassTunnel.Setup). One file for all sessions, and the one that the setup of an older version looks at.
    /// <exception cref="RefusedException">The setup has it open, and stops the service now.</exception>
    public FileStream Sign() => OpenVpnLog.Shared(SignPath, FileMode.OpenOrCreate);

    public StateDirectory()
    {
        var directory = new DirectoryInfo(DirectoryPath);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
            directory.Create(security);
            directory.Refresh();
        }
        TrustedPath.Check(directory, secret: true);
        Log.Path = Path.Combine(DirectoryPath, "service.log");
        Connections = new Connections(new WindowsNetwork(), NameResolution.Windows, network => [.. Enumerable.Range(1, TunnelAdapter.Most).Select(number => new Slot(number, DirectoryPath, network))]);
    }
}

/// The service's own log, readable by administrators only. No profile content is written to it.
internal static class Log
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    public static string? Path { get; set; }

    public static void Write(string text)
    {
        lock (Gate)
        {
            if (Path == null) return;
            try
            {
                if (File.Exists(Path) && new FileInfo(Path).Length > MaxBytes) File.Delete(Path);
                File.AppendAllText(Path, $"{DateTime.UtcNow:O} {text}\n");
            }
            catch (IOException) { /* A log that cannot be written must not end a session half-way. */ }
        }
    }
}
