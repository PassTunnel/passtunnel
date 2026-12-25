using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Cisco AnyConnect: the app signs in with its own program (docs/WINDOWS_CONNECT_PROGRAM.md), and gives the service the session.
internal static class AnyConnectChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("anyconnect: a new profile has what the Mac's has", Adds),
        ("anyconnect: what is wrong in the form is said, and nothing is saved", Wrong),
        ("anyconnect: an edit changes what was changed, and nothing else", Edits),
        ("anyconnect: what a Mac has and Windows does not stays in the profile", KeepsMac),
        ("anyconnect: a profile that is shared can be added again", Shares),
        ("anyconnect: a file from a Mac is added with what it says", FromMac),
        ("anyconnect: other files are refused with what to do", OtherFiles),
        ("anyconnect: the program and the service are told what the pages say", Tells),
        ("anyconnect: the code is made when the server asks", CodeAtQuestion),
        ("anyconnect: a code that runs out while the server waits is not sent", FreshAtQuestion),
        ("anyconnect: with the password the code goes at once", CodeTogether),
        ("anyconnect: a typed code is asked for when the server does", TypedCode),
        ("anyconnect: the question waits for a form that is open", QuestionWaits),
        ("anyconnect: whoever closes the question ends the sign-in", QuestionClosed),
        ("anyconnect: the question goes when the sign-in is over", QuestionGone),
        ("anyconnect: a typed password is asked for before", TypedPassword),
        ("anyconnect: a question without a code to answer it is explained", CodeWanted),
        ("anyconnect: a code counts as spent unless the program says no", Spent),
        ("anyconnect: what the server says is shown as its words", Words),
        ("anyconnect: every end is explained", Ends),
        ("anyconnect: a server is trusted only after the user says so", Trust),
        ("anyconnect: a changed key is said, and never trusted by itself", KeyChange),
        ("anyconnect: a yes for another server is no yes", TrustStale),
        ("anyconnect: a revoked certificate cannot be trusted", Revoked),
        ("anyconnect: the groups of the server can be chosen", Groups),
        ("anyconnect: a second one is not possible, and that is said before the sign-in", OnlyOne),
        ("anyconnect: also when the other one waits or signs in", OnlyOneWaiting),
        ("anyconnect: the service's no to a second one is explained", OnlyOneRace),
        ("anyconnect: beside OpenVPN, with a question about what both take", Beside),
        ("anyconnect: without the service nobody signs in", NoService),
        ("anyconnect: a session that was not used is given again, without a new sign-in", HandsOverAgain),
        ("anyconnect: a session that was used is not", HandsOverOnce),
        ("anyconnect: a disconnect ends the sign-in at any moment", Cancels),
        ("anyconnect: a program that hangs, breaks or is another one is not waited for", BadProgram),
        ("anyconnect: the program gets no variables of the user", Environment),
        ("anyconnect: a lost connection signs in again with a new code", Reconnects),
        ("anyconnect: not after a refusal, or when the server has ended it", ReconnectsNot),
        ("anyconnect: not by itself while the user has to be asked", ReconnectsNotAsking),
        ("anyconnect: the first try that sends something is the last one by itself", ReconnectsOnce),
        ("anyconnect: while the service tries again it says so", Broken),
        ("anyconnect: excluded networks and the end of the session are shown", Shown),
        ("anyconnect: the command line knows of the sign-in", InCommand),
        ("anyconnect: password, code and cookie are nowhere, and wiped", LeavesNothing),
        ("anyconnect: also when the server repeats them", Echoes),
        ("anyconnect: deleting and quitting end the sign-in", DeletesAndQuits),
        ("anyconnect: after a restart of the app the connection is found", Found),
        ("anyconnect: OpenVPN never starts the program", OpenVpnAsBefore)
    ];

    private const string Url = "https://vpn.example.com:8443/engineering", Typed = "typed Tr0ub4dor", OwnCode = "731264";

    // MARK: helpers

    private static AnyConnectState New(World world)
    {
        world.App.StartAdd();
        ((AddState)world.App.Page).NewAnyConnect.Execute(null);
        return Form(world);
    }

    private static AnyConnectState Form(World world) => world.App.Dialog as AnyConnectState ?? throw new CheckFailed($"no form, but {world.App.Dialog} {(world.App.Page as AddState)?.ErrorText}");

    private static AnyConnectState Edit(World world, ProfileState profile)
    {
        profile.Edit.Execute(null);
        return Form(world);
    }

    private static void Save(World world, AnyConnectState form)
    {
        form.Save.Execute(null);
        world.Loop.Settle();
        That(!world.App.HasDialog, $"not saved: {form.Problem ?? form.NextStep}");
    }

    private static ProfileState Add(World world, Action<AnyConnectState>? change = null, string name = "Office", string? secret = Secret, string url = Url)
    {
        var form = New(world);
        (form.Name, form.Server, form.UserName, form.Password) = (name, url, "alice", Password);
        if (secret != null) form.Secret.Text = secret;
        change?.Invoke(form);
        Save(world, form);
        return world.Find(name);
    }

    private static (World, ProfileState) Ready(Action<AnyConnectState>? change = null, string? secret = Secret)
    {
        var world = new World();
        // As a service that has just started.
        world.Service.Status = new("disconnected");
        var office = Add(world, change, secret: secret);
        if (secret != null && office.SendsCodeSeparately) world.SignIns.Asks();
        return (world, office);
    }

    private static JsonObject Data(World world, string id = "office") => (JsonObject)JsonNode.Parse(world.Files.Contents[$"profiles/{id}.json"])!["profile"]!;

    private static void Put(World world, string key, JsonNode? value, string id = "office")
    {
        var file = JsonNode.Parse(world.Files.Contents[$"profiles/{id}.json"])!;
        file["profile"]![key] = value;
        world.Files.Contents[$"profiles/{id}.json"] = Encoding.UTF8.GetBytes(file.ToJsonString());
        world.Restart();
    }

    private static T Dialog<T>(World world) where T : DialogState => world.App.Dialog as T ?? throw new CheckFailed($"no {typeof(T).Name}, but {world.App.Dialog}");

    private static void Refuse(World world, string why, bool password = false, bool code = false, object? more = null) => world.SignIns.Ends(why, password, code, more);

    private static void Drop(World world, ProfileState profile, string reason = Reasons.ServerLost, ServerEnd? server = null)
    {
        var end = world.Service.End(profile.Id, reason);
        if (server != null) world.Service.Status = new("disconnected", LastEnd: end with { Server = server }) { Reason = reason, Server = server };
        for (var i = 0; i < 9 && profile.IsUp; i++) world.Pass(0.25);
        That(!profile.IsUp, "the drop was not noticed");
    }

    private static string Everything(World world, ProfileState profile)
    {
        world.Actions.CopyDetails(profile);
        return string.Join('\n', [
            .. profile.Activity.Select(entry => entry.Text), .. world.Desktop.Notices.Select(notice => $"{notice}"), .. profile.ServerWords.Select(words => words.Text), world.Clipboard.Text ?? "",
            profile.Spoken, profile.ReceivesSpoken, $"{profile.Connection}", profile.LongStatus, profile.Failure?.Message ?? "", .. profile.Failure?.Facts.Select(fact => $"{fact.Title} {fact.Detail}") ?? []
        ]);
    }

    // MARK: the profile

    private static void Adds()
    {
        var world = new World();
        var form = New(world);
        That(!form.CanSave && form.NextStep == Texts.AddNameToFinish && form.SendsCodeSeparately, "an empty form");
        form.Name = "Office";
        Same(Texts.AddServerToFinish, form.NextStep, "after the name");
        form.Server = Url;
        Same(Texts.AddUserToFinish, form.NextStep, "after the server");
        form.UserName = "alice";
        Same(Texts.AddPasswordToFinish, form.NextStep, "after the user name");
        form.Password = Password;
        That(form.CanSave && !form.HasFormat, "a code is optional");
        form.Secret.Text = Secret;
        That(form.HasFormat, "nobody can say how the code goes");
        (form.Group, form.Pin, form.TlsOnly) = ("Staff", FakeSignIn.Pin, true);
        Save(world, form);
        var office = world.Find("Office");
        That(office is { IsAnyConnect: true, IsVpn: true, SignsIn: true, HasCode: true, HasPassword: true, SendsCodeSeparately: true, Server: "vpn.example.com:8443" }, "the page");
        Same("vpn.example.com:8443 · Cisco AnyConnect", office.Subtitle, "the line under the name");
        var data = Data(world);
        Same(("anyconnect", "vpn.example.com", 8443, "engineering", "Staff", FakeSignIn.Pin, true), ((string?)data["type"], (string?)data["host"], (int)data["port"]!, (string?)data["usergroup"], (string?)data["authgroup"], (string?)data["server_cert"], (bool)data["tls_only"]!), "the server");
        Same(("alice", "keychain", "totp", "separate"), ((string?)data["username"], (string?)data["password_mode"], (string?)data["otp_mode"], (string?)data["otp_delivery"]), "the sign-in");
        ProfileChecks.NotOnDisk(world, Password, Secret);
        world.Restart();
        That(!world.App.HasDamaged && world.Find("Office") is { IsAnyConnect: true, HasCode: true }, "after a restart");
        Same(Code(Start)[..3], world.Find("Office").Code!.Current[..3], "the code on the page");
    }

    private static void Wrong()
    {
        var world = new World();
        var form = New(world);
        (form.Name, form.UserName, form.Password) = ("Office", "alice", Password);
        foreach (var (url, problem) in new[]
        {
            ("http://vpn.example.com", Texts.ServerScheme), ("https://alice@vpn.example.com", Texts.ServerUser), ("https://vpn.example.com/?a=b", Texts.ServerQuery),
            ("https://vpn.example.com/a%20b", Texts.ServerPercent), ("https://vpn.example.com:99999", Texts.ServerPort), ("https://", Texts.ServerHost), ("https://vpn.example.com/a b", null)
        })
        {
            form.Server = url;
            form.Save.Execute(null);
            That(world.App.Dialog == form && form.Problem is { } said && (problem == null || said == problem), $"{url}: {form.Problem}");
        }
        form.Server = Url;
        That(form.Problem == null, "what was wrong with another address is still there");
        foreach (var (set, problem) in new (Action, string)[]
        {
            (() => form.Group = "=Staff", Texts.GroupWrong), (() => (form.Group, form.Pin) = ("", "sha1:0123"), Texts.PinWrong), (() => (form.Pin, form.UserName) = ("", "=alice"), Texts.UserNameWrong)
        })
        {
            set();
            form.Save.Execute(null);
            Same(problem, form.Problem, "what is said");
        }
        That(world.App.Profiles.Count == 0 && !world.Files.Contents.Keys.Any(name => name.StartsWith("profiles")), "something was saved");
        form.UserName = "alice";
        Save(world, form);
    }

    private static void Edits()
    {
        var (world, office) = Ready();
        var before = Data(world);
        var form = Edit(world, office);
        Same((Url, "", "", false, "alice", "", 0), (form.Server, form.Group, form.Pin, form.TlsOnly, form.UserName, form.Password, form.FormatIndex), "the form");
        // Only another way to write the same.
        form.Server = "VPN.example.com:8443/engineering";
        Save(world, form);
        That(JsonNode.DeepEquals(before, Data(world)), $"it changed: {before} {Data(world)}");
        form = Edit(world, office);
        (form.Server, form.Group, form.FormatIndex, form.UserName) = ("vpn2.example.com", "Staff", 1 + (int)CodeFormat.Prepend, "alice.smith");
        Save(world, form);
        var data = Data(world);
        Same(("vpn2.example.com", 443, "", "Staff", "combined", "alice.smith"), ((string?)data["host"], (int)data["port"]!, (string?)data["usergroup"] ?? "", (string?)data["authgroup"], (string?)data["otp_delivery"], (string?)data["username"]), "after the change");
        Same(("vpn2.example.com:443", false), (office.Server, office.SendsCodeSeparately), "the page");
        world.SignIns.Reset();
        world.Connect(office);
        Same(Code(Start) + Password, world.SignIns.Last["password"], "the code in front");
        world.Disconnect(office);
        // The user can type the server while connected, and the connection stays.
        form = Edit(world, office);
        form.AsksPassword = true;
        Save(world, form);
        That(office is { AsksPassword: true, HasPassword: false } && JsonNode.Parse(world.Files.Contents["profiles/office.json"])!["password"] == null, "the password is still saved");
    }

    private static void KeepsMac()
    {
        var (world, _) = Ready();
        Put(world, "client_identity", "A1B2C3D4-0000-4000-8000-000000000001");
        Put(world, "set_dns", false);
        Put(world, "set_routes", false);
        Put(world, "from_a_newer_mac", 7);
        var office = world.Find("Office");
        That(!world.App.HasDamaged, "it counts as damaged");
        var form = Edit(world, office);
        Same(string.Join('|', Texts.NoteClientCertificate, Texts.NoteOwnDns, Texts.NoteOwnRoutes), string.Join('|', form.Notes), "what the form says of it");
        (form.Group, form.UserName) = ("Staff", "alice.smith");
        Save(world, form);
        var data = Data(world);
        Same(("A1B2C3D4-0000-4000-8000-000000000001", false, false, 7, "Staff"), ((string?)data["client_identity"], (bool)data["set_dns"]!, (bool)data["set_routes"]!, (int)data["from_a_newer_mac"]!, (string?)data["authgroup"]), "what is in the file");
        // The server says it wants one, if it does.
        world.SignIns.Reset();
        world.Connect(office);
        That(office.IsUp, "it does not even try");
    }

    private static string SharedFile(World world, ProfileState profile)
    {
        var path = Path.Combine(Folder, $"{Guid.NewGuid():N}.passtunnel");
        world.Actions.Share(profile, path);
        world.Loop.Until(() => profile.HasShared, "the shared file");
        Same(string.Format(Texts.Shared, Path.GetFileName(path)), profile.Shared, "what is said");
        return path;
    }

    private static void Open(World world, string path)
    {
        world.Actions.OpenFile(path);
        world.Loop.Until(() => world.App.Dialog is AnyConnectState || world.App.Page is AddState { HasError: true }, "the shared profile");
    }

    private static void Shares()
    {
        var (world, office) = Ready(form => (form.Group, form.Pin, form.TlsOnly, form.Reconnects) = ("Staff", FakeSignIn.Pin, true, true));
        Put(world, "client_identity", "A1B2C3D4-0000-4000-8000-000000000001");
        office = world.Find("Office");
        var path = SharedFile(world, office);
        var text = File.ReadAllText(path);
        foreach (var secret in new[] { Password, Secret, "alice", "A1B2C3D4-0000-4000-8000-000000000001" }) That(!text.Contains(secret), $"in the file: {text}");
        That(!text.Contains("client_identity"), "the client certificate of a Mac is in the file");
        var other = new World();
        Open(other, path);
        var form = Form(other);
        Same(("Office", Url, "Staff", FakeSignIn.Pin, true, true, 0), (form.Name, form.Server, form.Group, form.Pin, form.TlsOnly, form.Reconnects, form.FormatIndex), "the form");
        That(form is { IsShared: true, UserName: "", Password: "", CanSave: false } && form.From!.Contains(Path.GetFileName(path)), "what is missing");
        (form.UserName, form.Password) = ("bob", Password);
        Same(Texts.AddSecretToFinish, form.NextStep, "the secret that the profile needs");
        form.Secret.Text = Secret;
        Save(other, form);
        var (mine, theirs) = (Data(world), Data(other));
        foreach (var key in new[] { "username", "client_identity" }) { mine.Remove(key); theirs.Remove(key); }
        That(JsonNode.DeepEquals(mine, theirs), $"it is another profile: {mine} {theirs}");
        // What cannot be written is said, and the profile stays as it is.
        SynchronizationContext.SetSynchronizationContext(world.Loop);
        office.Shared = null;
        world.Actions.Share(office, Path.Combine(Folder, "no such folder", "a.passtunnel"));
        world.Loop.Until(() => office.HasShared, "the answer");
        Same(Texts.ShareFailed, office.Shared, "what is said");
        world.SignIns.Reset();
        world.Connect(office);
        That(!office.HasShared, "it is still said after something else has happened");
    }

    private static void FromMac()
    {
        var world = new World();
        var path = SharedFile(world, Add(world));
        var file = JsonNode.Parse(File.ReadAllText(path))!;
        var profile = file["profile"]!;
        (profile["set_dns"], profile["set_routes"], profile["badge"], profile["otp_mode"], profile["password_mode"]) = (false, false, "OF", "ask", "ask");
        var other = new World();
        Open(other, Write("mac.passtunnel", file.ToJsonString()));
        var form = Form(other);
        That(form is { AsksPassword: true, AsksCode: true } && form.Notes.Count == 2, $"what the form says: {form.AsksPassword} {form.AsksCode} {form.Notes.Count}");
        form.UserName = "bob";
        Save(other, form);
        var data = Data(other);
        Same((false, false, "OF", "ask", "ask"), ((bool)data["set_dns"]!, (bool)data["set_routes"]!, (string?)data["badge"], (string?)data["otp_mode"], (string?)data["password_mode"]), "what is kept");
    }

    private static void OtherFiles()
    {
        var world = new World();
        var path = SharedFile(world, Add(world));
        world.App.Remove(world.Find("Office"));
        foreach (var (change, refusal) in new (Func<string, string>, string)[]
        {
            (text => text[..^20], Texts.CannotAddShare), (_ => "not JSON at all", Texts.CannotAddShare), (_ => "{}", Texts.CannotAddShare),
            (text => text.Replace("\"anyconnect\"", "\"globalprotect\""), Texts.CannotAddShareType), (text => text.Replace("\"anyconnect\"", "\"something_new\""), Texts.CannotAddShareType)
        })
        {
            world.App.StartAdd();
            Open(world, Write("other.passtunnel", change(File.ReadAllText(path))));
            That(world.App.Dialog == null, "it is taken");
            Same(refusal, ((AddState)world.App.Page).ErrorText?.Split('\n')[^1], "what is said");
        }
        world.App.StartAdd();
        Open(world, Path.Combine(Folder, "not there.passtunnel"));
        That(((AddState)world.App.Page).HasError && world.App.Dialog == null, "one that is not there");
    }

    // MARK: the sign-in

    private static void Tells()
    {
        var (world, office) = Ready(form => (form.Group, form.Pin, form.TlsOnly) = ("Staff", FakeSignIn.Pin, true), secret: null);
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        var program = world.SignIns.Last;
        Same(null, program.Wrong, "what the program says is wrong");
        Same("anyconnect vpn.example.com 8443 engineering Staff alice " + FakeSignIn.Pin, string.Join(' ', new[] { "protocol", "host", "port", "user_group", "group", "username", "pin" }.Select(name => program[name])), "the lines");
        Same(Password, program["password"], "the password");
        var asked = world.Service.Connects.Single();
        Same((FakeSignIn.Cookie, null, null, null), (asked.Cookie, asked.Config, asked.UserName, asked.Secret), "what the service gets");
        Same(("office", "vpn.example.com", 8443, "203.0.113.7", FakeSignIn.Pin, false), (asked.Original.ProfileId, asked.Original.AnyConnect!.Host, asked.Original.AnyConnect.Port, asked.Original.AnyConnect.Address, asked.Original.AnyConnect.Pin, asked.Original.AnyConnect.Udp), "the session");
        That(program is { IsDisposed: true, WasKilled: false }, "the program is not let go");
        // What is empty is left out.
        var (bare, plain) = (new World(), "https://vpn.example.com");
        bare.Connect(Add(bare, secret: null, url: plain));
        Same("host password port protocol username", string.Join(' ', bare.SignIns.Last.Lines.Keys.Order()), "the lines of a plain one");
        Same(null, bare.Service.Connects.Single().Original.AnyConnect!.Udp, "UDP is not forbidden");
    }

    private static void CodeAtQuestion()
    {
        var (world, office) = Ready();
        FakeSignIn? program = null;
        world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
        world.Connect(office);
        That(program != null && office.Connection is Connection.Connecting && !world.Files.Contents.ContainsKey("used-codes"), "a code is made before anybody asks");
        Same(Password, program!["password"], "the password alone");
        world.Pass(31);
        var asked = program.Ask("Enter the code of your authenticator");
        world.Loop.Settle();
        Same(Code(Start.AddSeconds(31)), asked.Result, "the code of that moment");
        program.SignedIn();
        world.Loop.Settle();
        That(office.IsUp, $"it is {office.Connection}");
        Same(null, program.Wrong, "what the program says is wrong");
        // The same code is not sent a second time.
        world.Disconnect(office);
        world.SignIns.Asks();
        world.Connect(office);
        That(office.Connection is Connection.WaitingForCode && world.SignIns.Last.Codes.Count == 0, $"it is {office.Connection}");
        world.Pass(30);
        That(office.IsUp && world.SignIns.Last.Codes.Single() == Code(Start.AddSeconds(61)), "the next one is not used");
    }

    private static void FreshAtQuestion()
    {
        var (world, office) = Ready();
        // 1 s left: it waits for the next one.
        world.Pass(19);
        world.Connect(office);
        Same(0, world.SignIns.Last.Codes.Count, "codes at once");
        world.Pass(3);
        Same(Code(Start.AddSeconds(22)), world.SignIns.Last.Codes.Single(), "the code");
        That(office.IsUp, $"it is {office.Connection}");
    }

    private static void CodeTogether()
    {
        var (world, office) = Ready(form => form.FormatIndex = 1 + (int)CodeFormat.Append);
        world.Connect(office);
        Same(Password + Code(Start), world.SignIns.Last["password"], "the field");
        That(office.IsUp && world.SignIns.Last.Codes.Count == 0, $"it is {office.Connection}");
        world.Disconnect(office);
        world.Connect(office);
        That(office.Connection is Connection.WaitingForCode && world.SignIns.All.Count == 1, "the same code goes twice");
        world.Pass(25);
        Same(Password + Code(Start.AddSeconds(25)), world.SignIns.Last["password"], "the next one");
        // Typed: asked for before, as with OpenVPN.
        var (second, asks) = Ready(form => (form.AsksCode, form.FormatIndex) = (true, 1 + (int)CodeFormat.Append), secret: null);
        second.Connect(asks);
        var question = Dialog<CredentialQuestion>(second);
        That(question is { AsksCode: true, AsksPassword: false } && second.SignIns.All.Count == 0, "it does not ask before");
        question.Code = OwnCode;
        question.Connect.Execute(null);
        second.Loop.Settle();
        Same(Password + OwnCode, second.SignIns.Last["password"], "the field with a typed code");
    }

    private static (World, ProfileState) Asking()
    {
        var (world, office) = Ready(form => form.AsksCode = true, secret: null);
        world.SignIns.Asks("Enter the code from your phone");
        return (world, office);
    }

    private static void TypedCode()
    {
        var (world, office) = Asking();
        world.Desktop.IsWindowVisible = false;
        world.Connect(office);
        var question = Dialog<CodeQuestion>(world);
        That(world.Desktop.IsWindowVisible, "nobody sees the question");
        Same(("Enter the code from your phone", false), (question.Words, question.CanSend), "the question");
        // Not limited by the time a server has to answer.
        world.Pass(200);
        That(world.App.Dialog == question && !world.SignIns.Last.WasKilled, "the user has no time");
        question.Code = " 731 264 ";
        question.Send.Execute(null);
        world.Loop.Settle();
        Same(OwnCode, world.SignIns.Last.Codes.Single(), "the code");
        That(office.IsUp && !world.App.HasDialog, $"it is {office.Connection}");
        Same("", question.Code, "the closed question");
    }

    private static void QuestionWaits()
    {
        var (world, office) = Asking();
        FakeSignIn? program = null;
        world.SignIns.Script = async one => { program = one; if (await one.Ask(null) != null) one.SignedIn(); };
        world.App.Connect(office);
        // Before the server asks, the user opens a form.
        var form = New(world);
        form.Name = "typed already";
        world.Loop.Settle();
        world.Pass(5);
        That(world.App.Dialog == form && form.Name == "typed already", "what the user typed is lost");
        world.App.Dialog = null;
        world.Pass(1);
        That(!Dialog<CodeQuestion>(world).HasWords, "words that the server did not say");
        Dialog<CodeQuestion>(world).Code = OwnCode;
        Dialog<CodeQuestion>(world).Send.Execute(null);
        world.Loop.Settle();
        That(office.IsUp, $"it is {office.Connection}");
    }

    private static void QuestionClosed()
    {
        foreach (var byWindow in new[] { false, true })
        {
            var (world, office) = Asking();
            world.Connect(office);
            if (byWindow) world.App.WindowClosed();
            else Dialog<CodeQuestion>(world).Close.Execute(null);
            world.Loop.Settle();
            That(!world.App.HasDialog && office.Connection is Connection.None, $"it is {office.Connection}");
            That(world.SignIns.Last is { IsClosed: true, Codes.Count: 0 } && !world.Service.Connects.Any(), "the sign-in goes on");
        }
    }

    private static void QuestionGone()
    {
        var (world, office) = Asking();
        FakeSignIn? program = null;
        world.SignIns.Script = one => { program = one; _ = one.Ask("Code?"); return Task.CompletedTask; };
        world.Connect(office);
        var question = Dialog<CodeQuestion>(world);
        question.Code = "73";
        program!.Ended("timeout", true, false);
        world.Loop.Settle();
        That(!world.App.HasDialog && question.Code == "", "the question is still there");
        Same(FailureKind.Unreachable, Failed(office).Kind, "how it ended");
        // One that is not on the screen yet does not come any more.
        world.App.Connect(office);
        var form = New(world);
        world.Loop.Settle();
        program!.Ended("timeout", true, false);
        world.Loop.Settle();
        form.Close.Execute(null);
        world.Pass(2);
        That(!world.App.HasDialog, "a question that nobody waits for");
    }

    private static void TypedPassword()
    {
        var (world, office) = Ready(form => (form.AsksPassword, form.AsksCode) = (true, true), secret: null);
        world.SignIns.Asks();
        world.Connect(office);
        var question = Dialog<CredentialQuestion>(world);
        That(question is { AsksPassword: true, AsksCode: false }, "it asks for the code before the server does");
        question.Password = Typed;
        question.Connect.Execute(null);
        world.Loop.Settle();
        Same(Typed, world.SignIns.Last["password"], "the password");
        Dialog<CodeQuestion>(world).Code = OwnCode;
        Dialog<CodeQuestion>(world).Send.Execute(null);
        world.Loop.Settle();
        That(office.IsUp && world.SignIns.Last.Codes.Single() == OwnCode, $"it is {office.Connection}");
        Same(null, world.SignIns.Last.Wrong, "what the program says is wrong");
    }

    private static void CodeWanted()
    {
        var (world, office) = Ready(secret: null);
        world.SignIns.Asks();
        world.Connect(office);
        var failure = Failed(office);
        Same((FailureKind.CodeWanted, true, false), (failure.Kind, failure.SignInSent, failure.IsTemporary), "the end");
        That(world.SignIns.Last is { IsClosed: true, Codes.Count: 0 } && !world.App.HasDialog, "the program still waits");
        Same(Texts.CodeWantedNone, office.Failure!.Message, "what is said");
        // The profile sends its code with the password, and the server asks for one.
        (world, office) = Ready(form => form.FormatIndex = 1);
        world.SignIns.Asks();
        world.Connect(office);
        Same(FailureKind.CodeWanted, Failed(office).Kind, "the end of a combined one");
        Same(Texts.CodeWantedTogether, office.Failure!.Message, "what is said of a combined one");
    }

    private static void Spent()
    {
        foreach (var (isSpent, isTogether, end) in new (bool, bool, Action<FakeSignIn>)[]
        {
            (false, false, program => program.Ended("timeout", true, false)), (true, false, program => program.Ended("refused", true, true, new { what = "code" })),
            (true, false, program => program.Exit()), (true, false, program => { program.Say(new { @event = "ended", why = "internal" }); program.Exit(); }),
            (false, true, program => program.Ended("certificate", false, false)), (true, true, program => program.Ended("timeout", true, false)), (true, true, program => program.Exit())
        })
        {
            var (world, office) = Ready(form => form.FormatIndex = isTogether ? 1 : 0);
            world.SignIns.Script = async program =>
            {
                if (!isTogether) await program.Ask(null);
                end(program);
            };
            world.Connect(office);
            _ = Failed(office);
            if (isTogether) world.SignIns.Reset();
            else world.SignIns.Asks();
            world.Connect(office);
            Same(isSpent, office.Connection is Connection.WaitingForCode, $"together {isTogether}, whether the code is spent: {office.Connection}");
        }
    }

    private static void Words()
    {
        var (world, office) = Ready(secret: null);
        world.SignIns.Script = program =>
        {
            program.Message("banner", "Welcome to Acme.\nAuthorized users only.");
            program.Message("notice", "Your password ends in 3 days");
            program.Message("error", "<b>Nothing</b> is a tag");
            program.Message("something new", "");
            program.SignedIn();
            return Task.CompletedTask;
        };
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        Same("Banner Notice Error", string.Join(' ', office.ServerWords.Select(words => words.Kind)), "kinds");
        Same("Welcome to Acme.\nAuthorized users only.", office.ServerWords[0].Text, "the banner");
        That(office.Activity.All(entry => !entry.Text.Contains("Acme")), "they are in the activity as if the app said them");
        world.Disconnect(office);
        world.SignIns.Reset();
        world.Connect(office);
        That(!office.HasServerWords, "those of the last sign-in are still there");
    }

    private static void Ends()
    {
        var pin = FakeSignIn.Pin;
        foreach (var (why, more, sent, kind, text, word) in new (string, object?, bool, FailureKind, string?, string)[]
        {
            ("refused", new { what = "password", message = "Login failed." }, true, FailureKind.SignInRejected, null, "auth_rejected"),
            ("certificate", new { problem = "unknown_issuer", pin, subject = "vpn.example.com", issuer = "Acme CA" }, false, FailureKind.NotTrusted, Texts.UntrustedIssuer, "configuration"),
            ("certificate", new { problem = "wrong_name", pin }, false, FailureKind.NotTrusted, Texts.UntrustedName, "configuration"),
            ("certificate", new { problem = "expired", pin }, false, FailureKind.NotTrusted, Texts.UntrustedExpired, "configuration"),
            ("certificate", new { problem = "something new", pin }, false, FailureKind.NotTrusted, Texts.UntrustedOther, "configuration"),
            ("redirected", new { host = "other.example.com", port = 443 }, false, FailureKind.Other, "other.example.com", "failed"),
            ("group_needed", new { groups = Array.Empty<string>() }, false, FailureKind.GroupNeeded, Texts.GroupNeededMessage, "configuration"),
            ("more_answers_needed", new { field = "domain" }, false, FailureKind.Other, "domain", "failed"),
            ("single_sign_on", null, false, FailureKind.SingleSignOn, null, "sso_required"),
            ("client_certificate", null, false, FailureKind.ClientCertificate, null, "configuration"),
            ("host_scan", null, false, FailureKind.HostScan, null, "host_scan_required"),
            ("host_not_found", null, false, FailureKind.Unreachable, Texts.NoSuchHost, "host_not_found"),
            ("no_connection", new { detail = "refused" }, false, FailureKind.Unreachable, Texts.NoServer, "unreachable"),
            ("timeout", null, true, FailureKind.Unreachable, null, "timeout"),
            ("unexpected_answer", new { detail = "no XML" }, false, FailureKind.Other, Texts.ReasonNotAnyConnect, "failed"),
            ("bad_input", new { field = "group", detail = "too long" }, false, FailureKind.Other, Texts.GroupLabel, "failed"),
            ("internal", null, true, FailureKind.Other, null, "failed"), ("something_new", null, true, FailureKind.Other, null, "failed")
        })
        {
            var (world, office) = Ready(secret: null);
            Refuse(world, why, sent, false, more);
            world.Connect(office);
            var failure = Failed(office);
            Same((kind, sent), (failure.Kind, failure.SignInSent), why);
            That(!sent || !failure.IsTemporary, $"{why}: what was sent may go again by itself");
            That(text == null || failure.Reason?.Contains(text) == true, $"{why}: {failure.Reason}");
            That(!office.Failure!.Message.Contains(".”"), $"two full stops: {office.Failure.Message}");
            // The program can only guess it, and a server without a certificate in between is no false one.
            That(why != "client_certificate" || office.Failure.Message.Contains("probably") && office.Failure.Long.Contains("probably"), $"said as a fact: {office.Failure.Message}");
            That(text != Texts.UntrustedIssuer || office.Failure.Message.Contains("can’t confirm") && failure.Trust != null, $"it sounds like a false server: {office.Failure.Message}");
            That(office.Failure is { Message.Length: > 0, Row.Length: > 0, Long.Length: > 0 }, $"{why} has no card");
            That(!world.Service.Connects.Any(), $"{why}: the service was asked");
            world.Actions.CopyDetails(office);
            That(world.Clipboard.Text is { Length: > 0 }, $"{why}: no details");
            var row = JsonNode.Parse(CommandChecks.Run(world, 0, "status", "--json"))![0]!;
            Same(("anyconnect", "disconnected", word, sent), ((string?)row["type"], (string?)row["state"], (string?)row["failure"]?["kind"], (bool?)row["failure"]?["credentials_sent"]), $"{why} in the command line");
        }
    }

    // MARK: trust and groups

    private static (World, ProfileState, Fact) Untrusted(string problem = "unknown_issuer", string trusted = "", string? shown = null)
    {
        var (world, office) = Ready(form => form.Pin = trusted, secret: null);
        Refuse(world, "certificate", more: new { problem, pin = shown ?? FakeSignIn.Pin, subject = "vpn.example.com", issuer = "Acme CA" });
        world.Connect(office);
        return (world, office, office.Failure!.Facts[^1]);
    }

    private static void Trust()
    {
        var (world, office, offer) = Untrusted();
        That(!world.App.HasDialog && ((string?)Data(world)["server_cert"] ?? "") == "", "something happens by itself");
        That(office.Failure!.Facts[0].Detail!.Contains(FakeSignIn.Pin) && office.Failure.Facts[0].Detail!.Contains("Acme CA"), "the key is not shown");
        offer.Open!.Execute(null);
        var question = Dialog<TrustQuestion>(world);
        Same((FakeSignIn.Pin, false, Texts.TrustCheck), (question.Pin, question.IsChange, question.Warning), "the question");
        question.Close.Execute(null);
        That(((string?)Data(world)["server_cert"] ?? "") == "", "trusted without a yes");
        offer.Open.Execute(null);
        Dialog<TrustQuestion>(world).Trust.Execute(null);
        world.Loop.Settle();
        Same(FakeSignIn.Pin, (string?)Data(world)["server_cert"], "the key in the profile");
        That(!world.App.HasDialog && office.Connection is Connection.None && world.SignIns.All.Count == 1, "what happens after a yes");
        world.SignIns.Reset();
        world.Connect(office);
        Same(FakeSignIn.Pin, world.SignIns.Last["pin"], "the next sign-in");
        That(office.IsUp, $"it is {office.Connection}");
    }

    private const string OtherPin = "pin-sha256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA=";

    private static void KeyChange()
    {
        var (world, office, offer) = Untrusted("changed", FakeSignIn.Pin, OtherPin);
        Same((true, Texts.KeyChangedLong), (Failed(office).IsKeyChange, office.Failure!.Long), "what is said");
        Same(FakeSignIn.Pin, (string?)Data(world)["server_cert"], "the key in the profile");
        offer.Open!.Execute(null);
        var question = Dialog<TrustQuestion>(world);
        Same((OtherPin, FakeSignIn.Pin, true, Texts.KeyChangedCheck), (question.Pin, question.Replaces, question.IsChange, question.Warning), "the question");
        question.Trust.Execute(null);
        Same(OtherPin, (string?)Data(world)["server_cert"], "after a yes");
        var row = JsonNode.Parse(CommandChecks.Run(world, 0, "status", "--json"))![0]!;
        That(row["failure"] == null || (string?)row["failure"]!["server_cert"] == OtherPin, "the key in the command line");
        // Between the sign-in and the tunnel: nothing to trust there, and it is not tried again.
        (world, office) = Ready(form => form.Reconnects = true, secret: null);
        world.Connect(office);
        Drop(world, office, Reasons.KeyChanged, new(Pin: OtherPin));
        world.Pass(600);
        Same((FailureKind.NotTrusted, true, OtherPin, null), (Failed(office).Kind, Failed(office).IsKeyChange, Failed(office).Pin, Failed(office).Trust), "from the service");
        Same(1, world.SignIns.All.Count, "sign-ins");
        // One that was up before has no `failure`, as with OpenVPN. This one never came up.
        world.Service.Status = new("connect_failed", Reason: Reasons.KeyChanged, LastEnd: new("office", world.Time.GetUtcNow(), "connect_failed", Reasons.KeyChanged, SignInSent: true, Server: new(Pin: OtherPin)));
        row = JsonNode.Parse(CommandChecks.Run(world, 0, "status", "--json"))![0]!;
        Same(("configuration", OtherPin), ((string?)row["failure"]!["kind"], (string?)row["failure"]!["server_cert"]), "in the command line");
    }

    private static void TrustStale()
    {
        foreach (var change in new Action<AnyConnectState>[] { form => form.Server = "https://vpn2.example.com:8443/engineering", form => form.Server = "https://vpn.example.com:8443/other", form => form.Pin = OtherPin })
        {
            var (world, office, offer) = Untrusted();
            offer.Open!.Execute(null);
            var question = Dialog<TrustQuestion>(world);
            var form = Edit(world, office);
            change(form);
            Save(world, form);
            var before = Data(world);
            question.Trust.Execute(null);
            Same(Texts.TrustStale, question.Problem, "what is said");
            That(JsonNode.DeepEquals(before, Data(world)), "the key of one server is trusted for another");
        }
    }

    private static void Revoked()
    {
        var (world, office, last) = Untrusted("revoked");
        That(last.Open == null && Failed(office).Trust == null, "it can be trusted");
        Same(Texts.UntrustedRevoked, Failed(office).Reason, "what is said");
    }

    private static void Groups()
    {
        var (world, office) = Ready(secret: null);
        Refuse(world, "group_needed", more: new { groups = new[] { "Staff", "Guests", "" } });
        world.Connect(office);
        // The user has just clicked, so it is asked at once.
        var question = Dialog<GroupQuestion>(world);
        Same("Staff Guests", string.Join(' ', question.Groups), "the groups");
        That(!question.CanConnect, "one is chosen by itself");
        question.Chosen = "Guests";
        world.SignIns.Reset();
        question.Connect.Execute(null);
        world.Loop.Settle();
        That(office.IsUp && !world.App.HasDialog, $"it is {office.Connection}");
        Same(("Guests", "Guests"), (world.SignIns.Last["group"], (string?)Data(world)["authgroup"]), "the group");
        world.Disconnect(office);
        // A name that the server does not have any more.
        Refuse(world, "group_unknown", more: new { groups = new[] { "Staff" } });
        world.Desktop.IsWindowVisible = false;
        world.Connect(office);
        That(!world.App.HasDialog && Failed(office).Reason!.Contains("Guests"), "a window comes up by itself");
        office.Failure!.Facts[^1].Open!.Execute(null);
        Same("Staff", Dialog<GroupQuestion>(world).Groups.Single(), "the button in the card");
    }

    // MARK: beside others

    private static void OnlyOne()
    {
        var (world, office) = Ready();
        var branch = Add(world, name: "Branch", secret: null, url: "https://vpn2.example.com");
        world.Service.Tunnels["branch"] = new("10.9.0.6", ["10.9.0.0/24"], [], []);
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        world.Connect(branch);
        var question = Dialog<OverlapQuestion>(world);
        That(!question.CanBoth && question.Text.Contains(string.Format(Texts.OverlapOnlyOne, "Branch", "Office")), $"the question: {question.Text}");
        That(world.SignIns.All.Count == 1 && office.IsUp, "it signs in before the user says so");
        question.Close.Execute(null);
        That(office.IsUp && branch.Connection is Connection.None, "a no changes something");
        world.Connect(branch);
        world.SignIns.Reset();
        Dialog<OverlapQuestion>(world).Switch.Execute(null);
        world.Loop.Settle();
        world.Pass(3);
        Same((false, true, "branch"), (office.IsUp, branch.IsUp, string.Join(' ', world.Service.Sessions.Select(session => session.ProfileId))), $"after a yes {branch.Connection}");
    }

    private static void OnlyOneWaiting()
    {
        var (world, office) = Ready(form => form.Reconnects = true, secret: null);
        var branch = Add(world, name: "Branch", secret: null, url: "https://vpn2.example.com");
        world.SignIns.Script = _ => Task.CompletedTask;
        world.Connect(office);
        world.Connect(branch);
        That(Dialog<OverlapQuestion>(world) is { CanBoth: false }, "while the other signs in");
        world.App.Dialog = null;
        world.Disconnect(office);
        world.SignIns.Last.Exit();
        world.Loop.Settle();
        world.SignIns.Reset();
        world.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
        world.Network.State = FakeNetwork.None;
        Drop(world, office);
        world.Pass(2);
        That(office is { IsUp: false, IsActive: true }, $"it is {office.Connection}");
        world.Connect(branch);
        That(Dialog<OverlapQuestion>(world) is { CanBoth: false }, "while the other waits");
    }

    private static void OnlyOneRace()
    {
        // Another program has it, and the app hears of it only from the reply.
        var (world, office) = Ready(secret: null);
        world.Service.AnswerConnect(new(ConnectCodes.OneAnyConnect, "nobody knows this one"));
        world.Connect(office);
        Same((FailureKind.Conflict, true), (Failed(office).Kind, Failed(office).Reason!.Contains(string.Format(Texts.ConflictOnlyOne, Texts.ConflictOther))), "the end");
        world.Pass(60);
        Same(1, world.Service.Connects.Count(), "tries");
    }

    private static void Beside()
    {
        var (world, office) = Ready(secret: null);
        var work = world.Add("Work", null);
        world.Service.Tunnels["office"] = new("10.9.0.6", ["10.9.0.0/24", "10.20.0.0/16"], [], [], ["10.20.7.0/24"]);
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24"], [], []);
        world.Connect(work);
        world.Connect(office);
        That(work.IsUp && office.IsUp && !world.App.HasDialog, $"{work.Connection} {office.Connection} {world.App.Dialog}");
        world.Disconnect(office);
        That(work.IsUp && !office.IsUp, "the other one ended too");
        // Now it is known what it takes.
        world.Service.Tunnels["work"] = new("10.8.0.6", ["10.8.0.0/24", "10.20.0.0/16"], [], []);
        world.Disconnect(work);
        world.Connect(work);
        world.Connect(office);
        That(Dialog<OverlapQuestion>(world) is { CanBoth: true } question && question.Text.Contains("Office"), "both take the same network");
        world.App.Dialog = null;
        // All traffic, beside a tunnel with networks that go past it.
        world.Disconnect(work);
        world.Service.Tunnels["work"] = new("10.8.0.6", ["0.0.0.0/0"], [], []);
        world.Connect(work);
        world.Disconnect(work);
        world.Connect(office);
        world.Connect(work);
        That(Dialog<OverlapQuestion>(world) is { CanBoth: false }, "what is excluded does not count");
    }

    private static void NoService()
    {
        var (world, office) = Ready();
        world.Service.Fail(ServiceState.NotRunning);
        world.Connect(office);
        Same((FailureKind.ServiceNotRunning, false), (Failed(office).Kind, Failed(office).SignInSent), "the end");
        Same(0, world.SignIns.All.Count, "sign-ins");
        world.Service.Reset();
        // Connected already, for example by the app of another version: no sign-in, and it is followed.
        world.Service.Put(FakeService.Connected with { ProfileId = "office", Since = world.Time.GetUtcNow() });
        world.Connect(office);
        That(office.IsUp && world.SignIns.All.Count == 0, $"it is {office.Connection}");
    }

    private static void HandsOverAgain()
    {
        foreach (var first in new Reply[]
        {
            new("busy"), new("updating"), new("adapter_in_use"), new("connect_failed", Reason: Reasons.NoConnection)
        })
        {
            var (world, office) = Ready();
            var count = 0;
            var usual = world.Service.Connect;
            world.Service.Connect = request => ++count < 3 ? Task.FromResult(first) : usual(request);
            world.Connect(office);
            That(!office.IsUp && office.Connection is Connection.Connecting, $"{first.Code}: it is {office.Connection}");
            world.Pass(5);
            That(office.IsUp, $"{first.Code}: it is {office.Connection}");
            Same((1, 1, 3), (world.SignIns.All.Count, world.SignIns.Last.Codes.Count, world.Service.Connects.Count()), $"{first.Code}: sign-ins, codes, tries");
            That(world.Service.Connects.All(asked => asked.Cookie == FakeSignIn.Cookie) && world.Service.Connects.Select(asked => asked.Original.SessionId).Distinct().Count() == 3, "another cookie, or the same name");
            That(world.Service.Connects.All(asked => ProfileChecks.IsWiped(asked.Original.AnyConnect!.Cookie)), "a cookie is not wiped");
        }
        // Not for ever.
        var (last, never) = Ready();
        last.Service.AnswerConnect(new("busy"));
        last.Connect(never);
        last.Pass(60);
        Same(5, last.Service.Connects.Count(), "tries");
        _ = Failed(never);
    }

    private static void HandsOverOnce()
    {
        foreach (var reply in new Reply[] { new("connect_failed", SignInSent: true, Reason: Reasons.NoConnection), new("connect_failed", SignInSent: true, Reason: Reasons.SessionRefused), new("connect_failed", Reason: Reasons.BadSettings) })
        {
            var (world, office) = Ready(form => form.Reconnects = true);
            world.Service.AnswerConnect(reply);
            world.Connect(office);
            world.Pass(120);
            Same((1, 1), (world.SignIns.All.Count, world.Service.Connects.Count()), $"{reply.Reason}: sign-ins and tries");
            That(Failed(office).SignInSent, "the code is not said to be spent");
        }
    }

    private static void Cancels()
    {
        // While the program works.
        var (world, office) = Ready();
        FakeSignIn? program = null;
        world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
        world.Connect(office);
        world.Disconnect(office);
        That(program!.IsClosed, "the program is not told");
        program.Ended("requested", true, false);
        world.Loop.Settle();
        That(office.Connection is Connection.None && !world.Service.Connects.Any(), $"it is {office.Connection}");
        // One that signs in just then: nobody gets the session.
        world.Connect(office);
        world.Disconnect(office);
        program.SignedIn();
        world.Loop.Settle();
        That(office.Connection is Connection.None && !world.Service.Connects.Any(), "the session is used after the cancel");
        // One that does not listen is killed.
        world.Connect(office);
        program.Obeys = false;
        world.Disconnect(office);
        world.Pass(6);
        That(program.WasKilled && office.Connection is Connection.None, $"it lives on, {office.Connection}");
        // While the session waits to be given again.
        world.SignIns.Asks();
        world.Pass(60);
        world.Service.AnswerConnect(new("busy"));
        world.Connect(office);
        var tries = world.Service.Connects.Count();
        world.Disconnect(office);
        world.Pass(20);
        That(tries == 1 && world.Service.Connects.Count() == 1 && office.Connection is Connection.None, $"it goes on: {tries} {world.Service.Connects.Count()} {office.Connection}");
    }

    private static void BadProgram()
    {
        (World, ProfileState, Failure) Try(Action<World> change, bool isSent, string reason, double seconds = 0)
        {
            var (world, office) = Ready(secret: null);
            change(world);
            world.Connect(office);
            if (seconds > 0)
            {
                That(office.Connection is Connection.Connecting, $"it is {office.Connection}");
                world.Pass(seconds);
            }
            var failure = Failed(office);
            Same((FailureKind.Other, isSent, reason + "."), (failure.Kind, failure.SignInSent, failure.Reason), "the end");
            return (world, office, failure);
        }
        Try(world => world.SignIns.IsMissing = true, false, Texts.ReasonStillStarting);
        Try(world => world.SignIns.Contract = 2, false, Texts.ReasonProgramVersion);
        // It dies before it was told anything, and after.
        Try(world => world.SignIns.Instead = program => program.Exit(), false, Texts.ReasonProgramBroken);
        Try(world => world.SignIns.Script = program => { program.Exit(); return Task.CompletedTask; }, true, Texts.ReasonProgramBroken);
        var (hangs, _, _) = Try(world => world.SignIns.Script = _ => Task.CompletedTask, true, Texts.ReasonProgramBroken, 100);
        That(hangs.SignIns.Last.WasKilled, "it lives on");
        // Nothing is said to one that does not say who it is.
        var (silent, _, _) = Try(world => world.SignIns.Instead = _ => { }, false, Texts.ReasonProgramBroken, 100);
        Same(0, silent.SignIns.Last.Lines.Count, "lines");
        var (early, _, _) = Try(world => world.SignIns.Instead = program => program.Say(new { log = "hello" }), false, Texts.ReasonProgramBroken, 100);
        Same(0, early.SignIns.Last.Lines.Count, "lines for one that says something else first");
        // A line without an end, and lines that are none.
        var (long1, _, _) = Try(world => world.SignIns.Script = program => { program.SayRaw(new string('x', 200_000)); return Task.CompletedTask; }, true, Texts.ReasonProgramBroken);
        That(long1.SignIns.Last.WasKilled, "it may go on for ever");
        var (odd, office) = Ready(secret: null);
        odd.SignIns.Script = program =>
        {
            foreach (var line in new[] { "not JSON", "[1]", "{\"event\":7}", "{\"event\":\"later\"}", "{\"log\":\"password sent\"}", "{\"event\":\"signed_in\"}", "" }) program.SayRaw(line + "\n");
            program.SignedIn();
            program.Say(new { @event = "ended", why = "refused" });
            return Task.CompletedTask;
        };
        odd.Connect(office);
        That(office.IsUp, $"it is {office.Connection}");
    }

    // MARK: again by itself

    private static void Reconnects()
    {
        foreach (var reason in new[] { Reasons.ServerLost, Reasons.SessionRefused, Reasons.SettingsChanged, Reasons.ProgramFailed })
        {
            var (world, office) = Ready(form => form.Reconnects = true);
            world.Connect(office);
            world.Pass(5);
            Drop(world, office, reason);
            world.Pass(60);
            That(office.IsUp, $"{reason}: it is {office.Connection}");
            var codes = world.SignIns.All.SelectMany(program => program.Codes).ToList();
            Same((2, 2, 2), (world.SignIns.All.Count, codes.Count, codes.Distinct().Count()), $"{reason}: sign-ins and codes");
            That(!world.App.HasDialog, "it asks");
        }
    }

    private static void ReconnectsNot()
    {
        foreach (var (reason, server) in new (string, ServerEnd?)[] { (Reasons.ServerEnded, new("The gateway restarts now")), (Reasons.ServerEnded, new(Limit: "session")), (Reasons.ServerEnded, new(Limit: "idle")), (Reasons.BadSettings, null) })
        {
            var (world, office) = Ready(form => form.Reconnects = true, secret: null);
            world.Connect(office);
            Drop(world, office, reason, server);
            world.Pass(600);
            Same(1, world.SignIns.All.Count, $"{reason}: sign-ins");
            That(!office.IsActive, $"{reason}: it is {office.Connection}");
            if (server?.Message is { } message) That(Failed(office).Reason!.Contains(message), $"the server's words: {Failed(office).Reason}");
            That(!office.Failure!.Facts.Any(fact => fact.Title == Texts.ReconnectOffer), "it offers what would not help");
            if (server?.Limit is { } limit) That($"{office.Failure?.Message} {office.LastEnd?.Why}".Contains(limit == "idle" ? Texts.LimitIdle : Texts.LimitSession, StringComparison.OrdinalIgnoreCase), "the time that was up");
        }
        var (again, refused) = Ready(form => form.Reconnects = true);
        again.Connect(refused);
        again.Pass(5);
        Refuse(again, "refused", true, true, new { what = "password", message = "Login failed." });
        Drop(again, refused);
        again.Pass(3600);
        Same(2, again.SignIns.All.Count, "sign-ins after a refusal");
        Same(FailureKind.SignInRejected, Failed(refused).Kind, "the end");
    }

    private static void ReconnectsNotAsking()
    {
        var (world, office) = Ready(form => form.Reconnects = true);
        var form = Edit(world, office);
        form.AsksCode = true;
        That(form is { CanReconnect: false, Reconnects: false }, "the switch can be on");
        Save(world, form);
        world.Connect(office);
        Dialog<CodeQuestion>(world).Code = OwnCode;
        Dialog<CodeQuestion>(world).Send.Execute(null);
        world.Loop.Settle();
        That(office.IsUp, $"it is {office.Connection}");
        Drop(world, office);
        world.Pass(600);
        That(world.SignIns.All.Count == 1 && !world.App.HasDialog, "it signs in or asks by itself");
        // The server asks for a code that the profile does not have. The first time the user was there, and this time nobody is.
        (world, office) = Ready(one => one.Reconnects = true, secret: null);
        world.Connect(office);
        world.SignIns.Asks();
        Drop(world, office);
        world.Pass(600);
        That(world.SignIns.All.Count == 2 && !world.App.HasDialog && !office.IsActive, $"sign-ins {world.SignIns.All.Count}, {office.Connection}");
    }

    private static void Environment()
    {
        const string name = "SSLKEYLOGFILE";
        System.Environment.SetEnvironmentVariable(name, "keys.txt");
        // Not which ones: this can run where their names say something.
        try { That(new HashSet<string>(["PATH", "SystemRoot", "windir"]).SetEquals(Windows.ConnectProgram.HowToStart().Environment.Keys), "it has others, or not these"); }
        finally { System.Environment.SetEnvironmentVariable(name, null); }
    }

    private static void ReconnectsOnce()
    {
        // Nobody answers: nothing was sent, so it tries again and again.
        var (world, office) = Ready(form => form.Reconnects = true);
        world.Connect(office);
        world.Pass(31);
        Refuse(world, "no_connection");
        Drop(world, office);
        world.Pass(120);
        var tries = world.SignIns.All.Count;
        That(tries > 2 && office.IsActive, $"{tries} sign-ins, {office.Connection}");
        // Something was sent, and nobody knows what came of it.
        Refuse(world, "timeout", true, false);
        world.Pass(300);
        tries = world.SignIns.All.Count;
        world.Pass(3600);
        That(world.SignIns.All.Count == tries && !office.IsActive, $"{world.SignIns.All.Count - tries} more, {office.Connection}");
    }

    private static void Broken()
    {
        var (world, office) = Ready(secret: null);
        world.Connect(office);
        world.Service.Put(world.Service.Of("office")! with { Reconnecting = true });
        world.Pass(3);
        That(office is { IsUp: true, Sign: StatusSign.Waiting, RowStatus: var row } && row == Texts.BrokenRow, $"it says {office.RowStatus}");
        world.Service.Put(world.Service.Of("office")! with { Reconnecting = null });
        world.Pass(3);
        That(office is { IsUp: true, Sign: StatusSign.On } && office.RowStatus != Texts.BrokenRow, $"it says {office.RowStatus}");
        Same(1, office.Activity.Count(entry => entry.Text == Texts.ActivityBroken), "lines about it");
        That(office.Activity[^1].Text == Texts.ActivityBack && world.SignIns.All.Count == 1, "the end of it");
    }

    private static void Shown()
    {
        var (world, office) = Ready(secret: null);
        world.Service.Tunnels["office"] = new("10.9.0.6", ["10.20.0.0/16"], ["10.9.0.1"], ["corp.example.com"], ["10.20.7.0/24", "192.0.2.0/24"]);
        var usual = world.Service.Connect;
        world.Service.Connect = async request => world.Service.Put(await usual(request) with { Expires = world.Time.GetUtcNow().AddHours(8) });
        world.Connect(office);
        Same(("10.20.7.0/24 192.0.2.0/24", true), (string.Join(' ', office.Excluded), office.HasExpires), "on the page");
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        That(world.Find("Office") is { IsUp: true, HasExcluded: true, HasExpires: true }, "after a restart");
    }

    // MARK: elsewhere

    private static JsonNode Row(World world, string id = "office") => JsonNode.Parse(CommandChecks.Run(world, 0, "status", "--json"))!.AsArray().Single(row => (string?)row!["id"] == id)!;

    private static void InCommand()
    {
        var (world, office) = Ready(secret: null);
        FakeSignIn? program = null;
        world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
        world.Connect(office);
        Same(("anyconnect", "connecting"), ((string?)Row(world)["type"], (string?)Row(world)["state"]), "while it signs in");
        program!.SignedIn();
        world.Loop.Settle();
        Same("connected", (string?)Row(world)["state"], "when it is up");
        world.Disconnect(office);
        // What the real one says then.
        world.Service.Status = new("disconnected");
        That((string?)Row(world)["state"] == "disconnected" && Row(world)["failure"] == null, $"after a disconnect: {Row(world)}");
        // The last word is the one that counts, whoever says it.
        Refuse(world, "refused", true, false, new { what = "password", message = "Login failed." });
        world.Pass(1);
        world.Connect(office);
        Same("auth_rejected", (string?)Row(world)["failure"]?["kind"], "a refusal");
        That(!Row(world).ToJsonString().Contains("Login failed."), "the server's words are in it");
        world.Pass(1);
        world.SignIns.Reset();
        world.Connect(office);
        Drop(world, office);
        That(Row(world)["failure"] == null && (string?)Row(world)["last_end"]?["reason"] == Reasons.ServerLost, $"a drop after it: {Row(world)}");
        world.Pass(1);
        world.Service.Status = new("connect_failed", Reason: Reasons.NoConnection, LastEnd: new("office", world.Time.GetUtcNow(), "connect_failed", Reasons.NoConnection));
        Same(("unreachable", true), ((string?)Row(world)["failure"]?["kind"], (bool?)Row(world)["failure"]?["credentials_sent"]), $"no tunnel after the sign-in: {Row(world)}");
        SignInRecord.Put(world.Files, "office", SignInRecord.New("office", world.Time.GetUtcNow().AddMinutes(-1)) with { Failure = "auth_rejected", Sent = true });
        Same("unreachable", (string?)Row(world)["failure"]?["kind"], $"an older refusal: {Row(world)}");
        // An app that is gone does not sign in any more.
        world.SignIns.Script = _ => Task.CompletedTask;
        world.Connect(office);
        var record = SignInRecord.Load(world.Files).Single();
        SignInRecord.Put(world.Files, "office", record with { Started = record.Started.AddDays(-1) });
        Same("disconnected", (string?)Row(world)["state"], "after a crash of the app");
        That(CommandChecks.Run(world, 0, "list").Contains("anyconnect"), "the list");
    }

    private static void LeavesNothing()
    {
        foreach (var isRefused in new[] { false, true })
        {
            var (world, office) = Ready(form => (form.AsksPassword, form.AsksCode) = (true, true), secret: null);
            if (isRefused) world.SignIns.Script = async program => { await program.Ask("Code?"); program.Ended("refused", true, true, new { what = "code", message = "Login failed." }); };
            else world.SignIns.Asks();
            world.Desktop.IsWindowVisible = false;
            world.Connect(office);
            Dialog<CredentialQuestion>(world).Password = Typed;
            Dialog<CredentialQuestion>(world).Connect.Execute(null);
            world.Loop.Settle();
            Dialog<CodeQuestion>(world).Code = OwnCode;
            Dialog<CodeQuestion>(world).Send.Execute(null);
            world.Loop.Settle();
            world.Desktop.IsWindowVisible = false;
            if (!isRefused) Drop(world, office);
            ProfileChecks.NotOnDisk(world, Typed, OwnCode, FakeSignIn.Cookie);
            var shown = Everything(world, office);
            foreach (var secret in new[] { Typed, OwnCode, OwnCode[..3], FakeSignIn.Cookie }) That(!shown.Contains(secret), $"in a text: {shown}");
            That(isRefused || ProfileChecks.IsWiped(world.Service.Connects.Single().Original.AnyConnect!.Cookie), "the cookie was not wiped");
        }
        var (saved, profile) = Ready();
        saved.Connect(profile);
        That(profile.IsUp && saved.Protector.GivenOut.All(ProfileChecks.IsWiped), "a saved secret was not wiped");
        ProfileChecks.NotOnDisk(saved, Password, Secret, Code(Start), FakeSignIn.Cookie);
        That(!Everything(saved, profile).Contains(Code(Start)), "the whole code is in a text");
    }

    private static void Echoes()
    {
        var (world, office) = Ready();
        world.SignIns.Script = async program =>
        {
            program.Message("notice", $"You typed {Password}");
            program.Message("banner", "Welcome");
            var code = await program.Ask($"{Password}: now the code");
            program.Message("error", $"Not {code}");
            program.Ended("refused", true, true, new { what = "code", message = $"{code} was used already" });
        };
        world.Connect(office);
        Same("Welcome", string.Join(' ', office.ServerWords.Select(words => words.Text)), "what is shown of the server's words");
        var shown = Everything(world, office);
        That(!shown.Contains(Password) && !shown.Contains(Code(Start)), $"in a text: {shown}");
        // At the end of a connection too, long after the sign-in.
        world.Pass(60);
        world.SignIns.Asks();
        world.Connect(office);
        Drop(world, office, Reasons.ServerEnded, new($"Goodbye {Password}"));
        shown = Everything(world, office);
        That(!shown.Contains(Password) && !shown.Contains("Goodbye"), $"at the end: {shown}");
        // The question: what is in it of the password is not shown.
        var (typed, asks) = Asking();
        typed.SignIns.Asks($"{Password}?");
        typed.Connect(asks);
        That(!Dialog<CodeQuestion>(typed).HasWords, "in the question");
    }

    private static void DeletesAndQuits()
    {
        var (world, office) = Ready();
        FakeSignIn? program = null;
        world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
        world.Connect(office);
        office.Delete.Execute(null);
        Dialog<DeleteQuestion>(world).Delete.Execute(null);
        world.Loop.Settle();
        That(program!.IsClosed, "the program is not told");
        program.Ended("requested", true, false);
        world.Loop.Settle();
        world.Pass(3);
        That(world.App.Profiles.Count == 0 && !world.Files.Contents.ContainsKey("sign-ins.json"), $"it is still there: {string.Join(' ', world.Files.Contents.Keys)}");
        // Quit while it signs in.
        (world, office) = Ready();
        world.SignIns.Script = one => { program = one; return Task.CompletedTask; };
        world.Connect(office);
        world.Actions.Quit();
        world.Loop.Settle();
        var question = Dialog<QuitQuestion>(world);
        question.Quit.Execute(null);
        world.Loop.Settle();
        program!.Ended("requested", true, false);
        world.Loop.Settle();
        world.Pass(3);
        That(program.IsClosed && world.Desktop.HasExited, "it does not end");
    }

    private static void Found()
    {
        var (world, office) = Ready(form => form.Reconnects = true);
        world.Connect(office);
        world.Pass(10);
        world.Restart();
        world.Actions.CheckService();
        world.Loop.Settle();
        office = world.Find("Office");
        That(office.IsUp && world.SignIns.All.Count == 1, $"it is {office.Connection}");
        Drop(world, office);
        world.Pass(60);
        That(office.IsUp && world.SignIns.All.Count == 2, $"after a drop {office.Connection}");
    }

    private static void OpenVpnAsBefore()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Pass(5);
        That(work is { IsUp: true, IsAnyConnect: false, HasServerWords: false } && world.SignIns.All.Count == 0 && world.Service.Connects.Single().Original.AnyConnect == null, "another way");
        That(!world.Files.Contents.ContainsKey("sign-ins.json"), "a file of AnyConnect");
        Same("openvpn", (string?)Row(world, "work")["type"], "the type");
    }
}
