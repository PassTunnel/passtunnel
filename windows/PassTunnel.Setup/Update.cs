using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PassTunnel.Shared;

namespace PassTunnel.Setup;

/// What the person has said yes to, in the words of the app or of `passtunnel update`.
/// <param name="EndsConnection">Whether that person also agreed that a VPN connection on this PC ends.</param>
/// <param name="By">Null: the person at the desktop, whom Windows has asked. Otherwise the service has the files from this one.</param>
internal sealed record Chosen(ReleaseVersion Version, string Sha256, bool EndsConnection, Asker? By = null)
{
    public const string Ends = "--ends-connection";

    public override string ToString() => $"{Version} {Sha256}{(EndsConnection ? $" {Ends}" : "")}{(By == null ? "" : $" {By}")}";
}

/// Whoever has asked the service for an update, as Windows has told it: the Windows session and the user.
/// <param name="InBackground">The app is opened again without its window.</param>
internal sealed partial record Asker(int Session, string Sid, bool InBackground)
{
    public const string For = "--for", Background = "--background";

    /// <summary>Takes its words out of the others.</summary>
    /// <returns>False when they are not right.</returns>
    public static bool Take(List<string> words, out Asker? asker)
    {
        asker = null;
        var (isBackground, at) = (words.Remove(Background), words.IndexOf(For));
        if (at < 0) return !isBackground;
        if (at + 2 >= words.Count || !int.TryParse(words[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var session) || !IsSid().IsMatch(words[at + 2])) return false;
        asker = new(session, words[at + 2], isBackground);
        words.RemoveRange(at, 3);
        return true;
    }

    public override string ToString() => $"{For} {Session} {Sid}{(InBackground ? $" {Background}" : "")}";

    [GeneratedRegex(@"\AS-1-[0-9]{1,15}(-[0-9]{1,10}){1,15}\z")]
    private static partial Regex IsSid();
}

/// An update that the app or `passtunnel update` has downloaded. They have checked it, but where it lies, every program of that person can change it.
/// So here, with the rights of an administrator, it is checked again, and only the very file that was chosen is started.
/// Three programs, one after the other, because each is in the way of the next:
/// `update` is the installed one, for which Windows asks, or which the service starts. It ends as soon as the installer runs, which replaces it.
/// `finish-update` is a copy of it in a folder where only administrators can write. It alone copies the installer there, checks the copy and starts
/// it when the first one says so, without letting go of the file in between. Then it waits, writes down how it ended and opens the app again.
/// `tidy` is the installed one again, perhaps the new one. It deletes the folder that the other two were in.
internal static class Update
{
    /// What the copy says, and the word it waits for in between.
    public const string Ready = "The installer is checked", Go = "start", Started = "The installer has started";
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Setup.Name + ".update");
    private static readonly string Installer = Path.Combine(Folder, "installer.exe"), Helper = Path.Combine(Folder, "PassTunnel.Setup.exe"), AppMark = Path.Combine(Folder, "app-was-open");

    /// Until the installer is copied, 60 MB, and checked.
    private static readonly TimeSpan UntilReady = TimeSpan.FromMinutes(4);

    /// From the word on. It has only to start a program that it holds ready.
    private static readonly TimeSpan UntilStarted = TimeSpan.FromMinutes(1);

    /// Of an installer without windows. Each of its steps has a limit, and together they need much less.
    private static readonly TimeSpan UntilOver = TimeSpan.FromMinutes(30);

    /// <param name="statement">From the person's folder, so it can be anything.</param>
    /// <param name="installed">What the registry says.</param>
    /// <param name="files">The version of this program, which is that of the installed files.</param>
    /// <exception cref="SetupFailed">It is not about the installer that was chosen, or that one must not be started.</exception>
    public static UpdateStatement Check(Stream statement, string? key, InstalledVersion installed, Chosen chosen, ReleaseVersion? files = null)
    {
        if (key == null) throw new SetupFailed(ExitCode.Failed, "This build has no key to check updates with.");
        if (installed.Version == null) throw new SetupFailed(ExitCode.Failed, "PassTunnel is not installed completely, so it cannot be updated. Run the installer again.");
        var text = new byte[UpdateStatement.MaxBytes + 1];
        var length = statement.ReadAtLeast(text, text.Length, throwOnEndOfStream: false);
        if (UpdateStatement.Read(text.AsSpan(0, length), key) is not { } about) throw new SetupFailed(ExitCode.Damaged, "The update has no valid signature.");
        if (!installed.GivesWayTo(about.Version, files)) throw new SetupFailed(ExitCode.Newer, $"The update is {about.Version}, which is not newer than the installed {(installed.IsUnfinished ? files : null) ?? installed.Version}.");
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
        // The installer would wait for it in vain. Only its own user closes it.
        if (chosen.By is { } by && WindowsMachine.RunsAppBeside(by.Session)) throw new SetupFailed(ExitCode.AppOpen, "PassTunnel is open in the Windows session of somebody else.");
        MakeFolder();
        try
        {
            File.Copy(Environment.ProcessPath!, Helper);
            using var helper = Run(Helper, $"finish-update {chosen}", isLed: true);
            if (Lead(helper.StandardOutput, helper.StandardInput, UntilReady, UntilStarted, out var isTold)) return ExitCode.Ok;
            if (!helper.WaitForExit(TimeSpan.FromSeconds(5)))
            {
                // Then its installer can run after all, and it alone goes back, starts the service and opens the app. It ends by itself.
                if (isTold) return ExitCode.Failed;
                // It reads what belongs to the person, and that can take for ever.
                helper.Kill();
            }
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

    /// The copy starts nothing without a word from here, and one that is too slow never gets it. After the word it starts the installer or ends.
    /// <param name="isTold">Whether it has got the word. From then on nobody ends it.</param>
    /// <returns>Whether the installer runs.</returns>
    public static bool Lead(TextReader copy, TextWriter orders, TimeSpan untilReady, TimeSpan untilStarted, out bool isTold)
    {
        isTold = false;
        var isReady = Task.Run(() => Says(Ready));
        if (!isReady.Wait(untilReady) || !isReady.Result) return false;
        isTold = true;
        orders.WriteLine(Go);
        orders.Flush();
        var isStarted = Task.Run(() => Says(Started));
        return isStarted.Wait(untilStarted) && isStarted.Result;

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
        var machine = new WindowsMachine(say);
        var installed = machine.Record;
        using var kept = Take();
        say(Ready);
        if (orders.ReadLine() != Go) throw new SetupFailed(ExitCode.Failed, "Nobody waits for this update any more, so its installer was not started.");
        say($"Updating PassTunnel {installed.Version} to {chosen.Version}{(chosen.By is { } asked ? $", which {asked.Sid} has asked the service for" : "")}");
        Write(chosen.Version, null);
        var ranBefore = machine.Service == ServiceState.Running;
        Process installer;
        Offspring offspring;
        try
        {
            offspring = new();
            var temporary = Directory.CreateDirectory(Path.Combine(Folder, "temp")).FullName;
            var start = new ProcessStartInfo(Installer, Words(chosen)) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
            // The usual one belongs to the person, whose programs could change what the installer puts there.
            (start.Environment["TEMP"], start.Environment["TMP"]) = (temporary, temporary);
            installer = Process.Start(start)!;
        }
        catch
        {
            Write(chosen.Version, (int)ExitCode.Failed);
            throw;
        }
        say(Started);
        using (offspring)
        using (installer) After(machine, chosen.Version, () => Wait(installer, offspring, chosen.By != null, say), ranBefore, code => Write(chosen.Version, code), OpenApp, () => Run(WindowsMachine.InstalledSetup, "tidy").Dispose());

        void OpenApp()
        {
            if (!File.Exists(AppMark)) return;
            var session = chosen.By?.Session ?? WindowsMachine.OwnSession;
            if (File.ReadAllLines(AppMark).Contains($"{session}")) OpenAgain(() => WindowsMachine.RunsAppIn(session), Start, Thread.Sleep);

            void Start()
            {
                if (chosen.By is { } by) Person.StartIn((uint)by.Session, by.Sid, WindowsMachine.App, WordsForApp(by));
                else Person.Start(WindowsMachine.App);
            }
        }

        FileStream Take()
        {
            var files = InstalledVersion.Of(typeof(Update).Assembly);
            if (chosen.By != null)
            {
                using var text = Staged("statement");
                using var file = Staged("installer.exe");
                return Keep(Check(text, UpdateKey.Built, new(installed.Version, installed.IsUnfinished), chosen, files), file, Installer);
            }
            // With that person's rights, so that nothing is read here which that person cannot read.
            var (statement, installer) = Person.Open("PassTunnel", "update", ["statement", "installer.exe"]) is [var one, var two] ? (one, two) : throw new InvalidOperationException();
            using (statement)
            using (installer)
                return Keep(Check(statement, UpdateKey.Built, new(installed.Version, installed.IsUnfinished), chosen, files), installer, Installer);
        }

        static FileStream Staged(string name) => new(Path.Combine(WindowsMachine.Staged, name), FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    /// Everything that comes once the installer runs. Each step on its own: whatever goes wrong with one, the service and the app come back.
    /// <param name="wait">Until the installer has ended. Returns its exit code.</param>
    /// <param name="ranBefore">The service.</param>
    internal static void After(IMachine machine, ReleaseVersion version, Func<int> wait, bool ranBefore, Action<int> write, Action openApp, Action tidy)
    {
        var code = (int)ExitCode.Failed;
        Try("wait for the installer", () => code = wait());
        // Until everything is back. What another installer is doing is neither read nor changed.
        IDisposable? alone = null;
        Try("wait for another installer", () => alone = machine.KeepOthersOut());
        using (alone)
        {
            if (alone == null) machine.Say("Another installer does not end, so the files and the service are left to it");
            else
            {
                var record = new Record();
                Try("read what is installed", () =>
                {
                    record = machine.Record;
                    // What counts is what is there now.
                    code = record.Version == version && !record.IsUnfinished ? 0 : code == 0 ? (int)ExitCode.Failed : code;
                });
                // The installer was ended in the middle, or did not find the way back.
                if (record is { IsUnfinished: true, Version: not null }) Try("go back to the version before", () => new Setup(machine).GoBack());
                // One that runs just goes on.
                if (code != 0 && ranBefore) Try("start the service again", () =>
                {
                    if (machine.Service != ServiceState.Missing) machine.StartService();
                });
            }
            Try("write down how it ended", () => write(code));
            machine.Say(code == 0 ? $"The update to {version} is done" : $"The update to {version} ended with {code}");
            Try("open the app again", openApp);
            // It is a program of the installed files. Otherwise the next update does it.
            if (alone != null) Try("tidy up", tidy);
        }

        void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { machine.Say($"Could not {what}: {e.Message}"); }
        }
    }

    /// An app that was started just before the result was written down has read that an update is at work, and is about to end.
    /// So the one that runs is only the one that is wanted if it is still there after ten seconds.
    internal static void OpenAgain(Func<bool> runs, Action start, Action<TimeSpan> pause)
    {
        for (var looks = 0; runs(); looks++)
        {
            if (looks == 40) return;
            pause(TimeSpan.FromMilliseconds(250));
        }
        start();
    }

    /// For the installer and the setup that it runs, which goes on alone when somebody ends the installer. That of another installer is none of ours.
    /// <param name="isSilent">Then it has a limit. Another one can show a message that somebody has to read, and until then nobody knows how it ended.</param>
    /// <returns>The exit code of the installer.</returns>
    private static int Wait(Process installer, Offspring offspring, bool isSilent, Action<string> say)
    {
        if (isSilent) End(installer);
        else installer.WaitForExit();
        foreach (var setup in WindowsMachine.SetupsOfInstallers)
            using (setup)
                if (offspring.Has(setup)) End(setup);
        return installer.ExitCode;

        // One that hangs is ended wherever it is, and `After` goes back from there. Otherwise there would be no service and no app, and no other update.
        void End(Process process)
        {
            if (process.WaitForExit(UntilOver)) return;
            say("The installer does not end, so it is ended now");
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(TimeSpan.FromSeconds(15))) throw new TimeoutException("it cannot be ended");
        }
    }

    /// A silent update shows no window, not even where the app would usually open one for want of an icon.
    internal static string WordsForApp(Asker by) => by.InBackground ? $"--after-update {Asker.Background}" : "";

    /// For the installer. From the service without windows, which nobody would see, and never with the word that a connection may end.
    internal static string Words(Chosen chosen) => chosen.By != null ? "/S /UPDATE" : chosen.EndsConnection ? "/UPDATE /ENDS" : "/UPDATE";

    /// The app is closed now, or asked to end. If the person had ended it before, also while the installer was unpacking, it is not opened again.
    /// Up to 1.9.2-beta.2 the copy notes it as soon as the installer starts, because the app ends then. It only looks whether the file is there.
    /// <param name="sessions">The Windows sessions where it runs.</param>
    public static void NoteApp(IEnumerable<int> sessions)
    {
        var lines = sessions.Distinct().Select(session => $"{session}").ToArray();
        try { if (lines.Length > 0 && Directory.Exists(Folder)) File.WriteAllLines(AppMark, lines); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// The app has not ended there for the setup, which gives up. If the person ends it from now on, it is not opened again.
    /// The file stays: it can also be from a copy that only looks whether it is there.
    public static void ForgetApp(IEnumerable<int> sessions)
    {
        try { if (File.Exists(AppMark)) File.WriteAllLines(AppMark, File.ReadAllLines(AppMark).Except(sessions.Select(session => $"{session}")).ToArray()); }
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
        new DirectoryInfo(Folder).Create(WindowsMachine.ForAdministrators);
    }

    /// Everybody can read it there, and administrators alone can write. The app and the command read it (`UpdateInstaller`).
    private static void Write(ReleaseVersion version, int? code)
    {
        using var key = Registry.LocalMachine.OpenSubKey(InstalledVersion.Key, writable: true);
        var now = string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}");
        // Left by a setup that was ended while it waited.
        key?.DeleteValue(UpdateResult.WaitsForApp, throwOnMissingValue: false);
        key?.SetValue(UpdateResult.Last, string.Create(CultureInfo.InvariantCulture, $"{version} {(code is { } known ? known : "-")} {now}"));
        if (code == 0) key?.SetValue(UpdateResult.Done, $"{version} {now}");
    }

    private static Process Run(string program, string words, bool isLed = false) =>
        Process.Start(new ProcessStartInfo(program, words) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory, RedirectStandardOutput = isLed, RedirectStandardInput = isLed })!;
}
