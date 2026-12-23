using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using Microsoft.Win32;
using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// What the person has said yes to, in the words of the app or of `passtunnel update`.
/// <param name="EndsConnection">Whether that person also agreed that a VPN connection on this PC ends.</param>
internal sealed record Chosen(ReleaseVersion Version, string Sha256, bool EndsConnection)
{
    public const string Ends = "--ends-connection";

    public override string ToString() => $"{Version} {Sha256}{(EndsConnection ? $" {Ends}" : "")}";
}

/// An update that the app or `passtunnel update` has downloaded. They have checked it, but where it lies, every program of that person can change it.
/// So here, with the rights of an administrator, it is checked again, and only the very file that was chosen is started.
/// Three programs, one after the other, because each is in the way of the next:
/// `update` is the installed one, for which Windows asks. It ends as soon as the installer runs, which replaces it.
/// `finish-update` is a copy of it in a folder where only administrators can write. It alone copies the installer there, checks the copy and starts
/// it when the first one says so, without letting go of the file in between. Then it waits, writes down how it ended and opens the app again.
/// `tidy` is the installed one again, perhaps the new one. It deletes the folder that the other two were in.
internal static class Update
{
    private const string RecordKey = @"SOFTWARE\PassTunnel", LastUpdate = "LastUpdate";

    /// What the copy says, and the word it waits for in between.
    public const string Ready = "The installer is checked", Go = "start", Started = "The installer has started";
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Setup.Name + ".update");
    private static readonly string Installer = Path.Combine(Folder, "installer.exe"), Helper = Path.Combine(Folder, "PassTunnel.Setup.exe"), AppMark = Path.Combine(Folder, "app-was-open");

    /// Until the installer is copied, 60 MB, and checked.
    private static readonly TimeSpan UntilReady = TimeSpan.FromMinutes(4);

    /// <param name="statement">From the person's folder, so it can be anything.</param>
    /// <exception cref="SetupFailed">It is not about the installer that was chosen, or that one must not be started.</exception>
    public static UpdateStatement Check(Stream statement, string? key, ReleaseVersion? installed, Chosen chosen)
    {
        if (key == null) throw new SetupFailed(ExitCode.Failed, "This build has no key to check updates with.");
        if (installed == null) throw new SetupFailed(ExitCode.Failed, "PassTunnel is not installed completely, so it cannot be updated. Run the installer again.");
        var text = new byte[UpdateStatement.MaxBytes + 1];
        var length = statement.ReadAtLeast(text, text.Length, throwOnEndOfStream: false);
        if (UpdateStatement.Read(text.AsSpan(0, length), key) is not { } about) throw new SetupFailed(ExitCode.Damaged, "The update has no valid signature.");
        if (!(about.Version > installed)) throw new SetupFailed(ExitCode.Newer, $"The update is {about.Version}, which is not newer than the installed {installed}.");
        // Also a genuine one: the person has seen another version.
        if (about.Version != chosen.Version || about.Sha256 != chosen.Sha256) throw new SetupFailed(ExitCode.Damaged, $"The update is not the {chosen.Version} that was chosen.");
        return about;
    }

    /// <param name="installer">From the person's folder too.</param>
    /// <param name="path">Where only administrators can write. Nothing is left there that is not the signed file.</param>
    /// <returns>As long as it is open, nobody can change the file.</returns>
    /// <exception cref="SetupFailed">It is another file.</exception>
    public static FileStream Keep(UpdateStatement about, Stream installer, string path)
    {
        // Before the first byte is written, so that nothing is left if somebody ends this program in the middle.
        if (!about.IsFile(installer)) throw new SetupFailed(ExitCode.Damaged, "The installer is not the one that was signed.");
        installer.Position = 0;
        FileStream? kept = null;
        try
        {
            using (var copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) about.Copy(installer, copy);
            kept = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return about.IsFile(kept) ? kept : throw new SetupFailed(ExitCode.Damaged, "The installer has changed while it was copied.");
        }
        catch
        {
            kept?.Dispose();
            File.Delete(path);
            throw;
        }
    }

    /// <returns>`Ok` when the installer runs. Otherwise nothing was started, and nothing will be.</returns>
    public static ExitCode Start(Chosen chosen)
    {
        MakeFolder();
        try
        {
            File.Copy(Environment.ProcessPath!, Helper);
            using var helper = Run(Helper, $"finish-update {chosen}", isLed: true);
            if (Lead(helper.StandardOutput, helper.StandardInput, UntilReady)) return ExitCode.Ok;
            // It reads what belongs to the person, and that can take for ever.
            if (!helper.WaitForExit(TimeSpan.FromSeconds(5))) helper.Kill();
            var code = helper.WaitForExit(TimeSpan.FromSeconds(5)) ? (ExitCode)helper.ExitCode : ExitCode.Failed;
            Tidy();
            return code is ExitCode.Damaged or ExitCode.Newer or ExitCode.InUse ? code : ExitCode.Failed;
        }
        catch
        {
            Tidy();
            throw;
        }
    }

    /// The copy starts nothing without a word from here, and one that is too slow never gets it. After the word it starts the installer or ends, and
    /// only that decides, however long it takes.
    /// <returns>Whether the installer runs.</returns>
    public static bool Lead(TextReader copy, TextWriter orders, TimeSpan patience)
    {
        var isReady = Task.Run(() => Says(Ready));
        if (!isReady.Wait(patience) || !isReady.Result) return false;
        orders.WriteLine(Go);
        orders.Flush();
        return Says(Started);

        bool Says(string word)
        {
            while (copy.ReadLine() is { } line)
                if (line == word) return true;
            return false;
        }
    }

    /// Runs as the copy, so that nothing of it is in the installed folder.
    /// <param name="orders">From the one that has started it. It ends when that one does.</param>
    /// <exception cref="SetupFailed">Nothing was started.</exception>
    public static void Finish(Chosen chosen, Action<string> say, TextReader orders)
    {
        var installed = new WindowsMachine(say).Record;
        using var kept = Take();
        say(Ready);
        if (orders.ReadLine() != Go) throw new SetupFailed(ExitCode.Failed, "Nobody waits for this update any more, so its installer was not started.");
        say($"Updating PassTunnel {installed.Version} to {chosen.Version}");
        Write(chosen.Version, null);
        var code = (int)ExitCode.Failed;
        try
        {
            var temporary = Directory.CreateDirectory(Path.Combine(Folder, "temp")).FullName;
            var start = new ProcessStartInfo(Installer, chosen.EndsConnection ? "/UPDATE /ENDS" : "/UPDATE") { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
            // The usual one belongs to the person, whose programs could change what the installer puts there.
            (start.Environment["TEMP"], start.Environment["TMP"]) = (temporary, temporary);
            using var installer = Process.Start(start)!;
            say(Started);
            // Without a limit: it can show a message that somebody has to read, and until then nobody knows how it ended.
            installer.WaitForExit();
            // What counts is what is there now.
            var record = new WindowsMachine(say).Record;
            code = record.Version == chosen.Version && !record.IsUnfinished ? 0 : installer.ExitCode == 0 ? (int)ExitCode.Failed : installer.ExitCode;
        }
        finally { Write(chosen.Version, (ExitCode)code); }
        say(code == 0 ? $"The update to {chosen.Version} is done" : $"The update to {chosen.Version} ended with {code}");
        try { if (File.Exists(AppMark) && !WindowsMachine.IsAppRunning) Person.Start(WindowsMachine.App); }
        catch (Exception e) { say($"The app could not be opened again: {e.Message}"); }
        Run(WindowsMachine.InstalledSetup, "tidy").Dispose();

        FileStream Take()
        {
            // With that person's rights, so that nothing is read here which that person cannot read.
            var (statement, installer) = Person.Open("PassTunnel", "update", ["statement", "installer.exe"]) is [var one, var two] ? (one, two) : throw new InvalidOperationException();
            using (statement)
            using (installer)
                return Keep(Check(statement, UpdateKey.Built, installed.IsUnfinished ? null : installed.Version, chosen), installer, Installer);
        }
    }

    /// The installer closes the app now. If the person had ended it before, it would not be opened again.
    public static void NoteApp()
    {
        try { if (Directory.Exists(Folder)) File.WriteAllBytes(AppMark, []); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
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

    private static Process Run(string program, string words, bool isLed = false) =>
        Process.Start(new ProcessStartInfo(program, words) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory, RedirectStandardOutput = isLed, RedirectStandardInput = isLed })!;
}
