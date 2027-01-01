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
    /// The real one, and how often it was asked for a connection.
    private sealed class Counted : IService
    {
        private readonly PipeService service = new(ServiceManager.IsInstalled);
        public int Connects { get; private set; }

        public Task<PassTunnel.ServiceClient.Reply> Send(PassTunnel.ServiceClient.Request request, Func<bool>? isUnwanted = null)
        {
            if (request.Op == "connect") Connects++;
            return service.Send(request, isUnwanted);
        }
    }

    private sealed class App
    {
        private readonly Loop loop = new();
        private readonly FakeDesktop desktop = new();
        private readonly WindowsNetwork network = new();
        private readonly Counted service = new();
        public AppState State { get; }
        public LiveActions Actions => (LiveActions)State.Actions;
        public bool HasExited => desktop.HasExited;
        public int Connects => service.Connects;
        public ProfileState Named(string name) => State.Profiles.Single(profile => profile.Name == name);

        public App(Library library)
        {
            SynchronizationContext.SetSynchronizationContext(loop);
            State = LiveActions.Start(new(
                new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), library, service, desktop, new FakeClipboard(), TimeProvider.System, new Updater(new FakeReleases(), new FakeUpdateFolder(), new FakeInstaller(new()), null, SettingsState.AppVersion), network, new WindowsHello()));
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

        /// One whose server asks for no sign-in.
        public ProfileState Import(string path, string name)
        {
            var before = State.Page;
            Actions.OpenFile(path);
            Until(() => State.Page is ReviewState && State.Page != before || State.Page is AddState { HasError: true }, $"the review of {name}");
            var review = State.Page as ReviewState ?? throw new CheckFailed($"{name} was refused: {((AddState)State.Page).ErrorText}");
            review.Name = name;
            review.Add.Execute(null);
            return State.Page as ProfileState ?? throw new CheckFailed($"{name} was not added: {review.NextStep}");
        }

        /// The service refuses it because of the other one. The app did not know that before.
        public string IsRefused(ProfileState profile, ProfileState other)
        {
            var before = Connects;
            State.Connect(profile);
            That(!State.HasDialog, $"{profile.Name}: it asks, so it did know");
            Until(() => profile.IsUp || profile.HasFailure, $"the refusal of {profile.Name}", 60);
            That(profile.HasFailure && Failed(profile).Kind == FailureKind.Conflict, $"{profile.Name} was not refused for {other.Name}: {profile.LongStatus} {profile.Failure?.Message}");
            var said = profile.Failure!.Message;
            That(said.Contains(other.Name) && !said.Contains(other.Id), $"the refusal does not name {other.Name}: {said}");
            Same((before + 1, true), (Connects, other.IsUp), $"connects of {profile.Name}, and whether {other.Name} is still up");
            return said;
        }

        /// By now it does, and asks the service for nothing.
        public OverlapQuestion IsKnown(ProfileState profile, ProfileState other)
        {
            var before = Connects;
            State.Connect(profile);
            var question = State.Dialog as OverlapQuestion ?? throw new CheckFailed($"{profile.Name} beside {other.Name}: it does not ask");
            That(!question.CanBoth && question.Text.Contains(other.Name), $"{profile.Name} beside {other.Name}: {question.Text}");
            var end = DateTime.UtcNow.AddSeconds(3);
            Until(() => DateTime.UtcNow > end, "nothing");
            Same((before, false, true), (Connects, profile.IsActive, other.IsUp), $"connects while the question about {profile.Name} is open, whether that is active, and whether {other.Name} is up");
            return question;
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
            That(Directory.Exists(DiskFiles.DefaultRoot) == expected is "reconnected" or "several" or "conflicts" or "full" or "moved", "this user has the app already, or not yet");
            var core = new Library(new(library));
            detail = expected switch
            {
                "connected" => Connects(core, profile, password),
                "reconnected" => Reconnects(core),
                "several" => Several(core, profile),
                "conflicts" => Conflicts(core, profile),
                "full" => AllTraffic(core),
                "moved" => Moves(core),
                "stored" => Stores(core, profile, password),
                _ => Refused(core, profile, password, Enum.Parse<ServiceState>(expected))
            };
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

    /// The profiles for the installed `passtunnel` (Tests/windows/installer-proof-command.ps1). Connects nothing.
    private static string Stores(Library library, string folder, string password)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var work = app.Import(Path.Combine(folder, "app.ovpn"), password, NewSecret());
        work.Edit.Execute(null);
        var edit = (EditState)app.State.Dialog!;
        edit.Reconnects = true;
        edit.Save.Execute(null);
        That(work.Reconnects, $"not saved: {edit.Problem}");
        app.Import(Path.Combine(folder, "second.ovpn"), "Second");
        app.Import(Path.Combine(folder, "slow.ovpn"), "Slow");
        app.Actions.OpenFile(Path.Combine(folder, "app.ovpn"));
        app.Until(() => app.State.Page is ReviewState, "the review of the last one");
        var review = (ReviewState)app.State.Page;
        (review.Name, review.UserName, review.AsksPassword) = ("Asks", "alice", true);
        review.Add.Execute(null);
        That(app.State.Page is ProfileState { AsksPassword: true, AsksCode: false, HasCode: false }, $"not added: {review.NextStep}");
        return string.Join(' ', app.State.Profiles.Select(profile => profile.Id).Order());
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
        var status = StatusOf(library)[work.Id];
        That((string?)status["state"] == "disconnected" && (string?)status["reconnect"]?["phase"] == "waiting" && (int?)status["reconnect"]?["attempt"] == 1, $"the command says: {status}");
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

    /// What `passtunnel status --json` prints, by the id of the profile.
    private static Dictionary<string, JsonNode> StatusOf(Library library)
    {
        var output = new StringWriter();
        // On a thread of its own, because the command is a program without the loop that this one stops for it.
        var exit = Task.Run(() => CommandLine.Run(
            ["status", "--json"], () => new ProfileStore(new DiskFiles(DiskFiles.DefaultRoot), new Dpapi(), library), new PipeService(ServiceManager.IsInstalled),
            TimeProvider.System, output, output, () => ReconnectRecord.Load(new DiskFiles(DiskFiles.DefaultRoot)))).GetAwaiter().GetResult();
        That(exit == 0, $"the command ends with {exit}: {output}");
        return JsonNode.Parse(output.ToString())!.AsArray().ToDictionary(profile => (string)profile!["id"]!, profile => profile!);
    }

    /// Two connections at once: with the profile that `Reconnects` has left, which connects again by itself, and one from `folder`.
    private static string Several(Library library, string folder)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var (work, lab) = (app.Named("Work"), app.Import(Path.Combine(folder, "valid.ovpn"), "Lab"));
        That(work.Reconnects, "it was not saved that Work reconnects");
        void BothWork(string when)
        {
            That(work.IsUp && lab.IsUp, $"{when}: Work: {work.LongStatus} {work.Failure?.Message}, Lab: {lab.LongStatus} {lab.Failure?.Message}");
            Same(("10.86.0.2", "10.77.0.2"), (work.Address, lab.Address), $"addresses {when}");
            Uses();
            Reaches("10.77.0.1", "10.77.0.2");
        }

        // At the same moment.
        app.State.Connect(work);
        app.State.Connect(lab);
        // A code that was sent has to run out first.
        app.Until(() => (work.IsUp || work.HasFailure) && (lab.IsUp || lab.HasFailure), "both connections", 130);
        BothWork("at first");
        var status = StatusOf(library);
        foreach (var profile in new[] { work, lab })
            Same(("connected", profile.Address), ((string?)status[profile.Id]["state"], (string?)status[profile.Id]["ip"]), $"what the command says of {profile.Name}");

        var since = work.Up!.Since;
        app.Disconnect(lab);
        Uses();
        var end = DateTime.UtcNow.AddSeconds(5);
        app.Until(() => DateTime.UtcNow > end, "nothing more");
        Same((true, since), (work.IsUp, work.Up?.Since), "whether Work is still up, and since when, after the end of Lab");
        status = StatusOf(library);
        Same(("connected", "disconnected"), ((string?)status[work.Id]["state"], (string?)status[lab.Id]["state"]), "what the command says after the end of Lab");

        app.Connect(lab);
        since = lab.Up!.Since;
        Console.WriteLine("please stop the server");
        app.Until(() => !work.IsUp, "the end of Work by the silent server", 90);
        That(work.Reconnect != null, $"Work does not reconnect: {work.LongStatus} {work.Failure?.Message}");
        Reaches("10.77.0.1", "10.77.0.2");
        app.Until(() => work.Reconnect is { Try: 2 } || work.HasFailure, "a try without an answer", 120);
        That(!work.HasFailure && lab.IsUp, $"Work: {work.LongStatus} {work.Failure?.Message}, Lab: {lab.LongStatus}");
        Reaches("10.77.0.1", "10.77.0.2");
        Console.WriteLine("please continue the server");
        app.Until(() => work.IsUp || work.HasFailure, "Work by itself", 200);
        BothWork("after the silent server");
        Same(since, lab.Up!.Since, "since when Lab is up, after Work was lost and came back");

        app = new App(library);
        (work, lab) = (app.Named("Work"), app.Named("Lab"));
        app.Until(() => work.IsUp && lab.IsUp, "both connections after a new start of the app");
        BothWork("after a new start of the app");
        Same((since, 0), (lab.Up!.Since, app.Connects), "since when Lab is up, and connects of the new app");
        app.Actions.Quit();
        var question = app.State.Dialog as QuitQuestion ?? throw new CheckFailed("it ends without a question");
        That(question.Text.Contains("Work") && question.Text.Contains("Lab"), $"the question does not name both: {question.Text}");
        question.Quit.Execute(null);
        app.Until(() => app.HasExited, "the end of the app");
        status = StatusOf(library);
        Same("disconnected disconnected", $"{status[work.Id]["state"]} {status[lab.Id]["state"]}", "what the command says after quitting");
        return "two at the same moment, one disconnects, one loses its server and comes back by itself, each time the other goes on; the command says both, a new app finds both, and quitting ends both";
    }

    /// Two whose addresses are in one network. With the profiles that `Several` has left.
    private static string Conflicts(Library library, string folder)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var (lab, inside) = (app.Named("Lab"), app.Import(Path.Combine(folder, "overlap.ovpn"), "Inside"));
        // For `AllTraffic`, which has little time.
        app.Import(Path.Combine(folder, "full.ovpn"), "Everything");
        app.Import(Path.Combine(folder, "second-full.ovpn"), "Everything too");
        app.Connect(lab);
        var said = app.IsRefused(inside, lab);
        Reaches("10.77.0.1", "10.77.0.2");
        app.Disconnect(lab);
        app.Connect(inside);
        var question = app.IsKnown(lab, inside);
        var asked = question.Text;
        question.Switch.Execute(null);
        app.Until(() => lab.IsUp || lab.HasFailure, "the other one instead", 60);
        That(lab.IsUp && !inside.IsActive, $"it did not switch: Lab: {lab.LongStatus} {lab.Failure?.Message}, Inside: {inside.LongStatus}");
        Reaches("10.77.0.1", "10.77.0.2");
        app.Disconnect(lab);
        return $"by the service: {said} By the app: {asked}";
    }

    /// Two that want all traffic. The runner is cut off meanwhile, so this only does what it has to. With the profiles that `Conflicts` has left.
    private static string AllTraffic(Library library)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var (one, two) = (app.Named("Everything"), app.Named("Everything too"));
        app.Connect(one);
        var said = app.IsRefused(two, one);
        app.Disconnect(one);
        app.Connect(two);
        var question = app.IsKnown(one, two);
        question.Close.Execute(null);
        app.Disconnect(two);
        return $"by the service: {said} By the app: {question.Text}";
    }

    /// While it waits for the next try, the network is another one. With the profile that `Reconnects` has left.
    private static string Moves(Library library)
    {
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var work = app.Named("Work");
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
    private static void Uses(bool isByName = true) =>
        Reaches(!isByName ? "10.99.0.1" : $"n{RandomNumberGenerator.GetInt32(1_000_000, 10_000_000)}.corp.example", "10.86.0.2", "10.99.0.1");

    /// <param name="source">Whom the server sees.</param>
    /// <param name="address">What the name stands for, if it is one.</param>
    private static void Reaches(string name, string source, string? address = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
        for (var end = DateTime.UtcNow.AddSeconds(30); ;)
        {
            try
            {
                Same(address ?? name, string.Join(' ', Dns.GetHostAddresses(name).Select(found => found.ToString())), "address of a name behind the server");
                var page = client.GetStringAsync($"http://{name}:18080/").GetAwaiter().GetResult();
                That(page.TrimEnd().EndsWith($";source={source}"), "the page was not asked for through the tunnel");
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
