using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using Microsoft.Win32;
using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// An update that the app or `passtunnel update` has downloaded. They have checked it, but where it lies, every program of that person can change it.
/// So here, with the rights of an administrator, it is first copied to where nobody else can write, and only the copy is checked and started.
/// Three programs, one after the other, because each is in the way of the next:
/// `update` is the installed one, for which Windows asks. It ends at once, since the installer replaces it.
/// `finish-update` is a copy of it beside the copied installer. It waits for that, writes down how it ended and opens the app again.
/// `tidy` is the installed one again, perhaps the new one. It deletes the folder that the other two were in.
internal static class Update
{
    private const string RecordKey = @"SOFTWARE\PassTunnel", LastUpdate = "LastUpdate";
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Setup.Name + ".update");
    private static readonly string Installer = Path.Combine(Folder, "installer.exe"), Helper = Path.Combine(Folder, "PassTunnel.Setup.exe");

    /// <param name="statement">Both are from the person's folder, so they can be anything.</param>
    /// <param name="to">Where only administrators can write.</param>
    /// <returns>What `to` is now the installer of.</returns>
    /// <exception cref="SetupFailed">It must not be started.</exception>
    public static ReleaseVersion Take(Stream statement, Stream installer, Stream to, string? key, ReleaseVersion? installed)
    {
        if (key == null) throw new SetupFailed(ExitCode.Failed, "This build has no key to check updates with.");
        if (installed == null) throw new SetupFailed(ExitCode.Failed, "PassTunnel is not installed completely, so it cannot be updated. Run the installer again.");
        var text = new byte[UpdateStatement.MaxBytes + 1];
        var length = statement.ReadAtLeast(text, text.Length, throwOnEndOfStream: false);
        if (UpdateStatement.Read(text.AsSpan(0, length), key) is not { } about) throw new SetupFailed(ExitCode.Damaged, "The update has no valid signature.");
        if (!(about.Version > installed)) throw new SetupFailed(ExitCode.Newer, $"The update is {about.Version}, which is not newer than the installed {installed}.");
        if (!about.Copy(installer, to)) throw new SetupFailed(ExitCode.Damaged, "The installer is not the one that was signed.");
        return about.Version;
    }

    /// <exception cref="SetupFailed">Nothing was started.</exception>
    public static void Start(Action<string> say)
    {
        var installed = new WindowsMachine(say).Record;
        MakeFolder();
        try
        {
            ReleaseVersion version;
            // With that person's rights, so that nothing is read here which that person cannot read.
            var (statement, installer) = Person.Open("PassTunnel", "update", ["statement", "installer.exe"]) is [var one, var two] ? (one, two) : throw new InvalidOperationException();
            using (statement)
            using (installer)
            using (var copy = new FileStream(Installer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                version = Take(statement, installer, copy, UpdateKey.Built, installed.IsUnfinished ? null : installed.Version);
            File.Copy(Environment.ProcessPath!, Helper);
            say($"Updating PassTunnel {installed.Version} to {version}");
            Write(version, null);
            try { Run(Helper, $"finish-update {version}"); }
            catch
            {
                Write(version, ExitCode.Failed);
                throw;
            }
        }
        catch
        {
            Tidy();
            throw;
        }
    }

    /// Runs as the copy, so that nothing of it is in the installed folder.
    public static void Finish(ReleaseVersion version, Action<string> say)
    {
        var ran = WindowsMachine.IsAppRunning;
        var code = (int)ExitCode.Failed;
        try
        {
            var temporary = Directory.CreateDirectory(Path.Combine(Folder, "temp")).FullName;
            var start = new ProcessStartInfo(Installer, "/UPDATE") { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
            // The usual one belongs to the person, whose programs could change what the installer puts there.
            (start.Environment["TEMP"], start.Environment["TMP"]) = (temporary, temporary);
            using var installer = Process.Start(start)!;
            installer.WaitForExit();
            // What counts is what is there now.
            var record = new WindowsMachine(say).Record;
            code = record.Version == version && !record.IsUnfinished ? 0 : installer.ExitCode == 0 ? (int)ExitCode.Failed : installer.ExitCode;
        }
        finally { Write(version, (ExitCode)code); }
        say(code == 0 ? $"The update to {version} is done" : $"The update to {version} ended with {code}");
        try { if (ran && !WindowsMachine.IsAppRunning) Person.Start(WindowsMachine.App); }
        catch (Exception e) { say($"The app could not be opened again: {e.Message}"); }
        Run(WindowsMachine.InstalledSetup, "tidy");
    }

    /// What cannot be deleted now, the next update deletes, or the uninstaller.
    public static void Tidy()
    {
        try { Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// Waits for the copy to end that has started this.
    public static void Delete() => WindowsMachine.Patiently(() => { if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true); });

    private static void MakeFolder()
    {
        try
        {
            // First the one that cannot be deleted while it runs: then the rest is still needed.
            if (File.Exists(Helper)) File.Delete(Helper);
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SetupFailed(ExitCode.InUse, "PassTunnel is being updated already."); }
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
        new DirectoryInfo(Folder).Create(security);
    }

    /// Everybody can read it there, and administrators alone can write. The app and the command read it (`UpdateInstaller.Last`).
    private static void Write(ReleaseVersion version, ExitCode? code)
    {
        using var key = Registry.LocalMachine.OpenSubKey(RecordKey, writable: true);
        key?.SetValue(LastUpdate, string.Create(CultureInfo.InvariantCulture, $"{version} {(code is { } known ? (int)known : "-")} {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}"));
    }

    private static void Run(string program, string words)
    {
        using var process = Process.Start(new ProcessStartInfo(program, words) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
    }
}
