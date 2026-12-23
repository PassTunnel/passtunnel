using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The app without its window, with the files, the encryption, the clock and the service of Windows. Run as a standard user by
/// Tests/windows/run-privileged-service-proof.ps1, whose server is asked for here. The clipboard and the desktop are made up: that user has none.
internal static class WholeWay
{
    private sealed class App
    {
        private readonly Loop loop = new();
        private readonly FakeDesktop desktop = new();
        private readonly WindowsNetwork network = new();
        public AppState State { get; }
        public LiveActions Actions => (LiveActions)State.Actions;
        public bool HasExited => desktop.HasExited;

        public App(Library library)
        {
            SynchronizationContext.SetSynchronizationContext(loop);
            State = LiveActions.Start(new(
                new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), library, new PipeService(ServiceManager.IsInstalled), desktop, new FakeClipboard(), TimeProvider.System, new Updater(new FakeReleases(), new FakeUpdateFolder(), new FakeInstaller(new()), null, SettingsState.AppVersion), network));
            Actions.CheckService();
        }

        public void Until(Func<bool> isDone, string what, int seconds = 30)
        {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (!isDone())
            {
                if (DateTime.UtcNow > end) throw new CheckFailed($"waited {seconds} s for: {what}");
                loop.Settle();
                Actions.Tick();
                Thread.Sleep(50);
            }
        }

        public ProfileState Import(string path, string password, string secret)
        {
            Actions.OpenFile(path);
            Until(() => State.Page is ReviewState or AddState { HasError: true }, "the review");
            var review = State.Page as ReviewState ?? throw new CheckFailed($"refused: {((AddState)State.Page).ErrorText}");
            That(review.Skipped.Any(line => line.Text.Contains("block-outside-dns")), "the option for Windows is not among the lines left out");
            (review.Name, review.UserName, review.Password, review.Secret.Text) = ("Work", "alice", password, secret);
            review.Add.Execute(null);
            return State.Page as ProfileState ?? throw new CheckFailed($"not added: {review.NextStep}");
        }

        public void Connect(ProfileState profile)
        {
            State.Connect(profile);
            // A code that was sent has to run out first.
            Until(() => profile.IsUp || profile.HasFailure, "the connection", 130);
            That(profile.IsUp, $"it failed: {(profile.HasFailure ? $"{Failed(profile).Kind} {Failed(profile).Reason}" : "")}");
        }

        public void Disconnect(ProfileState profile)
        {
            Actions.Disconnect(profile);
            Until(() => profile.Connection is Connection.None, "the end");
        }
    }

    /// Prints one line as a reply of the service has it, and nothing secret.
    public static int Run(string library, string profile, string expected)
    {
        var password = Console.In.ReadLine() ?? "";
        var (code, detail) = ("failed", "");
        try
        {
            That(Directory.Exists(DiskFiles.DefaultRoot) == expected is "reconnected" or "moved", "this user has the app already, or not yet");
            var core = new Library(new(library));
            detail = expected == "connected" ? Connects(core, profile, password) : expected == "reconnected" ? Reconnects(core) : expected == "moved" ? Moves(core) : Refused(core, profile, password, Enum.Parse<ServiceState>(expected));
            code = expected;
        }
        catch (CheckFailed e) { detail = e.Message; }
        // Of others, the words could have something secret in them.
        catch (Exception e) { detail = $"{e.GetType().Name} {e.StackTrace?.Split('\n').FirstOrDefault(line => line.Contains("PassTunnel"))?.Trim()}"; }
        Console.WriteLine(JsonSerializer.Serialize(new { code, detail }));
        return code == expected ? 0 : 1;
    }

    private static string NewSecret()
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        return RandomNumberGenerator.GetString(letters, 32);
    }

    private static string Connects(Library library, string path, string password)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        That(app.State.Page is AddState, "the first page is not the one to add a profile");
        var secret = NewSecret();
        var work = app.Import(path, password, secret);
        var files = NothingSecretOnDisk(library, password, secret);

        app.Connect(work);
        Same("10.86.0.2", work.Address, "address");
        Same("10.86.0.0/24 10.99.0.0/24", string.Join(' ', work.Routes.Order()), "routes");
        Same("10.86.0.1 for corp.example", work.Dns, "DNS");
        Uses();
        NothingSecretOnDisk(library, password, secret);

        // The app ends, and the next one finds the connection.
        app = new App(library);
        work = app.State.Profiles.Single();
        app.Until(() => work.IsUp, "the connection that is there");
        Same("10.86.0.2", work.Address, "address after a new start");
        app.Disconnect(work);
        app = new App(library);
        work = app.State.Profiles.Single();
        app.Connect(work);
        Uses();
        app.Actions.Quit();
        That(app.State.Dialog is QuitQuestion, "it ends without a question");
        ((QuitQuestion)app.State.Dialog!).Quit.Execute(null);
        app.Until(() => app.HasExited, "the end of the app");
        return $"{files} files without a secret, two connects, one found again, address, routes and DNS as shown";
    }

    /// Loses the connection in the ways a runner allows. Each time this asks for one on standard output, and the script, which has the rights, does it.
    /// With the profile that `Connects` has left.
    private static string Reconnects(Library library)
    {
        static void Ask(string what) => Console.WriteLine($"please {what}");

        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var work = app.State.Profiles.Single();
        That(!work.Reconnects, "it is on at first");
        work.Edit.Execute(null);
        var edit = (EditState)app.State.Dialog!;
        edit.Reconnects = true;
        edit.Save.Execute(null);
        That(work.Reconnects, $"not saved: {edit.Problem}");

        var said = new List<string>();
        void UpAgain(string after)
        {
            // It can have to wait for a code.
            app.Until(() => work.IsUp || work.HasFailure, $"the connection after {after}", 200);
            That(work.IsUp, $"it stopped after {after}: {(work.HasFailure ? work.Failure!.Message : "")}");
            Same("10.86.0.2", work.Address, $"address after {after}");
            Uses();
            said.Add(after);
        }
        void Lost(string what, int seconds = 20)
        {
            app.Until(() => !work.IsUp, $"the end by {what}", seconds);
            That(work.Reconnect != null, $"it does not reconnect after {what}: {work.LongStatus} {work.Failure?.Message}");
        }

        app.Connect(work);
        Ask("kill openvpn");
        Lost("openvpn");
        var output = new StringWriter();
        // On a thread of its own, because the command is a program without the loop that this one stops for it.
        var exit = Task.Run(() => CommandLine.Run(
            ["status", "--json"], () => new ProfileStore(new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), library), new PipeService(ServiceManager.IsInstalled),
            TimeProvider.System, output, output, () => ReconnectRecord.Load(new DiskFiles(DiskFiles.DefaultRoot)))).GetAwaiter().GetResult();
        That(exit == 0, $"the command ends with {exit}: {output}");
        var status = JsonNode.Parse(output.ToString())![0]!;
        That((string?)status["state"] == "disconnected" && (string?)status["reconnect"]?["phase"] == "waiting" && (int?)status["reconnect"]?["attempt"] == 1, $"the command says: {output}");
        UpAgain("openvpn.exe was killed");
        Ask("take the route");
        Lost("the route");
        UpAgain("its route was taken away");

        // The user begins again, so what comes does not count as a connection that never holds.
        app.Disconnect(work);
        app.Connect(work);
        Ask("stop the server");
        Lost("the silent server", 90);
        // A real try that nobody answers. It must have sent nothing, or it would be the last.
        app.Until(() => work.Reconnect is { Try: 2 } || work.HasFailure, "a try without an answer", 120);
        That(!work.HasFailure, $"it stopped: {work.Failure?.Message}");
        Ask("continue the server");
        UpAgain("the server was silent");

        // Nothing here can sleep. For the app it is the same when Windows holds it for a while.
        Ask("kill openvpn and hold this process");
        app.Until(() => work.Activity.Any(entry => entry.Text == Texts.ActivityWokeUp), "waking up", 90);
        UpAgain("the process was held for 40 s");

        Ask("kill openvpn");
        Lost("openvpn at the end");
        app.Disconnect(work);
        var end = DateTime.UtcNow.AddSeconds(15);
        app.Until(() => DateTime.UtcNow > end, "nothing more");
        That(work.Connection is Connection.None, $"it goes on after a cancel: {work.LongStatus}");
        return string.Join(", ", said) + ", and not after a cancel";
    }

    /// While it waits for the next try, the network is another one. With the profile that `Reconnects` has left.
    private static string Moves(Library library)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var work = app.State.Profiles.Single();
        That(work.Reconnects, "it was not saved that it reconnects");
        app.Connect(work);
        Console.WriteLine("please stop the server");
        app.Until(() => work.Reconnect is { Try: 3 } || work.HasFailure, "two tries without an answer", 200);
        That(!work.HasFailure, $"it stopped: {work.Failure?.Message}");
        Console.WriteLine("please continue the server");
        Console.WriteLine("please change the network");
        app.Until(() => work.Activity.Any(entry => entry.Text == Texts.ActivityNetwork), "the other network", 30);
        That(work.Reconnect is { Try: 1 }, $"it does not count from the start: {work.LongStatus}");
        app.Until(() => work.IsUp || work.HasFailure, "the connection on the other network", 60);
        That(work.IsUp, $"it stopped: {work.Failure?.Message}");
        // Not by a name: group policy has a rule for names by then, so the service sets no DNS.
        Uses(isByName: false);
        app.Disconnect(work);
        return "after two tries without an answer the count began again, and the first try connected";
    }

    /// The network behind the server, by a name that only its DNS server knows. Several tries: the server's own link comes and goes
    /// (wsl-server.sh). That the first packet arrives is shown elsewhere.
    private static void Uses(bool isByName = true)
    {
        var name = !isByName ? "10.99.0.1" : $"n{RandomNumberGenerator.GetInt32(1_000_000, 10_000_000)}.corp.example";
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
        for (var end = DateTime.UtcNow.AddSeconds(30); ;)
        {
            try
            {
                Same("10.99.0.1", string.Join(' ', Dns.GetHostAddresses(name).Select(address => address.ToString())), "address of a name behind the server");
                var page = client.GetStringAsync($"http://{name}:18080/").GetAwaiter().GetResult();
                That(page.TrimEnd().EndsWith(";source=10.86.0.2"), "the page was not asked for through the tunnel");
                return;
            }
            catch (Exception) when (DateTime.UtcNow < end) { Thread.Sleep(500); }
        }
    }

    private static int NothingSecretOnDisk(Library library, string password, string secret)
    {
        using var key = library.ReadSecret(secret);
        string[] secrets = [password, secret, Encoding.UTF8.GetString(key.Hex), "PRIVATE KEY", "CERTIFICATE"];
        var files = Directory.GetFiles(DiskFiles.DefaultRoot, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != "running").ToList();
        That(files.Any(file => file.EndsWith("work.json")), "there is no profile");
        foreach (var file in files)
        {
            var text = File.ReadAllText(file, Encoding.Latin1);
            foreach (var part in text.Split('"').Where(part => part.Length > 40))
                if (Convert.TryFromBase64String(part, new byte[part.Length], out var length) && length > 0) text += Encoding.Latin1.GetString(Convert.FromBase64String(part));
            That(!secrets.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase)), $"a secret is in {Path.GetFileName(file)}");
        }
        return files.Count;
    }

    private static string Refused(Library library, string path, string password, ServiceState state)
    {
        var app = new App(library);
        app.Until(() => app.State.Page is SetupState, "the page about the service");
        var setup = (SetupState)app.State.Page;
        Same(state, setup.Problem, "what the page is about");
        That((setup.CommandText != null) == (state == ServiceState.NoAccess), "the command to join the group");
        var work = app.Import(path, password, NewSecret());
        app.State.Connect(work);
        app.Until(() => work.HasFailure, "the refusal", 60);
        var failure = Failed(work);
        var kind = state == ServiceState.NoAccess ? FailureKind.NoAccess : FailureKind.ServiceNotRunning;
        Same((kind, false), (failure.Kind, failure.SignInSent), "failure");
        return $"{setup.Title}; {work.Failure!.Long}";
    }
}
