using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Commands;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// The commands that change profiles, with an app that shows the same ones, and those that only look: `route`, `diagnose` and `completion`.
internal static class ShellProfileChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("shell profiles: the words are read as on the Mac", Words),
        ("shell profiles: what makes no sense is said, and never what could be a secret", NoSense),
        ("shell profiles: what Windows does not have is one sentence", OnlyElsewhere),
        ("shell set: an open app shows it, and a closed one afterwards", Sets),
        ("shell set: what the values can be", Values),
        ("shell set: what does not go, without a word of the value", Refused),
        ("shell set: no value makes a profile that cannot be read again", StaysReadable),
        ("shell set: asking takes away what was saved", ToAsk),
        ("shell set: goes together with an open editor", WithEditor),
        ("shell set: the connection stays, and the next one has it", WhileConnected),
        ("shell set: a try of the app that waits for its code takes the new settings", WhileWaiting),
        ("shell add: an account", Adds),
        ("shell import: a file, and what is not in it", Imports),
        ("shell import: what cannot be a profile", RefusesFiles),
        ("shell import: files from another folder only if a person agrees", Outside),
        ("shell import: an app that looks at the same moment does not end the connection", ImportsAndConnects),
        ("shell export: comes back as the same profile, without a secret", Exports),
        ("shell export: only this user can read the file, and it is a whole one", ExportsPrivately),
        ("shell export: a file of the Mac", FromMac),
        ("shell import: no file makes a profile that cannot be read again", ImportStaysReadable),
        ("shell import: a shared file cannot take in files of this PC", TakesNothing),
        ("shell rm: asks, and takes everything with it", Removes),
        ("shell rm: ends the connection first", RemovesConnected),
        ("shell rm: a profile that is edited or waits for its code", RemovesInUse),
        ("shell rm: without an answer of the service nothing is deleted", RemovesNothing),
        ("shell secret: typed or from another program, and in no output", Secrets),
        ("shell secret: a secret alone keeps the digits and the period of the profile", KeepsCodes),
        ("shell secret: what cannot be saved", BadSecrets),
        ("shell default: is meant where no id is", Defaults),
        ("shell profiles: whoever does not get the files changes nothing", NoFiles),
        ("shell profiles: a profile without a user name is said before anything is sent", NoUserName),
        ("shell route: which way there is", Routes),
        ("shell route: names", RouteNames),
        ("shell diagnose: without connecting", Diagnoses),
        ("shell diagnose: the clock", ChecksClock),
        ("shell diagnose: the answer of a time server", TimeAnswers),
        ("shell completion: says what the help says", Completes)
    ];

    // MARK: words

    private static void Words()
    {
        foreach (var (line, expected) in new (string, Invocation)[]
        {
            ("rm work -y", new("rm") { Id = "work", Yes = true }),
            ("remove work --force --json", new("rm") { Id = "work", Yes = true, Json = true }),
            ("delete work", new("rm") { Id = "work" }),
            ("add Acme Mail --type code", new("add") { Name = "Acme Mail", Type = "code" }),
            ("add --type=CODE Mail", new("add") { Name = "Mail", Type = "code" }),
            ("add Work --type forti", new("add") { Name = "Work", Type = "other" }),
            ("import work.ovpn --name Work", new("import") { File = "work.ovpn", Name = "Work" }),
            ("import --json work.ovpn", new("import") { File = "work.ovpn", Json = true }),
            ("export work -o x.passtunnel", new("export") { Id = "work", File = "x.passtunnel" }),
            ("export work", new("export") { Id = "work" }),
            ("secret work TOTP", new("secret") { Id = "work", Field = "totp" }),
            ("default", new("default")),
            ("default work --json", new("default") { Id = "work", Json = true }),
            ("route 10.0.0.0/8", new("route") { Target = "10.0.0.0/8" }),
            ("diagnose --check-clock", new("diagnose") { CheckClock = true }),
            ("completion powershell", new("completion")),
            ("help delete", new("help") { Topic = "rm" })
        })
            Same(expected, Invocation.Parse(line.Split(' ')), $"“{line}”");
        var set = Invocation.Parse(["set", "work", "name=Acme = Office", "otp_template=", "--json"]);
        Same("work True name:Acme = Office|otp_template:", $"{set.Id} {set.Json} {string.Join('|', set.Settings.Select(one => $"{one.Key}:{one.Value}"))}", "set");
        // A value that looks like an option stands behind "--".
        Same("name:--x", string.Join('|', Invocation.Parse(["set", "work", "--", "name=--x"]).Settings.Select(one => $"{one.Key}:{one.Value}")), "set --");
    }

    private static void NoSense()
    {
        var world = new World();
        world.Add();
        var before = world.Files.Contents["profiles/work.json"].ToArray();
        foreach (var (line, message, command) in new[]
        {
            ("set", "Missing profile.", "set"),
            ("set work", "Give at least one key=value.", "set"),
            ("set work hunter2", "Argument 2 is not in key=value form.", "set"),
            ("set work name=Lab hunter2", "Argument 3 is not in key=value form.", "set"),
            ("set work =hunter2", "Argument 2 is not in key=value form.", "set"),
            ("add Mail", "Missing --type code.", "add"),
            ("add --type code", "Missing profile name.", "add"),
            ("add Mail --type pptp", "Unknown profile type “pptp” (use code, or “passtunnel import FILE” for a VPN).", "add"),
            ("import", "Missing file.", "import"),
            ("import a b", "“import” does not take that many arguments.", "import"),
            ("export", "Missing profile.", "export"),
            ("rm", "Missing profile.", "rm"),
            ("secret work", "Missing password|totp.", "secret"),
            ("secret work hunter2", "Give password or totp after the profile. The command asks for the secret then: it is never an argument.", "secret"),
            ("secret work password hunter2", "“secret” does not take that many arguments.", "secret"),
            // Where a password can stand, also a word that looks like an option is not repeated.
            ("secret work password -hunter2", "“secret” does not know one of these options.", "secret"),
            ("secret work password --hunter2=hunter2", "“secret” does not know one of these options.", "secret"),
            ("secret work -hunter2", "“secret” does not know one of these options.", "secret"),
            ("secret work password --type hunter2", "“secret” does not know one of these options.", "secret"),
            ("set work -hunter2", "“set” does not know one of these options.", "set"),
            ("set work name=Lab --password=hunter2", "“set” does not know one of these options.", "set"),
            // Everywhere else it helps.
            ("export work --yess", "Unknown option “--yess”.", "export"),
            ("route", "Missing route target.", "route"),
            ("completion", "Missing powershell.", "completion"),
            ("completion zsh", "On Windows there is a completion for PowerShell: “passtunnel completion powershell”.", "completion")
        })
        {
            var words = line.Split(' ');
            var shell = Shell.Start(world, words);
            Same("", shell.Ends(2, line), $"{line}: output");
            var lines = shell.Errors.Split('\n');
            Same($"passtunnel: {message}", lines[0], line);
            That(lines[1].StartsWith($"Usage: passtunnel {command}"), $"{line}: no usage, but {lines[1]}");
            That(!shell.Errors.Contains("hunter2"), $"{line}: what was typed is shown");
        }
        Same("There is no certificate to save on Windows: that of an OpenVPN profile is in its file.", Shell.Start(world, "secret", "work", "certificate", "--json").Fails(2, "invalid_argument"), "certificate");
        That(before.AsSpan().SequenceEqual(world.Files.Contents["profiles/work.json"]) && world.App.Profiles.Count == 1, "something was changed");
    }

    private static void OnlyElsewhere()
    {
        var world = new World();
        foreach (var line in new[] { "pin work", "unpin work", "helper status", "secret-store use-keychain" })
        {
            var words = line.Split(' ');
            var shell = Shell.Start(world, words);
            Same("", shell.Ends(2, line), line);
            That(shell.Errors.StartsWith($"passtunnel: There is no “{words[0]}” on Windows") && shell.Errors.Count(letter => letter == '\n') == 1, $"{line}: {shell.Errors}");
            That(Shell.Start(world, [.. words, "--json"]).Fails(2, "invalid_argument", line).StartsWith("There is no"), $"{line} --json");
            That(Shell.Start(world, "help", words[0]).Ends(0).StartsWith("There is no"), $"help {words[0]}");
        }
    }

    // MARK: set

    internal static ProfileStore Store(World world)
    {
        var store = new ProfileStore(world.Files, world.Protector, World.Library);
        store.Load();
        return store;
    }

    internal static StoredProfile Stored(World world, string id) => Store(world).Find(id) ?? throw new CheckFailed($"no {id}");

    /// What the command says when it has no JSON.
    private static void Set(World world, string id, params string[] settings) => Same("Saved.", Shell.Start(world, ["set", id, .. settings]).Ends(0, string.Join(' ', settings)), "set");

    private static void Sets()
    {
        var world = new World();
        var work = world.Add();
        AccountChecks.Add(world);
        Set(world, "work", "name=Acme Office", "username=bob", "auto_reconnect=true");
        Same(("Acme Office", "bob", true), (work.Name, work.UserName, work.Reconnects), "what the app shows");
        That(world.App.Profiles.Contains(work) && work.HasCode, "it is another one for the app, or without its codes");
        // Of the same thing the last one counts.
        var json = Shell.Start(world, "set", "mail", "username=alice", "username=carol", "digits=8", "--json").Json(0);
        Same(("carol", 8, "mail"), ((string)json["profile"]!["username"]!, (int)json["profile"]!["totp"]!["digits"]!, (string)json["profile"]!["id"]!), "JSON");
        Same(json.ToJsonString(), Shell.Start(world, "show", "mail", "--json").Json(0).ToJsonString(), "as show has it");
        Same("carol", world.Find("Mail").UserName, "the account in the app");
        world.Close();
        Set(world, "work", "name=Lab");
        world.Restart();
        Same("Lab, Mail", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "after a start");
        // The order of the sidebar.
        Set(world, "work", "order=9");
        Same("Mail, Lab", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "in another order");
        Same("mail\nwork", Shell.Start(world, "list", "-q").Ends(0), "list");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
    }

    private static void Values()
    {
        var world = new World();
        world.Add();
        foreach (var (setting, key, stored) in new[]
        {
            ("user=dave", "username", "dave"), ("name=  Lab  ", "name", "Lab"), ("auto_reconnect=yes", "auto_reconnect", "true"), ("auto_reconnect=off", "auto_reconnect", "false"),
            ("otp_delivery=separate", "otp_delivery", "separate"), ("otp_delivery=combined", "otp_delivery", "combined"), ("otp_template={otp}{password}", "otp_template", "{otp}{password}"),
            ("password_mode=keychain", "password_mode", "keychain"), ("otp_mode=totp", "otp_mode", "totp"), ("order=3", "order", "3")
        })
        {
            Set(world, "work", setting);
            Same(stored, Stored(world, "work").Data[key]!.ToString(), setting);
        }
        Set(world, "work", "digits=7", "period=60", "algorithm=sha256");
        Same("""{"algorithm":"sha256","digits":7,"period":60}""", new JsonObject(Stored(world, "work").Data["totp"]!.AsObject().OrderBy(field => field.Key).Select(field => KeyValuePair.Create(field.Key, field.Value?.DeepClone()))).ToJsonString(), "the codes");
        That(world.Find("Lab").HasCode, "the app has no codes any more");
    }

    private static void Refused()
    {
        var world = new World();
        world.Add();
        AccountChecks.Add(world);
        world.Add("Printer", secret: null, text: Profile.Replace("auth-user-pass\n", ""));
        var before = world.Files.Copy().Contents;
        foreach (var (id, setting, message) in new[]
        {
            ("work", "digits=hunter2", "The value for “digits” is not valid: 6, 7 or 8."),
            ("work", "period=0", "The value for “period” is not valid: 1 to 600 seconds."),
            ("work", "password=hunter2", "Unknown key “password”."),
            ("work", "password_mode=hunter2", "The value for “password_mode” is not valid: keychain or ask."),
            ("work", "password_mode=none", "The server of “work” wants a password, as its file says: password_mode can be keychain or ask."),
            ("work", "otp_template=hunter2", "The value for “otp_template” is not valid: it needs {password} and {otp}, such as {password}{otp}."),
            ("work", "auto_reconnect=hunter2", "The value for “auto_reconnect” is not valid: true or false."),
            ("work", "name= ", "A name cannot be empty."),
            ("work", "name=a\nb", "A name cannot have line breaks or other control characters."),
            ("work", "name=" + new string('x', 101), "A name can have 100 characters at most."),
            ("work", "username=", "A VPN with a sign-in needs a user name."),
            ("work", "username=a\u001bb", "A user name cannot have line breaks or other control characters."),
            ("work", "pinned=true", "“pinned” cannot be set on Windows: PassTunnel does nothing with it here."),
            ("work", "require_auth=connect", "The value for “require_auth” is not valid on Windows: always or off. A code is as protected as the password here."),
            ("mail", "auto_reconnect=true", "An account has no “auto_reconnect”."),
            ("mail", "password_mode=ask", "The value for “password_mode” is not valid: keychain or none."),
            ("printer", "password_mode=ask", "“printer” signs in with its certificate alone, as its file says. There is no password and no code."),
            ("printer", "otp_mode=ask", "“printer” signs in with its certificate alone, as its file says. There is no password and no code.")
        })
        {
            Same(message, Shell.Start(world, "set", id, setting, "--json").Fails(2, "invalid_argument", setting), $"{id} {setting}");
            // All or nothing.
            var shell = Shell.Start(world, "set", id, "order=5", setting);
            Same("", shell.Ends(2, setting), "output");
            That(!shell.Errors.Contains("hunter2") && shell.Errors.StartsWith("passtunnel: "), $"{setting}: {shell.Errors}");
        }
        // An account can be without them.
        Set(world, "printer", "username=", "password_mode=none", "otp_mode=none");
        Same("Profile “nope” was not found. “passtunnel list” shows the ids.", Shell.Start(world, "set", "nope", "name=x", "--json").Fails(3, "profile_not_found"), "another id");
        foreach (var name in before.Keys.Where(name => name != "profiles/printer.json")) That(before[name].AsSpan().SequenceEqual(world.Files.Contents[name]), $"{name} was changed");
    }

    /// What a command has taken has to be there for the next one, whatever it was. What it refuses changes nothing.
    private static void StaysReadable()
    {
        var world = new World();
        world.Add();
        AccountChecks.Add(world);
        var numbers = new[]
        {
            "0", "-1", "1", "5", "6", "8", "9", "10", "600", "601", "2147483647", "2147483648", "-2147483648", "-2147483649", "4294967296", "9223372036854775807", "9223372036854775808",
            "99999999999999999999999", "1e3", "1.0", "+7", " 7 ", "0x10", "\u0667", "", "NaN"
        };
        var texts = new[]
        {
            new string('x', 100_000), "\ud800", "x\udc00y", "\uffff\ufffe", "a\0b", "\u202eabc", "\ufeff", "\\\"{}[]", "null", "true", "false", "{password}{otp}", "{otp}{password}{otp}", "{password}\ud800{otp}",
            "{password}" + new string('y', 100_000) + "{otp}", "{password}\n{otp}", "ask", "none", "keychain", "totp", "separate", "combined", "sha1", "sha512", "md5"
        };
        var (taken, refused) = (0, 0);
        foreach (var id in new[] { "work", "mail" })
            foreach (var key in Runner.Settable)
                foreach (var value in numbers.Concat(texts))
                {
                    var files = world.Files.Copy();
                    var what = $"{id} {key}={value[..Math.Min(value.Length, 30)]}";
                    var shell = Shell.Start(world, "set", id, $"{key}={value}");
                    That(shell.IsOver, $"{what}: it is not over");
                    if (shell.Exit == 0) taken++;
                    else
                    {
                        refused++;
                        Same(2, shell.Exit, $"{what}: {shell.Errors}");
                        That(files.Contents[$"profiles/{id}.json"].AsSpan().SequenceEqual(world.Files.Contents[$"profiles/{id}.json"]), $"{what}: it was refused, and something has changed");
                    }
                    // As the next command, and the next start of the app.
                    var store = Store(world);
                    Same((2, 0), (store.All.Count, store.Damaged.Count), $"{what}: the profiles");
                    That(world.App.Profiles.Count == 2 && world.App.Damaged.Count == 0, $"{what}: the open app");
                    if (shell.Exit == 0 && key == "order") Same(int.Parse(value), store.Find(id)!.Order, what);
                    // From the same start each time.
                    world.Files.Contents[$"profiles/{id}.json"] = files.Contents[$"profiles/{id}.json"];
                }
        That(taken > 100 && refused > 100, $"taken: {taken}, refused: {refused}");
        Same("The value for “order” is not valid: a whole number from -2147483648 to 2147483647.", Shell.Start(world, "set", "work", "order=2147483648", "--json").Fails(2, "invalid_argument"), "order");

        // Whatever there may be one day that the rules let through: it is read before it is written.
        var before = world.Files.Contents["profiles/work.json"];
        try
        {
            Store(world).Change(Stored(world, "work"), new ProfileChange { Fields = [("order", "2147483648")] });
            That(false, "it was written");
        }
        catch (RefusedInput e) { Same("unreadable_profile", e.Kind, "why"); }
        That(before.AsSpan().SequenceEqual(world.Files.Contents["profiles/work.json"]), "it was written");
    }

    private static void ToAsk()
    {
        var world = new World();
        var work = world.Add();
        AccountChecks.Add(world);
        Set(world, "work", "auto_reconnect=true");
        var shell = Shell.Start(world, "set", "work", "password_mode=ask", "otp_mode=ask");
        Same("Saved.", shell.Ends(0), "set");
        Same("The saved password was deleted.\nThe saved TOTP secret was deleted.\nauto_reconnect is off now: nobody would be there to answer.\n", shell.Errors, "what it says");
        That(work is { AsksPassword: true, AsksCode: true, Reconnects: false } && Stored(world, "work") is { Password: null, CodeSecret: null }, "still saved");
        Same("No password is saved for “work”. “passtunnel secret work password” saves one, and changes this too.",
            Shell.Start(world, "set", "work", "password_mode=keychain", "--json").Fails(2, "invalid_argument"), "back without one");
        That(Shell.Start(world, "set", "work", "auto_reconnect=true", "--json").Fails(2, "invalid_argument").Contains("asks for something at each connect"), "with nobody to answer");
        Shell.Start(world, "set", "mail", "password_mode=none", "otp_mode=none", "--json").Json(0);
        That(Stored(world, "mail") is { Password: null, CodeSecret: null, HasCodes: false }, "the account still has them");
        That(!world.Find("Mail").HasCode, "the app still shows codes");
    }

    private static EditState Edit(World world, ProfileState profile)
    {
        world.App.StartEdit(profile);
        return (EditState)world.App.Dialog!;
    }

    private static void WithEditor()
    {
        var world = new World();
        var work = world.Add();
        var edit = Edit(world, work);
        edit.Name = "Acme Office";
        Set(world, "work", "username=bob", "digits=8", "auto_reconnect=true");
        That(world.App.Dialog == edit && edit.Name == "Acme Office", "the editor is gone, or what was typed in it");
        edit.Save.Execute(null);
        world.Loop.Settle();
        That(world.App.Dialog == null, $"not saved: {edit.Problem}");
        var stored = Stored(world, "work");
        Same(("Acme Office", "bob", 8, true), (stored.Name, stored.UserName, (int)stored.Data["totp"]!["digits"]!, stored.Reconnects), "both");
        Same(("Acme Office", "bob"), (work.Name, work.UserName), "in the app");
        // Of the same thing, whoever saves last.
        edit = Edit(world, work);
        edit.UserName = "carol";
        Set(world, "work", "username=dave");
        edit.Save.Execute(null);
        world.Loop.Settle();
        Same("carol", Stored(world, "work").UserName, "of the same thing");
        // An app that has not heard: the command could not tell it.
        edit = Edit(world, work);
        edit.Name = "Lab";
        Store(world).Change(Stored(world, "work"), new ProfileChange { UserName = "erin" });
        edit.Save.Execute(null);
        world.Loop.Settle();
        Same(("Lab", "erin"), (Stored(world, "work").Name, Stored(world, "work").UserName), "an app that has not heard");
        // An account.
        var mail = AccountChecks.Add(world);
        world.App.StartEdit(mail);
        var account = (AccountState)world.App.Dialog!;
        account.Name = "Acme Mail";
        Set(world, "mail", "username=bob");
        account.Save.Execute(null);
        world.Loop.Settle();
        Same(("Acme Mail", "bob"), (Stored(world, "mail").Name, Stored(world, "mail").UserName), "an account");
    }

    private static void WhileConnected()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Pass(3);
        Set(world, "work", "username=bob", "name=Lab");
        world.Pass(3);
        That(work.IsUp && work.Name == "Lab" && world.Service.Sessions.Count == 1, $"it is {work.Connection}");
        Same("bob", work.UserName, "what the app shows");
        Shell.Start(world, "disconnect", "work").Ends(0);
        world.Pass(30);
        world.Connect(work);
        Same("alice bob", string.Join(' ', world.Service.Connects.Select(asked => asked.UserName)), "who signs in");
    }

    private static void WhileWaiting()
    {
        var world = new World();
        var work = world.Add();
        ReconnectChecks.Switch(world, work, true);
        world.Connect(work);
        world.Pass(5);
        world.Service.End("work");
        world.Pass(3);
        That(work.Connection is Connection.Reconnecting or Connection.Connecting, $"it does not wait, but is {work.Connection}");
        Set(world, "work", "username=bob");
        world.Pass(90);
        That(work.IsUp, $"it did not come back: {work.Connection}");
        Same("alice bob", string.Join(' ', world.Service.Connects.Select(asked => asked.UserName)), "who signs in");
        // The same in the last moment before the sign-in, and the app hears nothing of it.
        world.Service.End("work");
        var changed = 0;
        world.Service.AnswersStatus = () =>
        {
            if (work.Connection is Connection.Connecting && changed++ == 0) Store(world).Change(Stored(world, "work"), new ProfileChange { UserName = "carol" });
            return Task.FromResult(world.Service.Status);
        };
        world.Pass(120);
        world.Service.AnswersStatus = null;
        That(changed > 0 && work.IsUp, $"changed {changed} times, and is {work.Connection}");
        Same("alice bob carol", string.Join(' ', world.Service.Connects.Select(asked => asked.UserName)), "who signs in after a change in the last moment");
        Same("carol", work.UserName, "the user name in the app");

        // One that somebody turns off does not come back.
        world.Service.End("work");
        world.Pass(3);
        Set(world, "work", "auto_reconnect=false");
        world.Pass(120);
        Same(3, world.Service.Connects.Count(), "tries after it was turned off");
    }

    // MARK: add, import and export

    private static void Adds()
    {
        var world = new World();
        var shell = Shell.Start(world, "add", "Acme", "Mail", "--type", "code");
        Same("Created “Acme Mail” (acme-mail).", shell.Ends(0), "add");
        That(shell.Errors.Contains("passtunnel secret acme-mail password") && shell.Errors.Contains("passtunnel secret acme-mail totp"), $"no way on: {shell.Errors}");
        That(world.Find("Acme Mail").IsAccount, "not in the app");
        Same("""{"auto_reconnect":false,"id":"acme-mail-2","is_default":false,"name":"Acme Mail","otp_mode":"none","password_mode":"none","type":"code","username":""}""",
            Shell.Start(world, "add", "Acme Mail", "--type", "code", "--json").Json(0).ToJsonString(), "a second one");
        Same("PassTunnel for Windows connects OpenVPN only. Nothing was created.", Shell.Start(world, "add", "Work", "--type", "anyconnect", "--json").Fails(1, "config_invalid"), "another VPN");
        That(Shell.Start(world, "add", "Work", "--type", "openvpn", "--json").Fails(2, "invalid_argument").Contains("passtunnel import FILE"), "a VPN");
        Same("A name can have 100 characters at most.", Shell.Start(world, "add", new string('x', 101), "--type", "code", "--json").Fails(2, "invalid_argument"), "a long name");
        Same(2, world.App.Profiles.Count, "profiles");
    }

    private static void Imports()
    {
        var world = new World();
        var path = Write("Acme Office.ovpn", Profile + "register-dns\n");
        var shell = Shell.Start(world, "import", path);
        Same("Imported “Acme Office” as acme-office.", shell.Ends(0), "import");
        Same("""
            Skipped lines:
              line 6: script-security 2
              line 7: up /etc/openvpn/update-dns
              line 18: register-dns
            Next: passtunnel set acme-office username=alice
            The password is asked for at each connect. To save it: passtunnel secret acme-office password

            """.ReplaceLineEndings("\n"), shell.Errors, "what it says");
        var office = world.Find("Acme Office");
        That(office is { AsksPassword: true, AsksCode: false, IsUserNameMissing: true }, "it is not asked for");
        var config = Store(world).Config(Stored(world, "acme-office"));
        That(Encoding.UTF8.GetString(config).Contains(KeyText), "without its key");
        SecretBytes.Wipe(config);

        var json = Shell.Start(world, "import", path, "--name", "Lab", "--json").Json(0);
        Same("lab Lab ask none openvpn", $"{json["id"]} {json["name"]} {json["password_mode"]} {json["otp_mode"]} {json["type"]}", "JSON");
        Same("6 script-security|7 up|18 register-dns", string.Join('|', json["skipped"]!.AsArray().Select(line => $"{line!["line"]} {line["directive"]}")), "skipped");
        Same("windows", (string?)json["skipped"]![2]!["reason"], "why");

        // What the file has is saved, and leaves the configuration.
        var with = Write("With.ovpn", Profile.Replace("auth-user-pass\n", $"<auth-user-pass>\nalice\n{Password}\n</auth-user-pass>\n"));
        shell = Shell.Start(world, "import", with);
        Same("Imported “With” as with.", shell.Ends(0), "with a password");
        That(!shell.Errors.Contains("Next:") && shell.Errors.Contains("moved to the profile"), shell.Errors);
        That(world.Find("With") is { AsksPassword: false, UserName: "alice" }, "not saved");
        world.Connect(world.Find("With"));
        Same(Password, world.Service.Connects.Single().Secret, "what is sent");

        // With a certificate alone there is nothing to ask.
        shell = Shell.Start(world, "import", Write("Printer.ovpn", Profile.Replace("auth-user-pass\n", "")));
        That(shell.Ends(0).Contains("printer") && !shell.Errors.Contains("password"), shell.Errors);
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
    }

    private static void RefusesFiles()
    {
        var world = new World();
        foreach (var (path, code, part) in new[]
        {
            (Path.Combine(Folder, "nope.ovpn"), "file_error", "There is no file"),
            (Folder, "file_error", "There is no file"),
            (Write("empty.ovpn", ""), "config_invalid", "not an OpenVPN profile"),
            (Write("text.ovpn", [0xff, 0xfe, 0xfd]), "config_invalid", "not a text file"),
            (Write("large.ovpn", new string('#', 2 * 1024 * 1024)), "config_invalid", "too large"),
            (Write("without-a-key.ovpn", Profile + "tls-auth gone.key 1\n"), "config_invalid", "gone.key"),
            (Write("odd.passtunnel", "{\"hello\": 1}"), "config_invalid", "not a profile that PassTunnel has exported"),
            (Write("odd2.passtunnel", Profile), "config_invalid", "not a profile that PassTunnel has exported"),
            (Write("other.passtunnel", """{"passtunnel_profile":1,"profile":{"name":"Work","type":"fortigate","host":"vpn.example.com"}}"""), "config_invalid", "another VPN type"),
            (Write("bare.passtunnel", """{"passtunnel_profile":1,"profile":{"name":"Work","type":"openvpn"}}"""), "config_invalid", "is not in this file")
        })
        {
            var message = Shell.Start(world, "import", path, "--json").Fails(1, code, path);
            That(message.Contains(part), $"{Path.GetFileName(path)}: {message}");
            That(Shell.Start(world, "import", path).Errors.Count(letter => letter == '\n') == 1, $"{Path.GetFileName(path)}: more than a line");
        }
        Same(0, world.App.Profiles.Count, "profiles");
        That(!world.Files.Contents.Keys.Any(name => name.StartsWith("profiles/")), "something was written");
    }

    private static void Outside()
    {
        var world = new World();
        Directory.CreateDirectory(Path.Combine(Folder, "outside"));
        File.WriteAllText(Path.Combine(Folder, "outside", "ta.key"), "of somebody else");
        Directory.CreateDirectory(Path.Combine(Folder, "inner"));
        var path = Write(Path.Combine("inner", "Outside.ovpn"), Profile + $"tls-auth \"{Path.Combine(Folder, "outside", "ta.key").Replace("\\", "\\\\")}\" 1\n");
        That(Shell.Start(world, "import", path, "--json").Fails(4, "input_required").Contains("from another folder"), "with nobody to ask");
        That(new Shell(world) { CanAsk = true }.Run("import", path, "--no-input").Errors.Contains("Import it in a terminal"), "--no-input");
        foreach (var answer in new[] { "", "n", "hunter2" })
        {
            var shell = new Shell(world) { CanAsk = true, Answers = { ["Import it? [y/N] "] = answer } }.Run("import", path);
            Same("", shell.Ends(4, answer), "output");
            That(shell.Errors.EndsWith("passtunnel: Nothing was imported.\n") && shell.Shown.Count == 1, shell.Errors);
        }
        Same(0, world.App.Profiles.Count, "profiles");
        Same("Imported “Outside” as outside.", new Shell(world) { CanAsk = true, Answers = { ["Import it? [y/N] "] = "y" } }.Run("import", path).Ends(0), "with an answer");
    }

    private static void ImportsAndConnects()
    {
        var world = new World();
        world.Add("Lab");
        world.Connect(world.Find("Lab"));
        // Neither of the two is heard before the app has seen the connection.
        Set(world, "lab", "name=Lab");
        var quiet = new Shell(world) { HearsAfter = 60, CanAsk = true, Answers = { ["Password: "] = Password } };
        new Shell(world) { HearsAfter = 60 }.Run("import", Write("Work.ovpn", Profile));
        new Shell(world) { HearsAfter = 60 }.Run("set", "work", "username=alice");
        quiet.Run("connect", "work");
        world.Pass(20);
        That(world.Find("Work").IsUp, $"the app does not show it, but {world.Find("Work").Connection}");
        world.Pass(120);
        quiet.Ends(0);
        That(world.Service.Sessions.Count == 2 && !world.Service.Ops.Contains("disconnect"), $"the app ended it: {string.Join(' ', world.Service.Ops)}");
        That(world.Find("Work").IsUp, $"the app does not show it, but {world.Find("Work").Connection}");
    }

    private static void Exports()
    {
        var world = new World();
        world.Add();
        Set(world, "work", "digits=8", "auto_reconnect=true", "otp_template={otp}{password}");
        var path = Path.Combine(Folder, "out.passtunnel");
        Same($"Exported to {path}", Shell.Start(world, "export", "work", "-o", path).Ends(0), "export");
        var file = File.ReadAllText(path);
        foreach (var part in new[] { Password, Secret, "alice" }) That(!file.Contains(part) && !file.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(part))[..8]), $"{part} is in the file");
        That(Encoding.UTF8.GetString(Convert.FromBase64String((string)JsonNode.Parse(file)!["files"]!["config.ovpn"]!)).Contains(KeyText), "the VPN cannot be used without its key");
        Same(new JsonObject { ["id"] = "work", ["path"] = path }.ToJsonString(), Shell.Start(world, "export", "work", "-o", path, "--json").Json(0).ToJsonString(), "over the one that is there");

        var shell = Shell.Start(world, "import", path, "--name", "Lab");
        Same("Imported “Lab” as lab.", shell.Ends(0), "import");
        var (before, after) = (Stored(world, "work"), Stored(world, "lab"));
        foreach (var key in new[] { "type", "otp_template", "otp_delivery", "config_source_name" }) Same($"{before.Data[key]}", $"{after.Data[key]}", key);
        Same("8 ask ask", $"{after.Data["totp"]!["digits"]} {after.Data["password_mode"]} {after.Data["otp_mode"]}", "what is asked for");
        That(shell.Errors.Contains("passtunnel secret lab password") && shell.Errors.Contains("passtunnel secret lab totp") && shell.Errors.Contains("username=alice"), shell.Errors);

        // The import takes them out of the configuration. Whatever is still in there, from wherever, does not go to somebody else.
        var stored = JsonNode.Parse(world.Files.Contents["profiles/work.json"])!;
        var inside = Encoding.UTF8.GetBytes(Profile.Replace("auth-user-pass\n", $"<auth-user-pass>\nalice\n{Password}\n</auth-user-pass>\n"));
        stored["config"] = Convert.ToBase64String(world.Protector.Protect(inside, "configuration"));
        world.Files.Contents["profiles/work.json"] = Encoding.UTF8.GetBytes(stored.ToJsonString());
        Shell.Start(world, "export", "work", "-o", path).Ends(0);
        var config = Encoding.UTF8.GetString(Convert.FromBase64String((string)JsonNode.Parse(File.ReadAllText(path))!["files"]!["config.ovpn"]!));
        That(config.Contains(KeyText) && !config.Contains(Password) && !config.Contains("alice"), "what the configuration had for the sign-in is in the file");

        AccountChecks.Add(world);
        Shell.Start(world, "export", "mail", "-o", path).Ends(0);
        That(!File.ReadAllText(path).Contains("alice"), "the user name is in it");
        Shell.Start(world, "import", path, "--name", "Post").Ends(0);
        That(Stored(world, "post").IsAccount, "no account");
        That(Shell.Start(world, "export", "mail", "-o", Path.Combine(Folder, "nope", "x"), "--json").Fails(1, "file_error").Contains("could not be written"), "nowhere to write");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        var other = new World(world.Files, new FakeProtector("bob"));
        Shell.Start(other, "export", "work", "-o", path, "--json").Fails(1, "keychain_error");
    }

    private static void ExportsPrivately()
    {
        var world = new World();
        world.Add();
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "export")).FullName;
        var path = Path.Combine(folder, "work.passtunnel");
        // There is one already that everybody can read. On Windows `WindowsChecks` looks at the rights.
        File.WriteAllText(path, "before");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, (UnixFileMode)0b110_100_100);
        foreach (var isNew in new[] { false, true })
        {
            if (isNew) File.Delete(path);
            var shell = Shell.Start(world, "export", "work", "-o", path);
            shell.Ends(0);
            Same("Keep it to yourself: the private key of the VPN is in it.\n", shell.Errors, "what it says");
            if (!OperatingSystem.IsWindows()) Same((UnixFileMode)0b110_000_000, File.GetUnixFileMode(path), $"new: {isNew}, who can read it");
            That(File.ReadAllText(path).Contains("passtunnel_profile"), "it is not a whole one");
            Same("work.passtunnel", string.Join(' ', Directory.GetFiles(folder).Select(Path.GetFileName)), "files");
        }
        // It cannot take that place: then nothing of it stays, and what was there does.
        var taken = Directory.CreateDirectory(Path.Combine(folder, "taken")).FullName;
        File.WriteAllText(Path.Combine(taken, "own.txt"), "own");
        That(Shell.Start(world, "export", "work", "-o", taken, "--json").Fails(1, "file_error").Contains("could not be written"), "over a folder");
        Same("own.txt taken work.passtunnel", string.Join(' ', Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order()), "what is there");
        // An account has no key.
        AccountChecks.Add(world);
        var account = Shell.Start(world, "export", "mail", "-o", path);
        account.Ends(0);
        Same("", account.Errors, "of an account");
        Directory.Delete(folder, recursive: true);
    }

    /// Somebody else has made the file.
    private static void ImportStaysReadable()
    {
        var world = new World();
        var values = new JsonNode?[]
        {
            null, true, 0, -1, 5, 8, 11, 601, 2147483647, 2147483648, -2147483649, long.MaxValue, 1e300, 0.5, "", "x", "\ufeff", "2147483648", new string('x', 100_000), new JsonArray(1), new JsonObject { ["digits"] = 1 }
        };
        var (taken, refused) = (0, 0);
        foreach (var key in Runner.Settable.Concat(["id", "type", "totp", "config_source_name", "health_host", "mark", "set_routes", "server", "order_"]))
            foreach (var value in values)
            {
                var settings = new JsonObject { ["name"] = "Work", ["type"] = "openvpn", ["otp_mode"] = "totp", ["totp"] = new JsonObject { ["digits"] = 6, ["period"] = 30, ["algorithm"] = "sha1" } };
                if (key is "digits" or "period" or "algorithm") settings["totp"]![key] = value?.DeepClone();
                else settings[key] = value?.DeepClone();
                var share = new JsonObject
                {
                    ["passtunnel_profile"] = 1, ["profile"] = settings, ["files"] = new JsonObject { ["config.ovpn"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Profile)) }
                };
                var text = value?.ToJsonString() ?? "null";
                var what = $"{key}: {text[..Math.Min(text.Length, 30)]}";
                var shell = Shell.Start(world, "import", Write("odd.passtunnel", share.ToJsonString()));
                That(shell.IsOver, $"{what}: it is not over");
                if (shell.Exit == 0) taken++;
                else
                {
                    refused++;
                    Same(1, shell.Exit, $"{what}: {shell.Errors}");
                }
                var store = Store(world);
                Same((shell.Exit == 0 ? 1 : 0, 0), (store.All.Count, store.Damaged.Count), $"{what}: the profiles");
                if (store.All.SingleOrDefault() is not { } made) continue;
                That(made.Order == 0 && made.Mark is { Length: 32 }, $"{what}: it has brought its place or its mark");
                Shell.Start(world, "rm", made.Id, "-y").Ends(0);
            }
        That(taken > 20 && refused > 20, $"taken: {taken}, refused: {refused}");
    }

    private static void FromMac()
    {
        var world = new World();
        var share = new JsonObject
        {
            ["passtunnel_profile"] = 1,
            ["files"] = new JsonObject { ["config.ovpn"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Profile)) },
            ["profile"] = new JsonObject
            {
                ["name"] = "Acme\u202e", ["type"] = "openvpn", ["otp_mode"] = "totp", ["require_auth"] = "connect", ["health_host"] = "10.0.0.5", ["set_routes"] = false,
                ["totp"] = new JsonObject { ["digits"] = 6, ["period"] = 60, ["algorithm"] = "sha1" }
            }
        };
        // By what is in it, whatever it is called.
        var shell = Shell.Start(world, "import", Write("mac.txt", share.ToJsonString()));
        Same("Imported “Acme” as acme.", shell.Ends(0), "import");
        That(shell.Errors.StartsWith("The file has settings that PassTunnel does not use on Windows: health_host, set_routes.\n") && shell.Errors.Contains("passtunnel set acme require_auth=always"), shell.Errors);
        Same("60 ask", $"{Stored(world, "acme").Data["totp"]!["period"]} {Stored(world, "acme").Data["otp_mode"]}", "codes");
    }

    private static void TakesNothing()
    {
        var world = new World();
        var own = Write("own.txt", "something of this user");
        // Beside it and by its whole path. There is a person who would agree to everything.
        foreach (var name in new[] { "own.txt", own })
        {
            var share = new JsonObject
            {
                ["passtunnel_profile"] = 1, ["profile"] = new JsonObject { ["name"] = "Work", ["type"] = "openvpn" },
                ["files"] = new JsonObject { ["config.ovpn"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Profile + $"tls-auth \"{name.Replace("\\", "\\\\")}\" 1\n")) }
            };
            var shell = new Shell(world) { CanAsk = true, Answers = { ["Import it? [y/N] "] = "y" } }.Run("import", Write("share.passtunnel", share.ToJsonString()));
            Same("", shell.Ends(1, name), $"{name}: output");
            That(shell.Errors.Contains("tls-auth") && !shell.Errors.Contains("something of this user"), $"{name}: {shell.Errors}");
            Same(0, world.App.Profiles.Count, $"{name}: profiles");
        }
    }

    // MARK: rm

    private const string Question = "Delete “Work” and its saved password and secret? [y/N] ";

    private static void Removes()
    {
        var world = new World();
        world.Add();
        world.Add("Lab");
        world.Connect(world.Find("Work"));
        world.Pass(3);
        world.Disconnect(world.Find("Work"));
        Shell.Start(world, "default", "work").Ends(0);
        That(world.Files.Contents.ContainsKey("activity/work.jsonl"), "no log");
        Same("Deleting asks for a confirmation. Add --yes to delete without asking.", Shell.Start(world, "rm", "work", "--json").Fails(4, "input_required"), "with nobody to ask");
        new Shell(world) { CanAsk = true }.Run("rm", "work", "--no-input").Ends(4);
        var shell = new Shell(world) { CanAsk = true, Answers = { [Question] = "no" } }.Run("rm", "work");
        Same("", shell.Ends(4), "no");
        That(shell.Errors.EndsWith("passtunnel: Nothing was deleted.\n") && shell.Shown.SequenceEqual([Question]), shell.Errors);
        Shell waits = new Shell(world) { CanAsk = true }.Run("rm", "work");
        That(!waits.IsOver, "it did not wait for an answer");
        waits.Cancel().Ends(130);
        Same(2, world.App.Profiles.Count, "profiles before");

        Same("Deleted “Work”.", new Shell(world) { CanAsk = true, Answers = { [Question] = " Yes " } }.Run("rm", "work").Ends(0), "yes");
        Same("Lab", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "what the app shows");
        That(!world.Files.Contents.Keys.Any(name => name.Contains("/work.")) && !world.Files.Contents.ContainsKey("default.json"), $"left: {string.Join(' ', world.Files.Contents.Keys)}");
        Same("""{"deleted":true,"id":"lab"}""", Shell.Start(world, "delete", "lab", "-y", "--json").Json(0).ToJsonString(), "JSON");
        Same(0, world.App.Profiles.Count, "profiles after");
        Shell.Start(world, "rm", "lab", "-y", "--json").Fails(3, "profile_not_found");
    }

    private static void RemovesConnected()
    {
        foreach (var isOpen in new[] { true, false })
        {
            var world = new World();
            var (work, lab) = (world.Add(), world.Add("Lab"));
            world.Connect(work);
            world.Pass(31);
            world.Connect(lab);
            world.Pass(3);
            if (!isOpen) world.Close();
            Same("Deleted “Work”.", Shell.Start(world, "rm", "work", "-y").Ends(0), $"open: {isOpen}");
            Same("lab", string.Join(' ', world.Service.Sessions.Select(session => session.ProfileId)), "what is connected");
            world.Pass(60);
            if (!isOpen) world.Restart();
            Same("Lab", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "what the app shows");
            That(world.Service.Of("work") == null && world.Service.Of("lab") != null, "it came back, or the other one is gone");
            That(!world.Files.Contents.ContainsKey("activity/work.jsonl"), "the log came back");
        }

        // Somebody else had read the profile a moment before, and connects it just as its file goes.
        var late = new World();
        late.Add();
        late.Close();
        late.Files.Fails = name =>
        {
            if (name == "profiles/work.json" && late.Service.Of("work") == null) late.Service.Put(FakeService.Connected with { ProfileId = "work" });
            return false;
        };
        Shell.Start(late, "rm", "work", "-y").Ends(0);
        That(!late.Files.Contents.ContainsKey("profiles/work.json") && late.Service.Of("work") == null, "a connection without a profile is left");
    }

    private static void RemovesInUse()
    {
        // In the editor.
        var world = new World();
        var (work, lab) = (world.Add(), world.Add("Lab"));
        Edit(world, work).Name = "Office";
        Shell.Start(world, "rm", "work", "-y").Ends(0);
        That(world.App.Dialog == null && !world.App.Profiles.Contains(work), "the editor of a deleted profile stays");
        var other = Edit(world, lab);
        Store(world).Delete(Stored(world, "lab"), new Networks(world.Files), new ActivityLog(world.Files, world.Time));
        other.Name = "Office";
        other.Save.Execute(null);
        world.Loop.Settle();
        That(!world.Files.Contents.ContainsKey("profiles/lab.json") && other.Problem == Texts.ProfileGone, $"it came back: {other.Problem}");

        // The app waits for the next code with it.
        world = new World();
        work = world.Add();
        world.Connect(work);
        world.Pass(1);
        world.Disconnect(work);
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode && world.Service.Connects.Count() == 1, $"it does not wait: {work.Connection}");
        Shell.Start(world, "rm", "work", "-y").Ends(0);
        world.Pass(60);
        Same(1, world.Service.Connects.Count(), "sign-ins of a deleted profile");

        // The same, but the app hears nothing of it.
        world = new World();
        work = world.Add();
        world.Connect(work);
        world.Pass(1);
        world.Disconnect(work);
        world.Connect(work);
        That(work.Connection is Connection.WaitingForCode, $"it does not wait: {work.Connection}");
        Store(world).Delete(Stored(world, "work"), new Networks(world.Files), new ActivityLog(world.Files, world.Time));
        world.Pass(60);
        Same(1, world.Service.Connects.Count(), "sign-ins of a profile that is gone");
        Same(Texts.ProfileGone, Failed(work).Reason, "why");

        // So does a command.
        world = new World();
        work = world.Add();
        world.Connect(work);
        world.Pass(1);
        world.Disconnect(work);
        world.Close();
        var connecting = Shell.Start(world, "connect", "work", "--json");
        That(!connecting.IsOver, "it does not wait");
        Shell.Start(world, "rm", "work", "-y").Ends(0);
        world.Pass(60);
        connecting.Fails(3, "profile_not_found");
        Same(1, world.Service.Connects.Count(), "sign-ins of a deleted profile");
    }

    private static void RemovesNothing()
    {
        var world = new World();
        world.Add();
        foreach (var state in new ServiceState?[] { ServiceState.NoAccess, null })
        {
            world.Service.Fail(state);
            Shell.Start(world, "rm", "work", "-y", "--json").Fails(5, "helper_unavailable", $"{state}");
            That(world.Files.Contents.ContainsKey("profiles/work.json"), $"{state}: deleted all the same");
        }
        // Then there is no connection.
        foreach (var state in new[] { ServiceState.NotInstalled, ServiceState.NotRunning })
        {
            world.Service.Fail(state);
            if (!world.App.Profiles.Any()) world.Add();
            Shell.Start(world, "rm", "work", "-y").Ends(0, $"{state}");
            That(!world.Files.Contents.ContainsKey("profiles/work.json"), $"{state}: still there");
        }
        // An account has nothing to do with the service.
        world.Service.Fail(ServiceState.NoAccess);
        AccountChecks.Add(world);
        Shell.Start(world, "rm", "mail", "-y").Ends(0);
        // A damaged one stays: there is a password in it that somebody may want back.
        world.Files.Contents["profiles/lab.json"] = [1];
        Shell.Start(world, "rm", "lab", "-y", "--json").Fails(1, "config_invalid");
        That(world.Files.Contents.ContainsKey("profiles/lab.json"), "a damaged file was deleted");
    }

    // MARK: secret

    private static Shell Gives(World world, string input) => new(world) { Input = Encoding.UTF8.GetBytes(input) };

    private static void Secrets()
    {
        const string other = "Tr0ub4dor & 3";
        var world = new World();
        Shell.Start(world, "import", Write("Work.ovpn", Profile), "--name", "Work").Ends(0);
        Set(world, "work", "username=alice");
        var work = world.Find("Work");
        var shell = new Shell(world) { CanAsk = true, Answers = { ["Password for Work: "] = other } }.Run("secret", "work", "password");
        Same("Password saved, encrypted by Windows for this user.", shell.Ends(0), "typed");
        That(shell.Shown.Count == 0 && shell.Errors.Contains("no longer asked for") && !(shell.Output + shell.Errors).Contains(other), shell.Errors);
        That(!work.AsksPassword, "the app still asks");
        world.Connect(work);
        Same(other, world.Service.Connects.Last().Secret, "what is sent");
        world.Disconnect(work);

        // What PowerShell and cmd put before and behind it is not in it.
        foreach (var input in new[] { Password, Password + "\r\n", "\uFEFF" + Password + "\n" })
        {
            Same("""{"id":"work","saved":true,"secret":"password"}""", Gives(world, input).Run("secret", "work", "password", "--json").Json(0).ToJsonString(), "JSON");
            world.Connect(work);
            Same(Password, world.Service.Connects.Last().Secret, "what is sent");
            world.Disconnect(work);
        }
        // Windows PowerShell has made these out of other letters, or they are meant. Nobody can tell, so it is saved, and said.
        shell = Gives(world, "Ab1??????x\r\n").Run("secret", "work", "password");
        Same("Password saved, encrypted by Windows for this user.", shell.Ends(0), "with question marks");
        That(shell.Errors.Contains("passtunnel help secret") && !shell.Errors.Contains("Ab1"), shell.Errors);
        shell = Gives(world, "Ab1ğüşıöçx").Run("secret", "work", "password");
        That(shell.Ends(0) != "" && !shell.Errors.Contains("PowerShell"), "letters that came as they are");
        world.Connect(work);
        Same("Ab1ğüşıöçx", world.Service.Connects.Last().Secret, "what is sent");
        world.Disconnect(work);
        shell = new Shell(world) { CanAsk = true, Answers = { ["Password for Work: "] = "what?" } }.Run("secret", "work", "password");
        That(shell.Ends(0) != "" && !shell.Errors.Contains("PowerShell"), "typed, with a question mark");
        Gives(world, Password).Run("secret", "work", "password").Ends(0);
        shell = Gives(world, Secret + "\r\n").Run("secret", "work", "totp");
        var code = Code(Start);
        Same($"TOTP secret saved, encrypted by Windows for this user.\nCurrent code: {code[..3]} {code[3..]} (compare it with your authenticator app)", shell.Ends(0, showsCode: true), "a secret");
        That(work.HasCode && Stored(world, "work").HasCodes, "the app has no codes");
        // The app shows the codes of the new one at once, and not the last code of the old one.
        const string newer = "GEZDGNBVGY3TQOJQ";
        world.Pass(0.5);
        Same(code, work.Code!.Current, "the code in the app");
        Gives(world, newer).Run("secret", "work", "totp", "--json").Json(0);
        world.Pass(0.5);
        Same(Code(world.Time.GetUtcNow(), newer), work.Code!.Current, "the code in the app after a new secret");
        // Not into a file.
        Same("TOTP secret saved, encrypted by Windows for this user.", new Shell(world) { ShowsOutput = false, Input = Encoding.UTF8.GetBytes(Secret) }.Run("secret", "work", "totp").Ends(0), "for a program");
        // With the settings that the link has.
        Gives(world, $"otpauth://totp/Acme:alice?secret={Secret}&digits=8&period=60&algorithm=SHA256").Run("secret", "work", "totp", "--json").Json(0);
        Same("8 60 sha256", $"{Stored(world, "work").Data["totp"]!["digits"]} {Stored(world, "work").Data["totp"]!["period"]} {Stored(world, "work").Data["totp"]!["algorithm"]}", "of the link");

        AccountChecks.Add(world, "Printer", password: "", secret: "");
        Gives(world, other).Run("secret", "printer", "password").Ends(0);
        Gives(world, Secret).Run("secret", "printer", "totp").Ends(0, showsCode: true);
        Same("keychain totp", $"{Stored(world, "printer").Data["password_mode"]} {Stored(world, "printer").Data["otp_mode"]}", "an account");
        var disk = string.Join('\n', world.Files.Contents.Values.Select(Encoding.UTF8.GetString));
        foreach (var text in new[] { other, Password, Secret }) That(!disk.Contains(text), "it is on disk as it was typed");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
    }

    /// As on the Mac: only a link says how its codes are made.
    private static void KeepsCodes()
    {
        var world = new World();
        world.Add();
        Set(world, "work", "digits=8", "period=60", "algorithm=sha256");
        var path = Path.Combine(Folder, "codes.passtunnel");
        Shell.Start(world, "export", "work", "-o", path).Ends(0);
        Shell.Start(world, "import", path, "--name", "Lab").Ends(0);
        var link = $"otpauth://totp/Acme:alice?secret={Secret}&digits=8&period=60&algorithm=SHA256";
        string Codes(string id) => $"{Stored(world, id).Data["totp"]!["digits"]} {Stored(world, id).Data["totp"]!["period"]} {Stored(world, id).Data["totp"]!["algorithm"]}";
        var shell = Gives(world, Secret).Run("secret", "lab", "totp");
        var code = Code(world.Time.GetUtcNow(), link);
        Same($"TOTP secret saved, encrypted by Windows for this user.\nCurrent code: {code[..4]} {code[4..]} (compare it with your authenticator app)", shell.Ends(0, showsCode: true), "a secret alone");
        Same("8 60 sha256", Codes("lab"), "settings");
        world.Pass(0.5);
        Same(code, world.Find("Lab").Code!.Current, "the code in the app");
        // What somebody sets meanwhile stays too.
        shell = new Shell(world)
        {
            CanAsk = true, Answers = { ["TOTP secret or otpauth:// link for Lab: "] = Secret }, WhileAsked = () => Shell.Start(world, "set", "lab", "digits=7").Ends(0)
        }.Run("secret", "lab", "totp", "--json");
        shell.Json(0);
        Same("7 60 sha256", Codes("lab"), "settings that were changed meanwhile");
        // A link has all of them, also those that it does not name.
        Gives(world, $"otpauth://totp/Acme:alice?secret={Secret}&digits=8").Run("secret", "lab", "totp", "--json").Json(0);
        Same("8 30 sha1", Codes("lab"), "settings of a link");

        // The form of an account does the same, and saves only what was changed in it.
        var mail = AccountChecks.Add(world);
        world.App.StartEdit(mail);
        var form = (AccountState)world.App.Dialog!;
        form.Secret.Period = "60";
        Set(world, "mail", "digits=8");
        form.Save.Execute(null);
        world.Loop.Settle();
        Same(("8 60 sha1", null), (Codes("mail"), form.Problem), "a setting that was changed in the form, and one with a command");
        world.App.StartEdit(mail);
        form = (AccountState)world.App.Dialog!;
        form.Secret.Remove.Execute(null);
        form.Secret.Text = Secret;
        form.Save.Execute(null);
        world.Loop.Settle();
        Same("8 60 sha1", Codes("mail"), "a secret alone in the form");
    }

    private static void BadSecrets()
    {
        var world = new World();
        world.Add();
        world.Add("Printer", secret: null, text: Profile.Replace("auth-user-pass\n", ""));
        var before = world.Files.Copy().Contents;
        foreach (var (field, input, part) in new[]
        {
            ("password", "", "Nothing was entered."), ("password", "\r\n", "Nothing was entered."), ("password", "hunter2\nhunter3", "more than one line"), ("password", "hunter2\u001b", "nobody can type"),
            ("password", new string('x', 70_000), "too long"), ("totp", "hunter2!", "no TOTP secret"), ("totp", $"otpauth://hotp/x?secret={Secret}&counter=1", "by a counter")
        })
        {
            var message = Gives(world, input).Run("secret", "work", field, "--json").Fails(2, "invalid_argument", part);
            That(message.Contains(part) && !message.Contains("hunter"), message);
        }
        Same("The input is not UTF-8 text.", new Shell(world) { Input = [0xff, 0xfe, 65, 0] }.Run("secret", "work", "password", "--json").Fails(2, "invalid_argument"), "UTF-16");
        Same("The secret is read from standard input or the terminal, which --no-input does not allow.", Gives(world, Password).Run("secret", "work", "password", "--no-input", "--json").Fails(4, "input_required"), "--no-input");
        Shell.Start(world, "secret", "work", "password", "--json").Fails(4, "input_required");
        That(Gives(world, Password).Run("secret", "printer", "password", "--json").Fails(2, "invalid_argument").Contains("certificate alone"), "one that has none");
        var typing = new Shell(world) { CanAsk = true }.Run("secret", "work", "password");
        That(!typing.IsOver, "it did not wait");
        typing.Cancel().Ends(130);
        foreach (var (name, content) in before) That(content.AsSpan().SequenceEqual(world.Files.Contents[name]), $"{name} was changed");
    }

    // MARK: default

    private static void Defaults()
    {
        var world = new World();
        world.Add();
        world.Add("Lab");
        AccountChecks.Add(world);
        var none = Shell.Start(world, "default");
        Same(("", "No default profile is set.\n"), (none.Ends(1), none.Errors), "at first");
        Same("""{"default":null}""", Shell.Start(world, "default", "--json").Json(1).ToJsonString(), "at first");
        Same("Default profile: lab", Shell.Start(world, "default", "lab").Ends(0), "set");
        Same("lab", Shell.Start(world, "default").Ends(0), "shown");
        Same("""{"default":"lab"}""", Shell.Start(world, "default", "--json").Json(0).ToJsonString(), "JSON");
        Same("lab", string.Join(' ', Shell.Start(world, "list", "--json").Json(0).AsArray().Where(one => (bool)one!["is_default"]!).Select(one => one!["id"])), "list");
        Same("lab", string.Join(' ', Shell.Start(world, "status", "--json").Json(0).AsArray().Where(one => (bool)one!["is_default"]!).Select(one => one!["id"])), "status");
        That((bool)Shell.Start(world, "show", "lab", "--json").Json(0)["is_default"]!, "show");
        var connect = Shell.Start(world, "connect", "--json");
        world.Pass(3);
        Same("lab", (string?)connect.Json(0, "connect")["id"], "connect");
        Same("lab", (string?)Shell.Start(world, "disconnect", "--json").Json(0, "disconnect")["id"], "disconnect");
        // One without codes is no answer to a question for codes.
        That(Shell.Start(world, "code").Ends(0, showsCode: true).Contains(" s left"), "code");
        Shell.Start(world, "default", "mail").Ends(0);
        Shell.Start(world, "connect", "--json").Fails(2, "invalid_argument", "an account");
        Shell.Start(world, "default", "nope", "--json").Fails(3, "profile_not_found");
        // The app deletes it, or somebody has written nonsense there.
        world.Actions.Delete(world.Find("Mail"), world.Actions.HeldBy(world.Find("Mail")));
        world.Loop.Settle();
        Shell.Start(world, "default").Ends(1);
        world.Files.Contents["default.json"] = "[1"u8.ToArray();
        Shell.Start(world, "default").Ends(1);
        That(Shell.Start(world, "connect", "--json").Fails(2, "invalid_argument").Contains("passtunnel default ID"), "with several");
    }

    // MARK: what goes wrong

    private static void NoFiles()
    {
        var world = new World();
        world.Add();
        var path = Write("Lab.ovpn", Profile);
        foreach (var fails in new Func<string, bool>[] { name => name == FakeFiles.Lock, name => name.StartsWith("profiles/") || name == "default.json" })
        {
            var before = world.Files.Copy().Contents;
            world.Files.Fails = fails;
            foreach (var args in new string[][] { ["set", "work", "name=x"], ["add", "Mail", "--type", "code"], ["import", path], ["rm", "work", "-y"], ["default", "work"] })
                Shell.Start(world, [.. args, "--json"]).Fails(1, "file_error", args[0]);
            Gives(world, Password).Run("secret", "work", "password", "--json").Fails(1, "file_error", "secret");
            world.Files.Fails = _ => false;
            Same(string.Join(' ', before.Keys.Order()), string.Join(' ', world.Files.Contents.Keys.Order()), "files");
            foreach (var name in before.Keys.Where(name => name.StartsWith("profiles/"))) That(before[name].AsSpan().SequenceEqual(world.Files.Contents[name]), $"{name} was changed");
        }
        // Somebody deletes it while the command looks.
        world.Files.Before = () => world.Files.Contents.Remove("profiles/work.json");
        Same("Profile “work” was deleted meanwhile. Nothing was saved.", Shell.Start(world, "set", "work", "name=x", "--json").Fails(3, "profile_not_found"), "deleted meanwhile");
        That(!world.Files.Contents.ContainsKey("profiles/work.json"), "it came back");
    }

    private static void NoUserName()
    {
        var world = new World();
        Shell.Start(world, "import", Write("Work.ovpn", Profile)).Ends(0);
        var shell = new Shell(world) { CanAsk = true }.Run("connect", "work", "--json");
        Same("No user name is saved for “work”. Set it with: passtunnel set work username=alice", shell.Fails(6, "credentials_missing"), "connect");
        // The app asks for it.
        world.App.Connect(world.Find("Work"));
        world.Loop.Settle();
        That(world.App.Dialog is EditState && !world.Service.Connects.Any(), $"no editor, but {world.App.Dialog}");
    }

    // MARK: route

    private static void Routes()
    {
        var world = new World();
        world.Add();
        world.Service.Put(FakeService.Connected with { ProfileId = "work" });
        var tunnel = new Route("PassTunnel", [IPAddress.Parse("10.8.0.6")], false, IPAddress.Parse("10.8.0.1"), IPAddress.Parse("10.8.0.0"), 24);
        world.Computer.Route = address => $"{address}" switch
        {
            "10.8.0.5" or "10.8.0.0" => tunnel, "198.51.100.1" => tunnel with { Adapter = "Other VPN", Addresses = [], IsTunnel = true, Gateway = null }, "203.0.113.9" => null, _ => FakeComputer.Office
        };
        foreach (var (target, expected) in new[]
        {
            ("10.8.0.5", "10.8.0.5 → Work (PassTunnel, via 10.8.0.1)"), ("10.8.0.0/24", "10.8.0.0 → Work (PassTunnel, via 10.8.0.1)"), ("10.8.0.99/24", "10.8.0.0 → Work (PassTunnel, via 10.8.0.1)"),
            ("192.0.2.44", "192.0.2.44 → outside the VPN (Ethernet, via 192.0.2.1)"), ("198.51.100.1", "198.51.100.1 → tunnel (Other VPN)"), ("203.0.113.9", "203.0.113.9 → no route")
        })
            Same(expected, Shell.Start(world, "route", target).Ends(0, target), target);
        Same("""{"addresses":[{"address":"10.8.0.5","gateway":"10.8.0.1","interface":"PassTunnel","profile_id":"work","profile_name":"Work","route":{"destination":"10.8.0.0","prefix_length":24},"via":"tunnel"}],"target":"10.8.0.5"}""",
            Shell.Start(world, "route", "10.8.0.5", "--json").Json(0).ToJsonString(), "JSON");
        Same("none", (string?)Shell.Start(world, "route", "203.0.113.9", "--json").Json(0)["addresses"]![0]!["via"], "no way");
        foreach (var target in new[] { "10.8.0.0/33", "10.8.0.0/", "10.8.0.0/-1", "10.8.0.0/8/8", "10", "vpn example", "http://vpn.example.com", "2001:db8::/129" })
            Shell.Start(world, "route", target, "--json").Fails(2, "invalid_argument", target);
        // Without the service there is only no name for it.
        world.Service.Fail(ServiceState.NotRunning);
        var shell = Shell.Start(world, "route", "10.8.0.5");
        Same("10.8.0.5 → outside the VPN (PassTunnel, via 10.8.0.1)", shell.Ends(0), "without the service");
        That(shell.Errors.Contains("not running"), shell.Errors);
        world.Computer.Route = _ => throw new System.ComponentModel.Win32Exception(5);
        Shell.Start(world, "route", "10.8.0.5", "--json").Fails(1, "internal");
    }

    private static void RouteNames()
    {
        var world = new World();
        world.Computer.Names = name => Task.FromResult<IReadOnlyList<IPAddress>>(name == "vpn.example.com" ? [IPAddress.Parse("192.0.2.9"), IPAddress.Parse("192.0.2.9"), IPAddress.Parse("2001:db8::9")] : []);
        Same("192.0.2.9 → outside the VPN (Ethernet, via 192.0.2.1)\n2001:db8::9 → no route", Shell.Start(world, "route", "vpn.example.com").Ends(0), "two addresses");
        world.Computer.Names = _ => Task.FromResult<IReadOnlyList<IPAddress>>([.. Enumerable.Range(1, 30).Select(last => IPAddress.Parse($"192.0.2.{last}"))]);
        Same(8, Shell.Start(world, "route", "many.example.com").Ends(0).Split('\n').Length, "of thirty");
        world.Computer.Names = _ => throw new SocketException((int)SocketError.HostNotFound);
        var shell = Shell.Start(world, "route", "nope.example.com");
        Same(("", "Could not resolve the host name.\n"), (shell.Ends(0), shell.Errors), "no such name");
        Same("""{"addresses":[],"resolve_error":"resolve_failed","target":"nope.example.com"}""", Shell.Start(world, "route", "nope.example.com", "--json").Json(0).ToJsonString(), "JSON");
        world.Computer.Names = _ => new TaskCompletionSource<IReadOnlyList<IPAddress>>().Task;
        var slow = Shell.Start(world, "route", "slow.example.com", "--json");
        world.Pass(2.5);
        That(!slow.IsOver, "it did not wait");
        world.Pass(1);
        Same("resolve_timeout", (string?)slow.Json(0)["resolve_error"], "no answer");
        slow = Shell.Start(world, "route", "slow.example.com");
        slow.Cancel().Ends(130);
    }

    // MARK: diagnose

    private static void Diagnoses()
    {
        var world = new World();
        world.Add();
        AccountChecks.Add(world);
        Shell.Start(world, "import", Write("Lab.ovpn", Profile)).Ends(0);
        var json = Shell.Start(world, "diagnose", "--json").Json(0);
        Same("app_path damaged helper network profiles version windows_version", string.Join(' ', json.AsObject().Select(field => field.Key)), "fields");
        Same("""{"responding":true,"state":"enabled"}""", json["helper"]!.ToJsonString(), "the service");
        Same("""{"asks_for":[],"id":"work","name":"Work","ok":true,"password_saved":true,"problems":[],"server":"vpn.example.com:1194","totp_saved":true,"type":"openvpn"}""", json["profiles"]![0]!.ToJsonString(), "a profile");
        That(json["profiles"]![1]!["server"] == null && (bool)json["profiles"]![1]!["ok"]!, $"an account: {json["profiles"]![1]}");
        Same("""{"asks_for":["password"],"id":"lab","name":"Lab","ok":false,"password_saved":false,"problems":[{"code":"credentials_missing","message":"No user name is saved."}],"server":"vpn.example.com:1194","totp_saved":false,"type":"openvpn"}""",
            json["profiles"]![2]!.ToJsonString(), "one that is not done");
        world.Files.Contents["profiles/odd.json"] = [1];
        world.Service.Fail(ServiceState.NotInstalled);
        world.Computer.IsOnline = false;
        var text = Shell.Start(world, "diagnose").Ends(0);
        Same("""
            PassTunnel 1.9.2  C:\Program Files\PassTunnel\PassTunnel.exe
            Windows 10.0.26100
            Service: The PassTunnel service is not installed.
            Network: offline
            ok   Work  work, openvpn, vpn.example.com:1194
            ok   Mail  mail, code
            bad  Lab  lab, openvpn, vpn.example.com:1194
                   No user name is saved.
                   This profile asks for: password.
            bad  The file odd.json cannot be read. It stays as it is.
            """.ReplaceLineEndings("\n"), text, "in words");
        json = Shell.Start(world, "diagnose", "--json").Json(0);
        Same("""{"error":"The PassTunnel service is not installed.","responding":false,"state":"not_installed"}""", json["helper"]!.ToJsonString(), "no service");
        var other = new World(world.Files, new FakeProtector("bob"));
        That(((string?)Shell.Start(other, "diagnose", "--json").Json(0)["profiles"]![0]!["problems"]![0]!["code"]) == "keychain_error", "of another user");
        That(!world.Service.Connects.Any(), "it connected");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
    }

    private static void ChecksClock()
    {
        var world = new World();
        That(!Shell.Start(world, "diagnose").Output.Contains("clock"), "it asked without being asked");
        Same("The clock of this PC is right (time.example.com).", Shell.Start(world, "diagnose", "--check-clock").Ends(0).Split('\n')[^1], "right");
        world.Computer.Clock = () => Task.FromResult(("time.example.com", TimeSpan.FromSeconds(42.4)));
        Same("The clock of this PC is 42 s behind (time.example.com). One-time codes are likely refused until it is right.", Shell.Start(world, "diagnose", "--check-clock").Ends(0).Split('\n')[^1], "behind");
        Same("""{"checked_at":"2026-12-21T09:41:10Z","offset_seconds":42,"server":"time.example.com","source":"time_server"}""", Shell.Start(world, "diagnose", "--check-clock", "--json").Json(0)["clock"]!.ToJsonString(), "JSON");
        world.Computer.Clock = () => throw new IOException("private");
        Same("The time server did not answer, or not with a time.", (string?)Shell.Start(world, "diagnose", "--check-clock", "--json").Json(0)["clock_error"], "no time");
        world.Computer.Clock = () => new TaskCompletionSource<(string, TimeSpan)>().Task;
        var slow = Shell.Start(world, "diagnose", "--check-clock");
        world.Pass(6);
        That(slow.Ends(0).EndsWith("The clock could not be checked: The time server did not answer."), slow.Output);
    }

    private static void TimeAnswers()
    {
        var (asked, heard) = (new DateTimeOffset(2036, 2, 7, 6, 28, 10, TimeSpan.Zero), new DateTimeOffset(2036, 2, 7, 6, 28, 12, TimeSpan.Zero));
        var question = new byte[48];
        for (var i = 40; i < 48; i++) question[i] = (byte)i;
        byte[] Answer(double ahead)
        {
            var answer = new byte[48];
            (answer[0], answer[1]) = (0x24, 2);
            question.AsSpan(40).CopyTo(answer.AsSpan(24));
            // Both at the middle of the way. The seconds of this protocol begin again right then.
            foreach (var at in new[] { 32, 40 })
            {
                var seconds = (asked.AddSeconds(1 + ahead) - new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(at), (uint)((long)seconds & 0xFFFFFFFF));
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(at + 4), (uint)((seconds - Math.Floor(seconds)) * 4294967296.0));
            }
            return answer;
        }
        double Ahead(byte[] answer) => Math.Round(Windows.Computer.Ahead(question, asked, answer, heard).TotalSeconds, 3);
        foreach (var ahead in new[] { 0, 42.5, -42.5, 3600 }) Same(ahead, Ahead(Answer(ahead)), "ahead");
        foreach (var (what, spoil) in new (string, Action<byte[]>)[]
        {
            ("the answer to another question", answer => answer[30]++), ("a question", answer => answer[0] = 0x23), ("a server that does not know the time", answer => answer[0] |= 0xC0), ("one that wants to be left alone", answer => answer[1] = 0)
        })
        {
            var answer = Answer(0);
            spoil(answer);
            try { Ahead(answer); }
            catch (IOException) { continue; }
            throw new CheckFailed($"{what} was taken");
        }
        try { Ahead(new byte[20]); }
        catch (IOException) { return; }
        throw new CheckFailed("a short one was taken");
    }

    private static void Completes()
    {
        var world = new World();
        var script = new Shell(world) { HasLibrary = false }.Run("completion", "powershell").Ends(0);
        foreach (var command in Help.Commands) That(script.Contains($"        '{command}' = @("), $"{command} is missing");
        That(script.Contains("'connect' = @('--force', '--wait', '--timeout', '--no-app', '--json', '--no-input', '--no-auth-prompt', '--help')"), "the options of connect");
        That(script.Contains("'rm' = @('--yes', '--json'"), "the options of rm");
        That(script.StartsWith("# The completion of passtunnel for PowerShell") && script.Contains("'delete' = 'rm'"), "the short forms");
        That(script.Contains("'auto_reconnect='") && !script.Contains("\t"), "the settings");
    }
}
