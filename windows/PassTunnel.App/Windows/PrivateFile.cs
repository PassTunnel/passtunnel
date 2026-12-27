using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace PassTunnel.App.Windows;

/// A file with a private key in it, wherever the user wants it. A folder that others can read would give its rights to it.
internal static class PrivateFile
{
    /// All of it or nothing, and for this user alone, also when there is one already that others can read. Windows itself can read it too, for its backup, for example.
    /// <exception cref="IOException">What was there before is still there. So it is with the others that a file can throw.</exception>
    public static void Write(string path, ReadOnlySpan<byte> content)
    {
        // Beside it, because only there it can take its place in one step.
        var unfinished = $"{path}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        try
        {
            using (var file = Create(unfinished))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }
            // It keeps its own rights.
            File.Move(unfinished, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(unfinished); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Nobody else can read it. */ }
            throw;
        }
    }

    /// With its rights from the first moment on.
    private static FileStream Create(string path)
    {
        // Where the checks run on another system.
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var user = WindowsIdentity.GetCurrent();
        var rights = new FileSecurity();
        // Nothing from the folder.
        rights.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        rights.SetOwner(user.User!);
        foreach (var who in new[] { user.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            rights.AddAccessRule(new(who, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, rights);
    }
}
