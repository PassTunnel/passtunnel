using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.Shared;

namespace PassTunnel.Setup.Checks;

/// What may be started as administrator: only the newer installer that our key has signed.
internal static class UpdateChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a beta comes before its version, and after everything older", Order),
        ("what scripts/sign-windows-update.sh writes is taken", FromScript),
        ("an update that is signed and newer is copied", Taken),
        ("an update of the same or an older version is refused, also with a true signature", Older),
        ("an update with one byte changed anywhere in its statement is refused", Changed),
        ("a statement about another platform or file is refused, also with a true signature", Others),
        ("an installer that is not the signed one is refused, and nothing of it is left", OtherFile),
        ("another genuine installer than the chosen one is refused", OtherChoice),
        ("after a power cut an update is taken that is newer than the version before and not older than the files", AfterPowerCut),
        ("what the service says of who has asked is taken as it is, and nothing else", Askers),
        ("an update from the service never gets the word that a connection may end, and has no window", FromService),
        ("nobody can change the installer until it is over", Held),
        ("the copy gets the word to start only in time, and after it nobody ends the copy", Led),
        ("when the installer has ended, everything comes back, whatever goes wrong with one step", ComesBack),
        ("the app is opened again, also when one runs that is about to end, and not beside one that stays", OpensAgain),
        ("an installer that was ended in the middle leaves the version before, and it runs", EndedInTheMiddle),
        ("a service that is still stopping is started again", StillStopping),
        ("another installer is waited for, also its setup when that goes on alone", WaitsForOthers),
        ("only what this update has started is ended", OnlyOurs),
        ("the service only stops while nobody is connected and nobody can connect, unless a connection may end", StopsOnce),
        ("a service that starts in the middle of an installation knows it, and not after a power cut", AtWork),
        ("a hash is 64 small letters and digits", Hashes),
        ("without a key, or with nothing installed, there is no update", NoKey),
        ("an update from a beta to the version leaves the record of the version", FromBeta)
    ];

    /// Made by the script with a key that nobody has any more.
    private const string ScriptKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEu9A6oNMTa66R0vLxGh/mSwURfvzl
        ya16J/dtLj5YLr5qCkztLjSK0phN9v5WOspE1XsFSGiJwwIUW0Ouhw5KKw==
        -----END PUBLIC KEY-----
        """;
    private const string ScriptStatement = """
        PassTunnel update 1
        version 1.9.0-beta.2
        platform windows-x64
        file PassTunnel-1.9.0-beta.2-Windows-x64.exe
        size 12
        sha256 b2b3a11c02f14e36f2a5c148db1b5924fa96141da4b2fbfb262a469df53f6750
        signature MEUCIEW0OuXNwxJjDjIl4WHa8ufK74oGcb2kyry8BvcJM2rzAiEA3xvwZtnzVudxvTUipunQiCwuScDdgre63rfZ9OLWzyY=

        """;

    private static readonly ECDsa Signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Key = Signer.ExportSubjectPublicKeyInfoPem();
    private static readonly byte[] File = RandomNumberGenerator.GetBytes(300_000);
    private static readonly ReleaseVersion V1 = new(1, 8, 0), V2 = new(1, 9, 0);

    private static void Same<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new CheckFailed($"{what}: expected {expected}, found {actual}");
    }

    private static string Text(string version = "1.9.0", string? file = null, string platform = "windows-x64", long? size = null, string? hash = null) =>
        $"PassTunnel update 1\nversion {version}\nplatform {platform}\nfile {file ?? $"PassTunnel-{version}-Windows-x64.exe"}\nsize {size ?? File.Length}\nsha256 {hash ?? Convert.ToHexStringLower(SHA256.HashData(File))}\n";

    private static byte[] Signed(string text, ECDsa? signer = null) => Encoding.ASCII.GetBytes(
        $"{text}signature {Convert.ToBase64String((signer ?? Signer).SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))}\n");

    /// <param name="chosen">Null: what the statement says, whoever has signed it.</param>
    /// <param name="before">The last installation was cut off, and these files are there.</param>
    /// <returns>And how long the file is that is left.</returns>
    private static (ExitCode Code, long Left) Take(byte[] statement, byte[]? file = null, ReleaseVersion? installed = null, string? key = null, Chosen? chosen = null, ReleaseVersion? before = null)
    {
        if (chosen == null)
        {
            var lines = Encoding.ASCII.GetString(statement).Split('\n');
            string Of(string name) => lines.FirstOrDefault(line => line.StartsWith(name + " "))?[(name.Length + 1)..] ?? "";
            chosen = new(ReleaseVersion.Parse(Of("version")) ?? V2, Of("sha256"), false);
        }
        var path = Path.Combine(Path.GetTempPath(), $"passtunnel-update-{Guid.NewGuid()}");
        long Left() => System.IO.File.Exists(path) ? new FileInfo(path).Length : 0;
        try
        {
            using var kept = Update.Keep(Update.Check(new MemoryStream(statement), key ?? Key, new(installed ?? V1, before != null), chosen, before), new MemoryStream(file ?? File), path);
            if (!System.IO.File.ReadAllBytes(path).SequenceEqual(file ?? File)) throw new CheckFailed("the copy is another file");
            return (ExitCode.Ok, Left());
        }
        catch (SetupFailed e) { return (e.Code, Left()); }
        finally { System.IO.File.Delete(path); }
    }

    private static void Order()
    {
        ReleaseVersion?[] order = [null, .. new[] { "0.9.10", "1.8.99", "1.9.0-beta.1", "1.9.0-beta.2", "1.9.0-beta.10", "1.9.0", "1.9.1-beta.1", "1.10.0", "2.0.0" }.Select(ReleaseVersion.Parse)];
        for (var i = 1; i < order.Length; i++)
            for (var j = 0; j < order.Length; j++)
                Same((i > j, i < j), (order[i] > order[j], order[i] < order[j]), $"{order[i]} and {order[j]}");
        foreach (var text in new[] { "1.9.0-beta", "1.9.0-beta.0", "1.9.0-beta.01", "1.9.0-beta.12345", "1.9.0-beta.1.1", "1.9.0-rc.1", "1.9.0beta.1", "1.9.0-Beta.1", "1.9.0-beta.1+2", "1.9.0-beta.1\n" })
            Same(null, ReleaseVersion.Parse(text), text);
    }

    private static void FromScript()
    {
        var statement = Encoding.ASCII.GetBytes(ScriptStatement.ReplaceLineEndings("\n"));
        Same((ExitCode.Ok, 12), Take(statement, "an installer"u8.ToArray(), key: ScriptKey), "the update");
        Same("1.9.0-beta.2", UpdateStatement.Read(statement, ScriptKey)?.Version.ToString(), "version");
        Same(ExitCode.Damaged, Take(statement, "an installer"u8.ToArray()).Code, "with another key");
    }

    private static void Taken()
    {
        Same((ExitCode.Ok, File.Length), Take(Signed(Text())), "the update");
        Same((ExitCode.Ok, File.Length), Take(Signed(Text("1.9.0-beta.1"))), "a beta");
        Same((ExitCode.Ok, File.Length), Take(Signed(Text()), installed: new(1, 9, 0, 3)), "the version after its beta");
    }

    private static void Older()
    {
        foreach (var version in new[] { "1.9.0", "1.8.11", "1.9.0-beta.4" })
            Same((ExitCode.Newer, 0), Take(Signed(Text(version)), installed: V2), version);
    }

    private static void Changed()
    {
        var right = Signed(Text());
        for (var i = 0; i < right.Length; i++)
        {
            var wrong = right.ToArray();
            wrong[i] ^= 1;
            Same((ExitCode.Damaged, 0), Take(wrong), $"with byte {i} changed");
        }
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (what, wrong) in new (string, byte[])[]
        {
            ("another key", Signed(Text(), other)), ("nothing", []), ("no signature", Encoding.ASCII.GetBytes(Text())), ("an empty signature", Encoding.ASCII.GetBytes(Text() + "signature \n")),
            ("more after it", [.. right, (byte)'\n']), ("more before it", [(byte)'\n', .. right]), ("Windows' line ends", Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(right).ReplaceLineEndings("\r\n"))),
            ("too much", [.. right, .. new byte[UpdateStatement.MaxBytes]])
        }) Same((ExitCode.Damaged, 0), Take(wrong), what);
    }

    private static void Others()
    {
        foreach (var text in new[]
        {
            Text(platform: "windows-arm64"), Text(platform: "macos"), Text(file: "PassTunnel-1.8.0-Windows-x64.exe"), Text(file: "../PassTunnel-1.9.0-Windows-x64.exe"), Text(size: 0), Text(size: -5),
            Text(size: UpdateStatement.MaxInstaller + 1), Text(hash: "00"), Text(hash: Convert.ToHexString(SHA256.HashData(File))), Text("1.9"), Text().Replace("update 1", "update 2"), Text() + "more 1\n",
            Text().Replace("size ", "Size ")
        }) Same((ExitCode.Damaged, 0), Take(Signed(text)), text);
    }

    private static void OtherFile()
    {
        var other = File.ToArray();
        other[^1] ^= 1;
        Same(ExitCode.Damaged, Take(Signed(Text()), other).Code, "one byte changed");
        Same(ExitCode.Damaged, Take(Signed(Text()), File[..^1]).Code, "one byte less");
        Same(ExitCode.Damaged, Take(Signed(Text()), [.. File, 0]).Code, "one byte more");
        Same(ExitCode.Damaged, Take(Signed(Text()), []).Code, "nothing");
        Same((ExitCode.Damaged, 0), Take(Signed(Text()), new byte[50_000_000]), "a file without an end");
        // Not even for a moment: somebody could end the setup then.
        var path = Path.Combine(Path.GetTempPath(), $"passtunnel-update-{Guid.NewGuid()}");
        var about = UpdateStatement.Read(Signed(Text()), Key)!;
        try { Update.Keep(about, new Watched(other, () => { if (System.IO.File.Exists(path)) throw new CheckFailed("it is written before it is checked"); }), path); }
        catch (SetupFailed) { }
        // It changes after the first look.
        try
        {
            Update.Keep(about, new Changing(File, other), path).Dispose();
            throw new CheckFailed("a file that changes was taken");
        }
        catch (SetupFailed e) { Same((ExitCode.Damaged, false), (e.Code, System.IO.File.Exists(path)), "a file that changes"); }
    }

    private sealed class Watched(byte[] content, Action onRead) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count) { onRead(); return base.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { onRead(); return base.Read(buffer); }
    }

    /// Has the second content as soon as somebody goes back to its start.
    private sealed class Changing(byte[] first, byte[] second) : MemoryStream([.. first])
    {
        public override long Position
        {
            get => base.Position;
            set
            {
                base.Position = 0;
                Write(second);
                base.Position = value;
            }
        }
    }

    private static void OtherChoice()
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(File));
        Same((ExitCode.Ok, File.Length), Take(Signed(Text()), chosen: new(V2, hash, false)), "the chosen one");
        // Genuine and newer than the installed one, but not what the person has seen.
        foreach (var version in new[] { "1.8.5", "1.9.0-beta.1", "1.9.1" })
            Same((ExitCode.Damaged, 0), Take(Signed(Text(version)), chosen: new(V2, hash, false)), version);
        Same((ExitCode.Damaged, 0), Take(Signed(Text()), chosen: new(V2, new('0', 64), false)), "another file of the same version");
        Same($"1.9.0 {hash}", new Chosen(V2, hash, false).ToString(), "words");
        Same($"1.9.0 {hash} --ends-connection", new Chosen(V2, hash, true).ToString(), "words with a connection");
    }

    private static void AfterPowerCut()
    {
        ReleaseVersion next = new(1, 10, 0);
        Same((ExitCode.Ok, File.Length), Take(Signed(Text()), before: V1), "with the old files");
        Same((ExitCode.Ok, File.Length), Take(Signed(Text()), before: V2), "the same version again");
        Same((ExitCode.Newer, 0), Take(Signed(Text()), before: next), "older than the files");
        Same((ExitCode.Newer, 0), Take(Signed(Text("1.8.0")), before: V1), "the version before");
        foreach (var (version, unfinished, expected) in new (object?, object?, InstalledVersion)[]
        {
            ("1.9.0", null, new(V2, false)), ("1.9.0", "1.8.0", new(V1, true)), ("1.9.0", "", new(null, true)), (null, null, new(null, false)), (7, null, new(null, false))
        }) Same(expected, InstalledVersion.Read(name => name == "Version" ? version : name == "Unfinished" ? unfinished : null), $"{version} {unfinished}");
        Same(false, new InstalledVersion(null, true).GivesWayTo(V2, V1), "a first installation that was cut off");
    }

    private const string Sid = "S-1-5-21-1-2-3-1001";

    private static void Askers()
    {
        foreach (var by in new[] { new Asker(2, Sid, true), new Asker(0, "S-1-5-18", false) })
        {
            List<string> words = [.. $"update {new Chosen(V2, "hash", false, by)}".Split(' ')];
            Same((true, by, "update 1.9.0 hash"), (Asker.Take(words, out var found), found!, string.Join(' ', words)), by.ToString());
        }
        List<string> none = ["update", "1.9.0", "hash"];
        Same((true, null, 3), (Asker.Take(none, out var nobody), nobody, none.Count), "without it");
        foreach (var wrong in new[] { "--for", "--for 2", $"--for {Sid}", $"--for -1 {Sid}", $"--for 99999999999 {Sid}", "--for 2 alice", "--for 2 S-1-5-", $"--for 2 {Sid}\n", $"--for 2 {Sid}\"", "--background" })
            Same(false, Asker.Take(["update", .. wrong.Split(' ')], out _), wrong);
    }

    private static void FromService()
    {
        Same("/S /UPDATE", Update.Words(new(V2, "", true, new(2, Sid, true))), "from the service");
        Same(("--after-update --background", ""), (Update.WordsForApp(new(2, Sid, true)), Update.WordsForApp(new(2, Sid, false))), "for the app");
        Same(("/UPDATE", "/UPDATE /ENDS"), (Update.Words(new(V2, "", false)), Update.Words(new(V2, "", true))), "after the question of Windows");
    }

    private static void Held()
    {
        // Other systems do not keep a program from writing to a file that another one has open.
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"passtunnel-update-{Guid.NewGuid()}");
        try
        {
            using (Update.Keep(UpdateStatement.Read(Signed(Text()), Key)!, new MemoryStream(File), path))
            {
                try { new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose(); }
                catch (IOException) { return; }
                throw new CheckFailed("it can be written to");
            }
        }
        finally { System.IO.File.Delete(path); }
    }

    private static void Led()
    {
        // The copy says each line after so many milliseconds, and ends then.
        static (bool Runs, bool IsTold) Lead(int patience, int start, params (int After, string Line)[] lines)
        {
            using var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            using var reader = new StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, pipe.ClientSafePipeHandle));
            var orders = new StringWriter();
            var copy = Task.Run(() =>
            {
                using var writer = new StreamWriter(pipe) { AutoFlush = true };
                foreach (var (after, line) in lines)
                {
                    Thread.Sleep(after);
                    writer.WriteLine(line);
                }
            });
            var runs = Update.Lead(reader, orders, TimeSpan.FromMilliseconds(patience), TimeSpan.FromMilliseconds(start), out var isTold);
            var word = orders.ToString();
            copy.Wait();
            Same(word, orders.ToString(), "a word that comes later");
            Same(isTold, word.Trim() == Update.Go, "the word");
            return (runs, isTold);
        }
        Same((true, true), Lead(5000, 5000, (0, "Updating"), (0, Update.Ready), (0, Update.Started)), "in time");
        Same((false, false), Lead(200, 5000, (600, Update.Ready), (0, Update.Started)), "too late");
        Same((true, true), Lead(1000, 9000, (0, Update.Ready), (2000, Update.Started)), "an installer that takes long to start");
        Same((false, true), Lead(5000, 300, (0, Update.Ready), (900, Update.Started)), "one that takes too long to start");
        Same((false, false), Lead(5000, 5000, (0, "The update has no valid signature.")), "refused");
        Same((false, true), Lead(5000, 5000, (0, Update.Ready), (0, "Access is denied.")), "an installer that does not start");
    }

    private static void ComesBack()
    {
        foreach (var wrong in new[] { "", "wait", "read", "write", "service", "app" })
        {
            var machine = new FakeMachine();
            machine.Folders[Place.New] = new(V1, IsProtected: false);
            new Setup(machine).Install(V1, new(@"PC\alice", Sid));
            // The installer was ended after it stopped the service.
            machine.State = ServiceState.Stopped;
            List<string> done = [];
            void Step(string name)
            {
                if (name == wrong) throw new InvalidOperationException("this fails");
                done.Add(name);
            }
            if (wrong == "service") machine.FailsAt = machine.Changes + 1;
            machine.RecordFails = wrong == "read";
            Update.After(machine, V2, () => { Step("wait"); return -1; }, true, code => { Same(wrong == "wait" ? 1 : -1, code, $"{wrong}: exit code"); Step("write"); }, () => { That(machine.IsAlone, "another installer can begin before the app is back"); Step("app"); }, () => Step("tidy"));
            Same(string.Join(' ', new[] { "wait", "write", "app", "tidy" }.Except([wrong])), string.Join(' ', done), $"with \"{wrong}\"");
            Same((wrong == "service" ? ServiceState.Stopped : ServiceState.Running, wrong != "service"), (machine.State, machine.Connects && machine.State == ServiceState.Running), $"{wrong}: the service");
            Same(wrong != "", machine.Said.Any(text => text.Contains("this fails")), $"{wrong}: the log");
        }
        // One that did not run before stays as it is, and so does one after an update that went well.
        var still = new FakeMachine();
        still.Folders[Place.New] = new(V2, IsProtected: false);
        new Setup(still).Install(V2, null);
        still.State = ServiceState.Stopped;
        Update.After(still, V1, () => 27, false, code => Same(27, code, "exit code"), () => { }, () => { });
        Update.After(still, V2, () => -1, true, code => Same(0, code, "what is there counts"), () => { }, () => { });
        Update.After(still, V1, () => 0, false, code => Same(1, code, "a version that is not there"), () => { }, () => { });
        Same(ServiceState.Stopped, still.State, "a service that did not run");
    }

    private static void OpensAgain()
    {
        // How often it is seen, whether it is started then, and how long that takes at most.
        foreach (var (seen, isStarted) in new[] { (0, true), (1, true), (20, true), (int.MaxValue, false) })
        {
            var (looks, starts, waited) = (0, 0, TimeSpan.Zero);
            Update.OpenAgain(() => looks++ < seen, () => starts++, pause => waited += pause);
            Same(isStarted ? 1 : 0, starts, $"seen {seen} times");
            Same(isStarted ? TimeSpan.FromMilliseconds(250) * seen : TimeSpan.FromSeconds(10), waited, $"seen {seen} times: the wait");
        }
    }

    private static void EndedInTheMiddle()
    {
        var count = 0;
        // Before the service runs again nobody can be connected, and then somebody can.
        foreach (var isConnected in new[] { false, true })
        foreach (var (name, machine) in SetupChecks.CutUpdates())
        {
            machine.AppRuns = false;
            if (isConnected && !machine.Exists(Place.Installed)) continue;
            if (isConnected) machine.State = ServiceState.Running;
            machine.HasConnection = isConnected;
            var written = 0;
            Update.After(machine, V2, () => -1, true, code => written = code, () => { }, () => { });
            Same((-1, ServiceState.Running, false), (written, machine.State, machine.HasLostConnection), $"{name}: the service");
            Same((isConnected, isConnected), (machine.Kept.IsUnfinished, machine.HasConnection), $"{name}: going back\n{machine.All}");
            if (isConnected) continue;
            Same((V1, true), (machine.Folders[Place.Installed].Version, machine.Connects), $"{name}: afterwards");
            count++;
        }
        That(count > 10, $"only {count} were cut");
        // Another installer does it, which has stopped the service for that.
        var (_, busy) = SetupChecks.CutUpdates().First(cut => cut.Machine.Exists(Place.Installed) && cut.Machine.State == ServiceState.Stopped);
        busy.IsLocked = true;
        var (before, isOpen) = (busy.All, false);
        Update.After(busy, V2, () => -1, true, _ => { }, () => isOpen = true, () => throw new CheckFailed("it starts a program of the installed files"));
        Same((before, true), (busy.All, isOpen), "beside another installer");
    }

    private static void StillStopping()
    {
        // The installer was ended as soon as the service had said yes.
        var machine = new FakeMachine();
        machine.Folders[Place.New] = new(V1, IsProtected: false);
        new Setup(machine).Install(V1, new(@"PC\alice", Sid));
        machine.IsStopping = true;
        Update.After(machine, V2, () => -1, true, _ => { }, () => { }, () => { });
        Same((false, true), (machine.IsStopping, machine.Connects), "the service");

        // What Windows says of it, one after the other, and whether it is started.
        static string Run(int error, params uint[] states)
        {
            var (at, seconds, last, isStarted) = (0, 0, 0u, false);
            try
            {
                WindowsService.Starts(() => last = states[Math.Min(at++, states.Length - 1)], () =>
                {
                    That(last != 3, "it is started while it stops");
                    isStarted = true;
                    return error;
                }, () => { }, () => TimeSpan.FromSeconds(seconds++), () => { });
            }
            catch (Exception e) when (e is not CheckFailed) { return $"{isStarted} {e.GetType().Name}"; }
            return $"{isStarted} {last}";
        }
        Same("True 4", Run(0, 3, 3, 1, 2, 4), "one that is stopping");
        Same("True 4", Run(1056, 4), "one that runs");
        Same("False TimeoutException", Run(0, 3), "one that does not end");
        Same("True TimeoutException", Run(0, 1, 2), "one that does not start");
        Same("True Win32Exception", Run(5, 1), "access denied");
        Same("True Win32Exception", Run(1053, 1), "one that is always too slow");
        var (starts, state) = (0, 1u);
        WindowsService.Starts(() => state, () =>
        {
            if (++starts < 3) return 1053;
            state = 4;
            return 0;
        }, () => throw new CheckFailed("it is not switched off"), () => TimeSpan.Zero, () => { });
        Same((3, 4u), (starts, state), "one that is too slow twice");
        var isOff = true;
        WindowsService.Starts(() => isOff ? 1u : 4u, () => isOff ? 1058 : 0, () => isOff = false, () => TimeSpan.Zero, () => { });
        That(!isOff, "one that is switched off stays so");
    }

    private static void WaitsForOthers()
    {
        // In minutes: until when the installer has the lock, and until when its setup runs.
        static (bool IsAlone, int Minutes, bool IsHeld) Run(int locked, int works)
        {
            var (now, isHeld) = (0, false);
            IDisposable? Take()
            {
                if (now < locked) return null;
                isHeld = true;
                return new Reservation(() => isHeld = false);
            }
            var alone = WindowsMachine.Alone(Take, () => now < works, () => TimeSpan.FromMinutes(now), () => now++);
            return (alone != null, now, isHeld);
        }
        Same((true, 0, true), Run(0, 0), "nobody else");
        Same((true, 3, true), Run(3, 3), "an installer");
        Same((true, 5, true), Run(3, 5), "its setup goes on");
        Same((false, 30, false), Run(3, 99), "a setup that does not end");
        Same((false, 30, false), Run(99, 99), "an installer that does not end");
    }

    private static void OnlyOurs()
    {
        // Only Windows has jobs.
        if (!OperatingSystem.IsWindows()) return;
        static Process Wait() => Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c pause") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        using var other = Wait();
        using var offspring = new Offspring();
        using var ours = Wait();
        try { Same((false, true), (offspring.Has(other), offspring.Has(ours)), "whose it is"); }
        finally
        {
            other.Kill();
            ours.Kill();
        }
    }

    private static void StopsOnce()
    {
        // What Windows says to the stop, one after the other, and after how many looks it has stopped.
        static (int Sent, string Result, string Said) Run(int[] answers, int stopsAfter, bool isFree = true, bool keeps = true)
        {
            var (looks, sent, said, isKept, seconds) = (0, 0, "", false, 0);
            string result;
            try
            {
                result = WindowsService.Stops(() => looks++ >= stopsAfter, () =>
                {
                    That(!keeps || isKept, "somebody can connect while it stops");
                    return answers[Math.Min(sent++, answers.Length - 1)];
                }, !keeps ? null : () => (isKept = isFree) ? new Reservation(() => isKept = false) : null, text => said += text, () => TimeSpan.FromSeconds(seconds++), () => { }).ToString();
            }
            catch (Exception e) when (e is not CheckFailed) { result = e.GetType().Name; }
            That(!isKept, "it keeps the service from connecting for ever");
            return (sent, result, said);
        }
        Same((2, "True", true), Run([0, 1061], 3) is var idle ? (idle.Sent, idle.Result, idle.Said.StartsWith("Nobody")) : default, "nobody is connected");
        Same((0, "False", true), Run([0], 3, isFree: false) is var busy ? (busy.Sent, busy.Result, busy.Said.StartsWith("Somebody")) : default, "somebody is");
        Same((0, "True", ""), Run([0], 0, isFree: false), "one that has stopped");
        Same((2, "True", ""), Run([0, 1062], 3, keeps: false), "when a connection may end");
        Same((1, "Win32Exception"), Run([5], 5) is var refused ? (refused.Sent, refused.Result) : default, "access denied");
        Same("TimeoutException", Run([0], 9999).Result, "one that hangs");
    }

    private static void AtWork()
    {
        var folder = Directory.CreateTempSubdirectory("passtunnel-lock-").FullName;
        try
        {
            var installed = Path.Combine(folder, "PassTunnel");
            var tools = Directory.CreateDirectory(installed + ".setup").FullName;
            bool Is(string? unfinished) => InstalledVersion.IsAtWork(name => name == "Unfinished" ? unfinished : "1.9.0", installed + Path.DirectorySeparatorChar);
            Same(false, Is("1.8.0"), "after a power cut");
            using (new FileStream(Path.Combine(tools, InstalledVersion.Lock), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                Same((true, false), (Is("1.8.0"), Is(null)), "with an installer, and with one that is done");
            Same(false, Is("1.8.0"), "after it was ended");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void That(bool isTrue, string what)
    {
        if (!isTrue) throw new CheckFailed(what);
    }

    private static void Hashes()
    {
        Same(true, UpdateStatement.IsHash(new('a', 64)), "a hash");
        foreach (var text in new[] { "", new('a', 63), new('a', 65), new('A', 64), new('g', 64), new string('a', 63) + " " }) Same(false, UpdateStatement.IsHash(text), text);
    }

    private static void NoKey()
    {
        foreach (var (key, installed) in new (string?, ReleaseVersion?)[] { (null, V1), (Key, null) })
        {
            try { Update.Check(new MemoryStream(Signed(Text())), key, new(installed, false), new(V2, Convert.ToHexStringLower(SHA256.HashData(File)), false)); }
            catch (SetupFailed e) when (e.Code == ExitCode.Failed) { continue; }
            throw new CheckFailed("it was taken");
        }
        Same(ExitCode.Damaged, Take(Signed(Text()), key: "no key").Code, "a key that is none");
    }

    private static void FromBeta()
    {
        var machine = new FakeMachine();
        foreach (var version in new ReleaseVersion[] { new(1, 9, 0, 1), new(1, 9, 0, 2), V2 })
        {
            machine.Folders[Place.New] = new(version, IsProtected: false);
            new Setup(machine).Install(version, new(@"PC\alice", "S-1-5-21-1-2-3-1001"));
            Same(version, machine.Kept.Version, "record");
        }
        machine.Folders[Place.New] = new(new(1, 9, 0, 3), IsProtected: false);
        try { new Setup(machine).Install(new(1, 9, 0, 3), null); }
        catch (SetupFailed e) when (e.Code == ExitCode.Newer) { return; }
        throw new CheckFailed("a beta took the place of its version");
    }
}

internal sealed class Reservation(Action onEnd) : IDisposable
{
    public void Dispose() => onEnd();
}
