using System.Diagnostics;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Cisco AnyConnect with everything real: the app's code, passtunnel-connect.exe, the service and ocserv. The servers are in Tests/windows/wsl-server.sh.
internal static partial class WholeWay
{
    private const string PageBehind = "10.73.0.80";

    /// Of nobody: only the test server knows it.
    private const string CodeSecretOfServer = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    /// <param name="place">With spaces between: the address of the servers, their key as `pin-sha256:…`, and the folder with the profiles of OpenVPN.</param>
    private static string AnyConnect(Library library, string place, string password)
    {
        var parts = place.Split(' ', 3);
        var (address, pin, folder) = (parts[0], parts[1], parts[2]);
        var app = new App(library);
        app.Until(() => app.State.Settings.Service == ServiceState.Ready, "the service");
        var said = new List<string>();

        ProfileState Add(string name, int port, string key, string? secret = null, bool reconnects = false)
        {
            app.State.StartAdd();
            ((AddState)app.State.Page).NewAnyConnect.Execute(null);
            var form = (AnyConnectState)app.State.Dialog!;
            (form.Name, form.Server, form.UserName, form.Password, form.Pin) = (name, $"https://{address}:{port}", "alice", password, key);
            if (secret != null) form.Secret.Text = secret;
            form.Reconnects = reconnects;
            form.Save.Execute(null);
            app.Until(() => !app.State.HasDialog || form.Problem != null, $"the profile {name}");
            That(form.Problem == null, $"{name} was not added: {form.Problem}");
            return app.Named(name);
        }
        Failure Fails(ProfileState profile, FailureKind kind)
        {
            var before = app.Connects;
            app.State.Connect(profile);
            app.Until(() => profile.IsUp || profile.HasFailure, $"the end of {profile.Name}", 120);
            That(profile.HasFailure && Failed(profile).Kind == kind, $"{profile.Name} is not {kind}: {profile.LongStatus} {profile.Failure?.Message}");
            Same(before, app.Connects, "connects of the service without a session");
            return Failed(profile);
        }
        void Behind(ProfileState profile)
        {
            That(profile.IsUp, $"{profile.Name}: {profile.LongStatus} {profile.Failure?.Message}");
            Reaches(PageBehind, profile.Address!);
        }

        // A server that nobody has trusted yet. Its certificate is of a CA of its own.
        var office = Add("Office", 4431, "");
        var failure = Fails(office, FailureKind.NotTrusted);
        Same((pin, false), (failure.Pin, failure.SignInSent), "the key that is offered, and whether anything was sent");
        var status = StatusOf(library)[office.Id];
        Same(("anyconnect", "configuration", pin), ((string?)status["type"], (string?)status["failure"]?["kind"], (string?)status["failure"]?["server_cert"]), $"what the command says of it: {status}");
        office.Failure!.Facts[^1].Open!.Execute(null);
        ((TrustQuestion)app.State.Dialog!).Trust.Execute(null);
        app.Until(() => !app.State.HasDialog, "the key in the profile");
        app.Connect(office);
        Behind(office);
        That(office.Routes.Contains("10.73.0.0/16") && office.Dns!.StartsWith("10.73.0.53"), $"routes {string.Join(' ', office.Routes)}, DNS {office.Dns}");
        status = StatusOf(library)[office.Id];
        Same(("connected", office.Address), ((string?)status["state"], (string?)status["ip"]), "what the command says of the connection");
        var secrets = app.Cookies.ToList();
        // What an update goes by, for everybody on the PC.
        var installer = new UpdateInstaller();
        That(installer.HasConnection, "an update would think that nobody is connected");
        said.Add("trusted after a question, and connected");

        // A new app finds it.
        app = new App(library);
        office = app.Named("Office");
        app.Until(() => office.IsUp, "the connection that is there");
        Behind(office);
        said.Add("found again");

        // Beside OpenVPN, and it stays when that ends.
        var lab = app.Import(Path.Combine(folder, "valid.ovpn"), "Lab");
        app.Connect(lab);
        Behind(office);
        Reaches("10.77.0.1", "10.77.0.2");
        app.Disconnect(lab);
        Behind(office);
        said.Add("beside OpenVPN");

        // Another one of the same kind.
        var codes = Add("Codes", 4436, pin, CodeSecretOfServer, reconnects: true);
        app.State.Connect(codes);
        var only = app.State.Dialog as OverlapQuestion ?? throw new CheckFailed("a second one is not asked about");
        That(!only.CanBoth && office.IsUp, "both seem possible");
        only.Switch.Execute(null);
        app.Until(() => codes.IsUp || codes.HasFailure, "the one with a code", 130);
        Behind(codes);
        That(!office.IsActive && codes.Activity.Any(entry => entry.Text == Texts.ActivityAsked), "the server did not ask for the code, or the first one is still there");
        said.Add("switched to one whose server asks for a code");

        // The program of the tunnel is gone. The next sign-in needs the next code.
        Console.WriteLine("please kill passtunnel-connect");
        app.Until(() => !codes.IsUp, "the end of the program", 30);
        That(codes.Reconnect != null, $"it does not reconnect: {codes.LongStatus} {codes.Failure?.Message}");
        app.Until(() => codes.IsUp || codes.HasFailure, "the connection by itself", 200);
        Behind(codes);
        app.Disconnect(codes);
        said.Add("made again by itself with the next code");

        var groups = Add("Groups", 4437, pin);
        Same("Engineering Operations", string.Join(' ', (Fails(groups, FailureKind.GroupNeeded).Groups?.Names ?? []).Order()), "the groups");
        app.Until(() => app.State.Dialog is GroupQuestion, "the question about the groups");
        var question = (GroupQuestion)app.State.Dialog!;
        question.Chosen = "Engineering";
        question.Connect.Execute(null);
        app.Until(() => groups.IsUp || groups.HasFailure, "the one with a group", 60);
        Behind(groups);
        app.Disconnect(groups);
        said.Add("a group chosen");

        groups.Edit.Execute(null);
        var edit = (AnyConnectState)app.State.Dialog!;
        edit.Pin = "pin-sha256:" + Convert.ToBase64String(new byte[32]);
        edit.Save.Execute(null);
        app.Until(() => !app.State.HasDialog, "the other key in the profile");
        failure = Fails(groups, FailureKind.NotTrusted);
        Same((true, pin, false), (failure.IsKeyChange, failure.Pin, failure.SignInSent), "another key than the trusted one");
        office.Edit.Execute(null);
        edit = (AnyConnectState)app.State.Dialog!;
        edit.Password = "wrong " + password;
        edit.Save.Execute(null);
        app.Until(() => !app.State.HasDialog, "the other password in the profile");
        That(Fails(office, FailureKind.SignInRejected).SignInSent, "a wrong password counts as not sent");
        That(!installer.HasConnection, "an update would think that somebody is connected");
        said.Add("a changed key and a wrong password refused");

        // The user types the code, and first does not.
        codes.Edit.Execute(null);
        edit = (AnyConnectState)app.State.Dialog!;
        edit.AsksCode = true;
        edit.Save.Execute(null);
        app.Until(() => !app.State.HasDialog, "a profile that asks for the code");
        CodeQuestion Asked()
        {
            app.State.Connect(codes);
            app.Until(() => app.State.Dialog is CodeQuestion || codes.HasFailure, "the server's question", 60);
            return app.State.Dialog as CodeQuestion ?? throw new CheckFailed($"no question: {codes.Failure?.Message}");
        }
        var connects = app.Connects;
        Asked().Close.Execute(null);
        app.Until(() => codes.Connection is Connection.None && Process.GetProcessesByName("passtunnel-connect").Length == 0, "the end of the sign-in and of its program", 10);
        Same(connects, app.Connects, "connects of the service after giving up");
        var typed = Asked();
        typed.Code = "000000";
        typed.Send.Execute(null);
        app.Until(() => codes.IsUp || codes.HasFailure, "the answer to a wrong code", 60);
        That(codes.HasFailure && Failed(codes) is { Kind: FailureKind.SignInRejected, SignInSent: true }, $"a wrong code: {codes.LongStatus} {codes.Failure?.Message}");
        said.Add("a question closed and a wrong code refused");

        // Nobody is connected.
        app.Actions.Quit();
        (app.State.Dialog as QuitQuestion)?.Quit.Execute(null);
        app.Until(() => app.HasExited, "the end of the app");
        secrets.AddRange([.. app.Cookies, password, CodeSecretOfServer]);
        That(secrets.Count >= 6, $"{secrets.Count} secrets to look for");
        var texts = new[] { office, codes, groups }.SelectMany(profile => profile.Activity.Select(entry => (Of: "the activity", entry.Text)))
            .Concat(Directory.GetFiles(DiskFiles.DefaultRoot, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != "running")
                .Select(file => (Of: Path.GetFileName(file), Text: File.ReadAllText(file, Encoding.Latin1)))).ToList();
        foreach (var (of, text) in texts) That(!secrets.Any(text.Contains), $"a secret is in {of}");
        return string.Join(", ", said) + $", and no secret in {texts.Count} texts";
    }
}
