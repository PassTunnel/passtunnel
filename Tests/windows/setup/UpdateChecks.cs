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
        ("nobody can change the installer until it is over", Held),
        ("the copy gets the word to start only in time, and after it only the copy says how it went", Led),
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
    /// <returns>And how long the file is that is left.</returns>
    private static (ExitCode Code, long Left) Take(byte[] statement, byte[]? file = null, ReleaseVersion? installed = null, string? key = null, Chosen? chosen = null)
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
            using var kept = Update.Keep(Update.Check(new MemoryStream(statement), key ?? Key, installed ?? V1, chosen), new MemoryStream(file ?? File), path);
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
        static (bool Runs, bool HasWord) Lead(int patience, params (int After, string Line)[] lines)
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
            var runs = Update.Lead(reader, orders, TimeSpan.FromMilliseconds(patience));
            var word = orders.ToString();
            copy.Wait();
            Same(word, orders.ToString(), "a word that comes later");
            return (runs, word.Trim() == Update.Go);
        }
        Same((true, true), Lead(5000, (0, "Updating"), (0, Update.Ready), (0, Update.Started)), "in time");
        Same((false, false), Lead(200, (600, Update.Ready), (0, Update.Started)), "too late");
        Same((true, true), Lead(1000, (0, Update.Ready), (2000, Update.Started)), "an installer that takes long to start");
        Same((false, false), Lead(5000, (0, "The update has no valid signature.")), "refused");
        Same((false, true), Lead(5000, (0, Update.Ready), (0, "Access is denied.")), "an installer that does not start");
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
            try { Update.Check(new MemoryStream(Signed(Text())), key, installed, new(V2, Convert.ToHexStringLower(SHA256.HashData(File)), false)); }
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
