using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace PassTunnel.WindowsPrototype;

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

/// The one setting a session changes, so that it can be undone after the service died.
internal sealed record Journal(ulong AdapterLuid, string Address);

/// Where the service keeps the running config (with the private key), the logs and the journal. It is below the
/// install directory, where a standard user can create nothing, and not in ProgramData, where they can.
internal sealed class StateDirectory
{
    public string DirectoryPath { get; } = Path.Combine(AppContext.BaseDirectory, "state");
    public string ConfigPath => Path.Combine(DirectoryPath, "client.ovpn");
    public string OpenVpnLogPath => Path.Combine(DirectoryPath, "openvpn.log");
    private string JournalPath => Path.Combine(DirectoryPath, "journal.json");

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
    }

    public void WriteJournal(Journal journal)
    {
        using var stream = new FileStream(JournalPath, FileMode.Create);
        JsonSerializer.Serialize(stream, journal);
        stream.Flush(flushToDisk: true);
    }

    /// Runs before and after every session and when the service starts. The journal goes last: while the address
    /// cannot be removed, there is no new session.
    public void RemoveLeftovers()
    {
        try { UndoJournal(); }
        finally { File.Delete(ConfigPath); }
    }

    private void UndoJournal()
    {
        if (!File.Exists(JournalPath)) return;
        Journal? journal = null;
        try { journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(JournalPath)); }
        catch (JsonException) { /* Cut off while it was written, so the address was not added yet. */ }
        if (journal != null)
        {
            try { IpHelper.RemoveAddress(journal.AdapterLuid, IPAddress.Parse(journal.Address)); }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new RefusedException("cleanup_failed", $"error {e.NativeErrorCode}");
            }
            Log.Write($"removed {journal.Address}");
        }
        File.Delete(JournalPath);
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
