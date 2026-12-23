using System.Security.AccessControl;

namespace PassTunnel.Setup;

/// What happens, for the installer's window, which shows it as details, and for the log.
/// <param name="log">Null: only the first.</param>
internal sealed class Output(string? log)
{
    private const long Longest = 1 << 20;

    /// Whatever a name or a message of another program has in it, it stays one line.
    public static string Line(string text) => new([.. text.ReplaceLineEndings(" ").Select(letter => char.IsControl(letter) ? ' ' : letter)]);

    /// Never throws, whatever happens to the disk: what is said in the middle of an installation must not keep it from going back.
    public void Say(string text)
    {
        try { Console.WriteLine(Line(text)); }
        catch (Exception) { /* Nobody listens. */ }
        if (log == null) return;
        try
        {
            // Open only for this line: `finish-update` waits for an installer that writes there too.
            using var file = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            file.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {Line(text)}");
        }
        catch (Exception) { /* A log that cannot be written stops nothing. */ }
    }

    /// Always this one. Windows' own setups write there, and administrators alone can change or read ours.
    /// <returns>Null when there can be none.</returns>
    public static string? MakeLog()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "PassTunnel", "setup.log");
        try
        {
            var security = new DirectorySecurity();
            security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
            var folder = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if (folder.Exists) folder.SetAccessControl(security);
            else folder.Create(security);
            if (new FileInfo(path) is { Exists: true, Length: > Longest } old) old.Delete();
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"No log: {e.Message}");
            return null;
        }
    }
}
