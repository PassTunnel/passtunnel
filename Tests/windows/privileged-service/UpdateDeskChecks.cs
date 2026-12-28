using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using PassTunnel.Shared;
using static PassTunnel.Service.Tests.PolicyChecks;

namespace PassTunnel.Service.Tests;

/// What a member can and cannot do with `update`, with a setup that is made up and a key of its own.
internal static class UpdateDeskChecks
{
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static readonly Caller Alice = new(Sid, 2, []), Bob = new("S-1-5-21-1-2-3-1002", 3, []);
    private static readonly ECDsa Signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string Key = Signer.ExportSubjectPublicKeyInfoPem();
    private static readonly byte[] Installer = RandomNumberGenerator.GetBytes(700_000);
    private static readonly InstalledVersion Installed = new(new(1, 8, 0), false);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class World
    {
        public string Folder { get; } = Path.Combine(Directory.CreateTempSubdirectory("passtunnel-desk-").FullName, "update");
        public Clock Clock { get; } = new();
        public SessionManager Sessions { get; init; } = new(null!, (_, _, _, _, _) => throw new InvalidOperationException(), () => [], _ => "", () => new HashSet<string>(), () => false);
        public List<string> Runs { get; } = [];
        public Func<Task<int?>> Setup { get; set; } = () => Task.FromResult<int?>(0);
        public DateTimeOffset? Failed { get; set; }

        /// What the setup finds.
        public byte[]? Staged { get; private set; }
        public TimeSpan Silence { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan Longest { get; init; } = TimeSpan.FromSeconds(20);
        private UpdateDesk? desk;
        public UpdateDesk Desk => desk ??= new(Key, Sessions, Folder, version => Installed.GivesWayTo(version, null), () => Failed, words =>
        {
            Runs.Add(words);
            Staged = File.ReadAllBytes(Path.Combine(Folder, UpdateDesk.Installer));
            if (!File.Exists(Path.Combine(Folder, UpdateDesk.Statement))) throw new InvalidOperationException("no statement");
            return Setup();
        }, Clock) { Silence = Silence, Longest = Longest };

        /// <param name="send">Null: the client leaves instead of sending the installer.</param>
        /// <returns>The codes, one after the other. "gone" when the service hangs up.</returns>
        public async Task<string> Ask(Request request, byte[]? send, Caller? caller = null, TimeSpan pause = default, int part = 100_000)
        {
            var name = $"passtunnel-{Guid.NewGuid():N}"[..20];
            await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());
            var served = Task.Run(async () =>
            {
                try
                {
                    Reply reply;
                    try { reply = await Desk.Handle(caller ?? Alice, request, server, default); }
                    catch (RefusedException e) { reply = e.Reply; }
                    // As the service does, too: this pipe has no room, so on Windows a write waits for the reader, and one that still sends itself does not read.
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await Frame.Write(server, reply, limit.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
                // As the service does, whatever the client still wants to send.
                finally { server.Dispose(); }
            });
            var said = new List<string>();
            try
            {
                var first = await Frame.Read<Reply>(client, default);
                said.Add(first.Code);
                if (first.Code == UpdateCodes.SendInstaller)
                {
                    if (send == null) client.Dispose();
                    else
                    {
                        for (var at = 0; at < send.Length; at += part)
                        {
                            await client.WriteAsync(send.AsMemory(at, Math.Min(part, send.Length - at)));
                            if (pause != default) await Task.Delay(pause);
                        }
                        var last = await Frame.Read<Reply>(client, default);
                        said.Add(last.Detail == null ? last.Code : $"{last.Code} {last.Detail}");
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { said.Add("gone"); }
            await served;
            return string.Join(", ", said);
        }

        /// <exception cref="TimeoutException">Better than checks that stand still without a word.</exception>
        public string Say(Request request, byte[]? send, Caller? caller = null) => Ask(request, send, caller).WaitAsync(TimeSpan.FromMinutes(1)).GetAwaiter().GetResult();
        public bool IsClean => !Directory.Exists(Folder);
    }

    private static byte[] Signed(string version = "1.9.0", byte[]? file = null, ECDsa? signer = null)
    {
        file ??= Installer;
        var text = $"PassTunnel update 1\nversion {version}\nplatform windows-x64\nfile PassTunnel-{version}-Windows-x64.exe\nsize {file.Length}\nsha256 {Convert.ToHexStringLower(SHA256.HashData(file))}\n";
        return Encoding.ASCII.GetBytes($"{text}signature {Convert.ToBase64String((signer ?? Signer).SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))}\n");
    }

    private static Request Update(byte[]? statement = null, bool? background = null) => new("update", Statement: statement ?? Signed(), Background: background);

    private const string Taken = "send_installer, update_started";

    public static void Run()
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Installer));
        var world = new World();
        Check("a signed newer installer gets to the setup", world.Say(Update(background: true), Installer) == Taken && world.Staged!.SequenceEqual(Installer));
        Check("which is told the version, the hash and what Windows says of the client", world.Runs is [var words] && words == $"update 1.9.0 {hash} --for 2 {Sid} --background");
        Check("nothing of it is left", world.IsClean);
        Check("without the word the app gets its window back", world.Say(Update(), Installer, Bob) == Taken && world.Runs[^1] == $"update 1.9.0 {hash} --for 3 {Bob.User}");

        world = new World();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var changed = Signed();
        changed[30] ^= 1;
        Check("without our signature not a byte of the installer is taken", new[] { Signed(signer: other), changed, [], new byte[5000] }.All(text => world.Say(Update(text), Installer) == UpdateCodes.NotGenuine));
        Check("nor for a version that is not newer", new[] { "1.8.0", "1.7.9", "1.8.0-beta.3" }.All(version => world.Say(Update(Signed(version)), Installer) == UpdateCodes.NotNewer));
        Check("a request with anything else in it is refused", new[]
        {
            new Request("update"), Update() with { Config = [1] }, Update() with { Username = [1] }, Update() with { Secret = [1] }, Update() with { ProfileId = "work" }, Update() with { OneTime = true }, Update() with { All = true }
        }.All(request => world.Say(request, Installer) == "bad_request"));
        Check("a path, a word for the setup or a session has no field", new object[]
        {
            new { op = "update", path = @"C:\evil.exe" }, new { op = "update", arguments = "--ends-connection" }, new { op = "update", session = 1 }, new { op = "update", endsConnection = true }
        }.All(request => Code(() => Frame.Parse<Request>(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(request)))) == "bad_request"));
        Check("and the setup never ran for any of them", world.Runs.Count == 0 && world.IsClean);

        var wrong = Installer.ToArray();
        wrong[^1] ^= 1;
        Check("another file than the signed one never gets to the setup", world.Say(Update(), wrong) == "send_installer, update_not_genuine" && world.Runs.Count == 0 && world.IsClean);
        Check("what comes after the signed bytes is not read", world.Say(Update(), [.. Installer, .. wrong]) is Taken or "send_installer, gone" && world.Staged!.SequenceEqual(Installer));
        world = new World();
        Check("a client that leaves in the middle leaves nothing", world.Say(Update(), null) == "send_installer" && world.Runs.Count == 0 && world.IsClean);
        Check("and the next one can go on", world.Say(Update(), Installer) == Taken);

        world = new World { Silence = TimeSpan.FromMilliseconds(300) };
        Check("a client that stops sending is hung up", world.Say(Update(), Installer[..1000]) == "send_installer, gone" && world.IsClean);
        world = new World { Longest = TimeSpan.FromMilliseconds(600) };
        Check("so is one that sends for ever, a little at a time", world.Ask(Update(), Installer, pause: TimeSpan.FromMilliseconds(50), part: 1000).Result == "send_installer, gone" && world.IsClean && world.Runs.Count == 0);

        world = new World();
        var release = new TaskCompletionSource<int?>();
        world.Setup = () => release.Task;
        var first = world.Ask(Update(), Installer);
        while (world.Runs.Count == 0) Thread.Sleep(10);
        Check("there is one update at a time for everybody", world.Say(Update(), Installer, Bob) == UpdateCodes.InProgress && world.Runs.Count == 1);
        release.SetResult(27);
        Check("what the setup says comes back", first.Result == "send_installer, update_failed 27");
        foreach (var (code, reply) in new (int?, string)[]
        {
            (20, UpdateCodes.NotNewer), (23, UpdateCodes.NotGenuine), (25, UpdateCodes.InProgress), (28, UpdateCodes.AppOpen), (1, "update_failed 1"), (null, "update_failed the setup does not end")
        })
        {
            world = new World { Setup = () => Task.FromResult(code) };
            Check($"also {reply}", world.Say(Update(), Installer) == $"send_installer, {reply}" && world.IsClean);
        }

        world = new World();
        for (var i = 0; i < UpdateDesk.EachHour; i++) world.Say(Update(), wrong);
        Check("a user who sends again and again has to wait", world.Say(Update(), Installer) == UpdateCodes.Later);
        Check("and nobody else", world.Say(Update(), Installer, Bob) == Taken);
        world.Clock.Now += TimeSpan.FromMinutes(61);
        Check("for an hour", world.Say(Update(), Installer) == Taken);
        world.Failed = world.Clock.Now - TimeSpan.FromMinutes(59);
        Check("after one that failed everybody waits", world.Say(Update(), Installer) == UpdateCodes.Later && world.Say(Update(), Installer, Bob) == UpdateCodes.Later);
        world.Failed = world.Clock.Now - TimeSpan.FromMinutes(61);
        Check("for an hour, too", world.Say(Update(), Installer) == Taken);
        const string at = "2026-12-24T10:00:00Z";
        Check("a failure is what the setup has written down as one", new[] { 1, 23, 30, 31, 3221225477L }.Take(4).All(code => UpdateDesk.FailureIn($"1.9.0 {code} {at}") == DateTimeOffset.Parse(at)));
        Check("a success, a bad moment and one that is at work are none", new[] { $"1.9.0 0 {at}", $"1.9.0 25 {at}", $"1.9.0 27 {at}", $"1.9.0 28 {at}", $"1.9.0 - {at}", "", "x", null }.All(text => UpdateDesk.FailureIn(text) == null));

        world = new World();
        Directory.CreateDirectory(world.Folder);
        File.WriteAllText(Path.Combine(world.Folder, UpdateDesk.Installer), "left by a power cut");
        world.Desk.Clear();
        Check("what a crash has left goes at the start", world.IsClean);
        Check("nobody updates while the service stops", Stopping(world.Sessions) && world.Say(Update(), Installer) == "service_stopping");

        static bool Stopping(SessionManager sessions)
        {
            sessions.Shutdown();
            return true;
        }
    }

    /// With tunnels that are made up.
    public static void Run(PassTunnelCore core)
    {
        var connection = new OwnerChecks.World(core);
        var world = new World { Sessions = connection.Manager };
        Check("the service takes no update while somebody is connected, from nobody", world.Say(Update(), Installer, OwnerChecks.Alice) == "already_connected" && world.Say(Update(), Installer, OwnerChecks.Bob) == "in_use" && world.Runs.Count == 0);
        world.Failed = world.Clock.Now;
        Check("it says first that it takes none for an hour, so that nobody ends a connection for nothing", world.Say(Update(), Installer, OwnerChecks.Alice) == UpdateCodes.Later);
        connection.IsBeingInstalled = true;
        connection.Ask(OwnerChecks.Alice, "disconnect");
        var before = connection.Session;
        Check("while an installer is at work, nobody connects", connection.Connect(OwnerChecks.Alice).Result.Code == UpdateCodes.Updating && connection.Session == before);
        connection.IsBeingInstalled = false;
        var asked = connection.Connect(OwnerChecks.Alice);
        Check("and at once when it is done, or was ended", connection.Session != before && connection.Ask(OwnerChecks.Alice, "status").Code == "connecting");
        // The setup has the log when the session wants it.
        connection.Session!.End(new(UpdateCodes.Updating));
        Check("a connect that finds the log held says so", asked.Result.Code == UpdateCodes.Updating && connection.Session.Ended.Result.Code == UpdateCodes.Updating);
        Check("and leaves nothing behind", connection.Ask(OwnerChecks.Alice, "status") is { Code: "disconnected", LastEnd.Reason: Reasons.Requested } && !connection.Connect(OwnerChecks.Alice).IsCompleted);

        foreach (var wrong in new[] { "", "undo", "log" })
        {
            List<string> done = [];
            void Step(string name)
            {
                done.Add(name);
                if (name == wrong) throw new InvalidOperationException();
            }
            try { Session.CleanUp(() => Step("undo"), () => Step("log"), () => Step("sign")); }
            catch (InvalidOperationException) { }
            Check($"the sign for the setup goes at the very end{(wrong == "" ? "" : $", also when \"{wrong}\" fails")}", string.Join(' ', done) == "undo log sign");
        }
        // Other systems do not keep a program from writing to a file that another one has open.
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), $"passtunnel-log-{Guid.NewGuid()}");
        using (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read)) Check("a log that the setup holds is no failure", Code(() => OpenVpnLog.Open(path)) == UpdateCodes.Updating);
        OpenVpnLog.Open(path).Close();
        OpenVpnLog.Open(path).Close();
        Check("one that was closed can be opened again", true);
        using (OpenVpnLog.Shared(path, FileMode.OpenOrCreate))
        {
            var log = OpenVpnLog.Open(path);
            using (OpenVpnLog.Shared(path, FileMode.OpenOrCreate)) log.Write("a line");
            log.Close();
            // As the setup looks at it.
            Check("sessions share the sign, and the setup sees it until the last one is over", Throws<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose()));
        }
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose();
        File.Delete(path);
    }
}
