using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Adding, keeping and changing profiles.
internal static class ProfileChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a file is reviewed before it is added", Reviewed),
        ("lines the service leaves out are shown, also after a restart", LeftOut),
        ("the ends of the lines make no difference", LineEnds),
        ("one is one and two are two in the texts", OneOrMore),
        ("a file that only Windows cannot use is refused", RefusedOnWindows),
        ("a file that cannot be used is refused with a reason", Refused),
        ("a file may name others in its folder", NamesOthers),
        ("files from other folders are shown and only taken when the user says so", Outside),
        ("a profile that has lost its code secret does not send the password alone", LostSecret),
        ("a name that cannot be used is said", BadNames),
        ("a profile's file never has the name of a device", Devices),
        ("a very high place in the list does no harm", HighOrder),
        ("after a loss of power there is a whole file or a damaged one that is said", PowerLoss),
        ("everything is there again after a restart", Restarted),
        ("nothing secret is on disk, in a text or in an exception", NothingSecret),
        ("secrets are wiped after use", Wiped),
        ("a damaged file takes nothing else with it", Damaged),
        ("a file with any damage is survived", AnyDamage),
        ("what cannot be saved is said, and the old profile stays", NotSaved),
        ("the editor keeps what was not changed", Edited),
        ("the editor takes another file", Replaced),
        ("a deleted profile is gone", Deleted),
        ("secrets of another user are said and can be entered again", Unreadable),
        ("a secret that is typed is read when it is complete", TypedSecret),
        ("a secret that counts, or none, is refused", OtherSecrets),
        ("the code on the page follows the clock", CodeFollows),
        ("the settings of a code are chosen in the review, and its code follows", ChosenSettings),
        ("the limits of a code's settings are those of the library", SettingsLimits),
        ("a saved profile gets another period without its secret", OtherPeriod),
        ("a server with a field for the code gets it there", Separate),
        ("a profile with only a certificate asks for nothing", CertificateOnly)
    ];

    private static void Reviewed()
    {
        var world = new World();
        var review = world.Review();
        Same("vpn.example.com:1194", review.Server, "server");
        Same("UDP", review.Transport, "transport");
        Same("Work", review.Name, "suggested name");
        Same("CA, key, inside the file", review.Certificates, "certificates");
        That(review.Skipped.Any(line => line is { Number: 7 } && line.Text.StartsWith("up ")), "the script is in the lines left out");
        That(!review.IsComplete, "a user name is still missing");
        That(world.App.Profiles.Count == 0 && world.Files.Contents.Count == 0, "nothing is saved by a review");
        review.Cancel.Execute(null);
        That(world.App.Profiles.Count == 0 && world.Files.Contents.Count == 0, "nothing is saved by cancelling");
    }

    private static void LeftOut()
    {
        var world = new World();
        const string more = "setenv opt block-outside-dns\ndhcp-option DNS 10.8.0.1\n";
        var lines = Profile.Split('\n').Length;
        var review = world.Review("register-dns\n" + Profile + more);
        That(review is { SkipsScripts: true, SkipsWindowsOptions: true }, "the review does not say why");
        Same($"1 register-dns|7 script-security 2|8 up /etc/openvpn/update-dns|{lines + 1} setenv opt block-outside-dns",
            string.Join('|', review.Skipped.Select(line => $"{line.Number} {line.Text}")), "lines of the review");
        That(!world.Review().SkipsWindowsOptions, "a profile without such lines is said to have some");

        var work = world.Add(text: "register-dns\n" + Profile + more);
        world.Restart();
        foreach (var profile in new[] { work, world.Find("Work") })
            Same($"1 register-dns|{lines + 1} setenv opt block-outside-dns", string.Join('|', profile.LeftOut.Select(line => $"{line.Number} {line.Text}")), "lines of the profile");
        world.Connect(world.Find("Work"));
        That(world.Service.Connects.Single().Config!.Contains("register-dns"), "the app left the line out itself");
    }

    /// Many profiles that were made on Windows have CRLF, and some that were edited have both.
    private static void LineEnds()
    {
        const string more = "setenv opt block-outside-dns\ndhcp-option DNS 10.8.0.1\nca acme-ca.crt\n";
        const string certificate = "-----BEGIN CERTIFICATE-----\nMIIExampleCertificateOfAcme\n-----END CERTIFICATE-----\n";
        // Without its own `ca`, so that one comes from a file.
        var start = Profile.IndexOf("<ca>");
        var profile = "register-dns\n" + Profile.Remove(start, Profile.IndexOf("<key>") - start) + more;
        var challenge = profile.Replace("auth-user-pass\n", "auth-user-pass\nstatic-challenge \"Code\" 1\n");
        string Mixed(string text) => string.Concat(text.Split('\n').SkipLast(1).Select((line, i) => line + (i % 2 == 0 ? "\r\n" : "\n")));
        string Tried(Func<string, string> with)
        {
            var said = new List<string?> { new World().Refusal(Write("blocking.ovpn", with(Profile + "redirect-gateway block-local\n"))) };
            var world = new World();
            void Say(ReviewState review) => said.AddRange([review.Server, review.Transport, review.Certificates, $"{review.SignsIn} {review.Secret.IsRequired}",
                .. review.Skipped.Select(line => $"{line.Number} {line.Text}|")]);
            Write("acme-ca.crt", with(certificate));
            Say(world.Review(with(profile)));
            Say(world.Review(with(challenge)));
            Say(world.Review(with(profile.Replace("auth-user-pass\n", ""))));

            var work = world.Add(text: with(profile));
            world.Restart();
            work = world.Find("Work");
            said.AddRange(work.LeftOut.Select(line => $"{line.Number} {line.Text}|"));
            world.Connect(work);
            said.Add(world.Service.Connects.Last().Config);
            world.Disconnect(work);

            // Changed, then with another file.
            foreach (var file in new[] { null, with(challenge) })
            {
                work.Edit.Execute(null);
                var edit = (EditState)world.App.Dialog!;
                edit.Name = file == null ? "Lab" : "Work";
                if (file != null)
                {
                    world.Actions.ReplaceFile(edit, Write("other.ovpn", file));
                    world.Loop.Until(() => edit.File == "other.ovpn", "the file");
                    said.AddRange([edit.FileText, edit.FileNote]);
                }
                edit.Save.Execute(null);
                world.Loop.Settle();
                world.Restart();
                work = world.Find(file == null ? "Lab" : "Work");
                world.Pass(60);
                world.Connect(work);
                That(work.IsUp, "it does not connect");
                said.AddRange([world.Service.Connects.Last().Config, world.Service.Connects.Last().Secret?.Split(':')[0]]);
                world.Disconnect(work);
            }
            // One of which nothing is left out or put in.
            world.Connect(world.Add("Whole", text: with(Profile.Replace("script-security 2\nup /etc/openvpn/update-dns\n", ""))));
            said.Add(world.Service.Connects.Last().Config);
            return string.Join('\n', said);
        }
        var plain = Tried(text => text);
        That(plain.Contains("SCRV1") && plain.Contains("1 register-dns|") && plain.Contains("MIIExampleCertificateOfAcme"), "too little was tried");
        // Also to the byte in what the service gets.
        Same(plain, Tried(text => text.Replace("\n", "\r\n")), "with CRLF");
        Same(plain, Tried(Mixed), "with both");
    }

    /// One line is "it", not "they".
    private static void OneOrMore()
    {
        var world = new World();
        var work = world.Add();
        foreach (var count in new[] { 1, 2 })
        {
            work.LeftOut = [.. Enumerable.Range(1, count).Select(line => new ProfileLine(line, "register-dns"))];
            work.NotSet = [.. Enumerable.Repeat("10.30.0.0/16", count)];
            var outside = new OutsideFiles([.. Enumerable.Repeat("/etc/note", count)]);
            var blocking = world.Refusal(Write("blocking.ovpn", Profile + string.Concat(Enumerable.Repeat("redirect-gateway block-local\n", count))))!;
            string[] texts = [work.LeftOutTitle, work.LeftOutWhy, work.NotSetTitle, work.NotSetWhy, outside.Title, outside.Why, outside.Allow, outside.ToFinish, blocking.Split('\n')[0],
                new CodeState("482913", "739204", count).Spoken];
            string[] many = ["They", "them", "lines", "settings of the VPN were", "Routes", "files", "seconds"];
            foreach (var text in texts) That(many.Any(text.Contains) == (count > 1), $"{count}: {text}");
        }
    }

    private static void RefusedOnWindows()
    {
        var world = new World();
        foreach (var (line, reason) in new[] { ("cryptoapicert SUBJ:alice", "certificates"), ("redirect-gateway block-local", "block-local") })
        {
            var refusal = world.Refusal(Write("windows.ovpn", Profile + line + "\n"));
            That(refusal?.Contains(line) == true && refusal.Contains(reason), $"{line}: {refusal ?? "taken"}");
        }
    }

    private static void Refused()
    {
        var world = new World();
        void Refuses(string what, string path, string? part = null)
        {
            var refusal = world.Refusal(path);
            That(refusal != null && (part == null || refusal.Contains(part)), $"{what}: {refusal ?? "taken"}");
        }
        Refuses("a text", Write("notes.ovpn", "buy milk\n"), Texts.CannotAddNotOpenVpn);
        Refuses("an empty file", Write("empty.ovpn", ""), Texts.CannotAddNotOpenVpn);
        Refuses("a picture", Write("picture.ovpn", [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFE, 0x00]));
        Refuses("no file", Path.Combine(Folder, "missing.ovpn"), Texts.CannotAddOpen);
        Refuses("a missing certificate", Write("part.ovpn", "client\nremote vpn.example.com\nca missing-ca.crt\n"), "missing-ca.crt");
        Refuses("a file over the limit of the service", Write("large.ovpn", Profile + string.Concat(Enumerable.Repeat("# comment\n", 20_000))), "128");
        Refuses("a huge file", Write("huge.ovpn", new byte[3 * 1024 * 1024]), "128");
        That(world.App.Profiles.Count == 0, "none was added");
    }

    private static void NamesOthers()
    {
        var world = new World();
        Write("acme-ca.crt", "-----BEGIN CERTIFICATE-----\nMIIExampleCertificateOfAcme\n-----END CERTIFICATE-----\n");
        var review = world.Review("client\nremote vpn.example.com 443 tcp\nauth-user-pass\nca acme-ca.crt\n");
        Same("CA, from the folder of the file", review.Certificates, "certificates");
        (review.UserName, review.Password) = ("alice", Password);
        review.Add.Execute(null);
        world.Connect(world.Find("Work"));
        That(world.Service.Connects.Single().Config!.Contains("MIIExampleCertificateOfAcme"), "the certificate is in what the service gets");
    }

    private static void Outside()
    {
        var world = new World();
        // The profiles of the checks are in `Folder` itself.
        var path = Path.Combine(Folder, "..", Path.GetFileName(Folder) + "-elsewhere.txt");
        File.WriteAllText(path, "PRIVATE NOTE\n");
        Write("acme-ca.crt", "-----BEGIN CERTIFICATE-----\n-----END CERTIFICATE-----\n");
        That(world.Review("client\nremote vpn.example.com 443 tcp\nca acme-ca.crt\n").Outside == null, "a file of its own folder is taken for another");

        // The second `ca` is not among the certificates, which have each kind once.
        var text = $"client\nremote vpn.example.com 443 tcp\nca acme-ca.crt\nca '{path}'\n";
        var review = world.Review(text);
        That(review.Outside!.Text.StartsWith('/') || review.Outside.Text.Contains(":\\"), "the path is not in full");
        That(review.Outside.Text.EndsWith("-elsewhere.txt") && !review.Outside.Text.Contains(".."), review.Outside.Text);
        Same("CA, also from outside the folder of the file", review.Certificates, "certificates");
        That(!review.IsComplete && review.NextStep == Texts.AllowOutsideToFinishOne, "the user is not asked");
        review.Add.Execute(null);
        That(world.App.Profiles.Count == 0 && world.Files.Contents.Count == 0, "it is added without an answer");
        review.Outside.IsAllowed = true;
        review.Add.Execute(null);
        That(world.App.Profiles.Count == 1, "it cannot be added");

        var work = world.Add("Lab");
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        world.Actions.ReplaceFile(edit, Write("outside.ovpn", text));
        world.Loop.Until(() => edit.File == "outside.ovpn", "the file");
        That(edit.Outside != null && !edit.CanSave, "the editor does not ask");
        edit.Outside!.IsAllowed = true;
        That(edit.CanSave, "it cannot be saved");
        edit.Outside.IsAllowed = false;
        world.Actions.ReplaceFile(edit, Write("inside.ovpn", Profile));
        world.Loop.Until(() => edit.File == "inside.ovpn", "the other file");
        That(edit.Outside == null && edit.CanSave, "the question of the file before it is still there");
        File.Delete(path);
    }

    private static void LostSecret()
    {
        var world = new World();
        world.Add();
        var name = world.Files.Contents.Keys.Single(name => name.StartsWith("profiles/"));
        var file = System.Text.Json.Nodes.JsonNode.Parse(world.Files.Contents[name])!;
        file["code_secret"] = null;
        world.Files.Contents[name] = Encoding.UTF8.GetBytes(file.ToJsonString());
        world.Restart();
        That(world.App is { Profiles.Count: 0, Damaged.Count: 1 }, "it is taken for a profile without codes");

        // One whose new file asks for no sign-in has none by right.
        world = new World();
        var work = world.Add();
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        world.Actions.ReplaceFile(edit, Write("certificate.ovpn", Profile.Replace("auth-user-pass\n", "")));
        world.Loop.Until(() => edit.File == "certificate.ovpn", "the file");
        edit.Save.Execute(null);
        world.Restart();
        That(!world.App.HasDamaged && !world.Find("Work").SignsIn, "a profile without a sign-in is taken for a damaged one");
    }

    private static void BadNames()
    {
        var world = new World();
        world.Add();
        foreach (var (name, user) in new[] { ("\u200B", "alice"), ("Lab", new string('x', 9_000_000)) })
        {
            var review = world.Review();
            (review.Name, review.UserName, review.Password) = (name, user, Password);
            review.Add.Execute(null);
            world.Loop.Settle();
            That(world.App.Page == review && review.NextStep == Texts.CannotSaveText, $"it is not said: {review.NextStep}");
            var work = world.Find("Work");
            work.Edit.Execute(null);
            var edit = (EditState)world.App.Dialog!;
            (edit.Name, edit.UserName) = (name, user);
            edit.Save.Execute(null);
            That(world.App.Dialog == edit && edit.Problem == Texts.CannotSaveText && work.Name == "Work", $"the editor does not say it: {edit.Problem}");
            edit.Close.Execute(null);
        }
        var longer = world.Add(new string('x', 20_000));
        Same(ProfileState.MaxName, longer.Name.Length, "length of a long name");
        Same(ProfileState.MaxName - 1, ProfileState.ShortName(new string('x', ProfileState.MaxName - 1) + "\U0001F511").Length, "a character is not cut in two");
        world.Restart();
        Same(2, world.App.Profiles.Count, "profiles");
    }

    private static void Devices()
    {
        var world = new World();
        foreach (var name in new[] { "Aux", "con", "NUL", "prn", "COM1", "lpt9", "Com10", "Console" }) world.Add(name);
        var ids = world.App.Profiles.Select(profile => profile.Id).ToList();
        Same(8, ids.Count, "profiles");
        Same("com10 console", string.Join(' ', ids.Where(id => !id.Contains('-'))), "names that are as they were given");
    }

    private static void HighOrder()
    {
        var world = new World();
        world.Add();
        var name = world.Files.Contents.Keys.Single(name => name.StartsWith("profiles/"));
        world.Files.Contents[name] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(world.Files.Contents[name]).Replace("\"order\": 0", "\"order\": 2147483647"));
        world.Restart();
        world.Add("Zoo");
        world.Restart();
        Same("Work, Zoo", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "profiles, a new one not before all others");
    }

    /// What can be on the disk then: the old file or the new one, beside it a part of the new one, and with a disk that does not do what
    /// it was asked, a new one full of zeros.
    private static void PowerLoss()
    {
        var root = Directory.CreateDirectory(Path.Combine(Folder, "power")).FullName;
        var before = new World();
        before.Add();
        var after = new World(before.Files.Copy(), before.Protector);
        after.Connect(after.Find("Work"));
        after.Find("Work").Edit.Execute(null);
        ((EditState)after.App.Dialog!).Name = "Office";
        ((EditState)after.App.Dialog!).Save.Execute(null);
        That(after.Files.Contents.ContainsKey("used-codes") && after.Files.Contents.ContainsKey("session.json"), "there is nothing to lose");
        foreach (var (name, content) in after.Files.Contents)
        {
            foreach (var part in new[] { [], content[..(content.Length / 2)], new byte[content.Length], content })
            {
                foreach (var isMoved in new[] { false, true })
                {
                    var folder = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
                    var disk = new DiskFiles(folder);
                    foreach (var (old, there) in before.Files.Contents) disk.Write(old, there);
                    var path = Path.Combine(folder, name) + (isMoved ? "" : ".tmp");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, part);

                    var copy = new FakeFiles();
                    foreach (var found in disk.List("profiles").Append("used-codes").Append("session.json"))
                        if (disk.Read(found) is { } there) copy.Contents[found] = there;
                    var world = new World(copy, before.Protector);
                    Same(1, world.App.Profiles.Count + world.App.Damaged.Count, $"profiles after a loss in {name}");
                    That(!world.App.HasDamaged || isMoved && part != content, $"a part of {name} is taken for the whole");
                    world.Files.Contents.TryGetValue("used-codes", out var codes);
                    if (codes == null || world.App.HasDamaged) continue;
                    world.Connect(world.App.Profiles.Single());
                    That(!world.Service.Connects.Any(), "a code that may have been sent is sent");
                }
            }
        }
    }

    private static void Restarted()
    {
        var world = new World();
        world.Add();
        world.Add("Lab", secret: null);
        var before = world.Find("Work").Code!.Current;
        world.Restart();
        Same("Work, Lab", string.Join(", ", world.App.Profiles.Select(profile => profile.Name)), "profiles");
        var work = world.Find("Work");
        Same(("vpn.example.com:1194", "UDP", "alice", "Work.ovpn"), (work.Server, work.Transport, work.UserName, work.FileName), "profile");
        Same(before, work.Code!.Current, "code");
        That(!world.Find("Lab").HasCode, "no code where there was none");
        world.Connect(work);
        var asked = world.Service.Connects.Single();
        Same(("alice", Password + before, true), (asked.UserName, asked.Secret, asked.OneTime), "sign-in");
        That(asked.Config!.Contains(KeyText) && !asked.Config.Contains("\nup "), "the profile without its script");
    }

    private static void NothingSecret()
    {
        var world = new World();
        var work = world.Add();
        var code = work.Code!.Current;
        world.Connect(work);
        world.Disconnect(work);
        world.Service.AnswerConnect(new("sign_in_refused", "AUTH_FAILED", true));
        world.Pass(21);
        world.Connect(work);
        world.Actions.CopyDetails(work);
        var key = World.Library.ReadSecret(Secret);
        string[] secrets = [Password, Secret, Encoding.UTF8.GetString(key.Hex), KeyText, code, work.Code!.Current, "correct horse"];

        var shown = world.Clipboard.Text + string.Join('\n', work.Activity.Select(entry => entry.Text));
        That(shown.Contains("AUTH_FAILED"), "the details are there");
        That(!world.Clipboard.Text!.Contains("alice"), "the details do not name the user");
        NotOnDisk(world, secrets);
        foreach (var secret in secrets) That(!shown.Contains(secret), "a secret is in a text");

        // Wherever something goes wrong, the app shows the kind and not the words.
        world.Pass(31);
        world.Service.Connect = request => Task.FromException<Reply>(new InvalidOperationException(Encoding.UTF8.GetString(request.Secret!)));
        world.Connect(work);
        That(Failed(work).Reason is { } reason && secrets.All(secret => !reason.Contains(secret)), "an exception's words are shown");
        world.Pass(31);
        world.Files.Fails = _ => throw new InvalidOperationException(Password);
        world.Connect(work);
        That(!Failed(work).Reason!.Contains(Password), "the words of a defect are shown");
    }

    internal static void NotOnDisk(World world, params string[] secrets)
    {
        foreach (var (name, content) in world.Files.Contents)
        {
            var text = Encoding.Latin1.GetString(content);
            // What is encrypted is in Base64.
            foreach (var part in text.Split('"').Where(part => part.Length > 40))
                if (Convert.TryFromBase64String(part, new byte[part.Length], out var length) && length > 0) text += Encoding.Latin1.GetString(Convert.FromBase64String(part));
            foreach (var secret in secrets) That(!text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"a secret is in {name}");
        }
    }

    private static void Wiped()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Pass(65);
        world.Actions.CopyPasswordAndCode(work);
        world.Disconnect(work);
        That(world.Protector.GivenOut.Count > 5, "secrets were decrypted");
        // The list of used codes is no secret.
        That(world.Protector.GivenOut.All(IsWiped), "something decrypted was not wiped");
        var asked = world.Service.Connects.Single().Original;
        That(IsWiped(asked.Config!) && IsWiped(asked.Secret!) && IsWiped(asked.Username!), "the request was not wiped");

        var review = world.Review();
        review.Secret.Text = Secret;
        var (source, key) = ((ImportReport)review.Source!, (CodeKey)review.Secret.Key!);
        That(!IsWiped(source.Stored!) && !IsWiped(key.Hex), "the review has them");
        review.Cancel.Execute(null);
        That(IsWiped(source.Stored!) && IsWiped(key.Hex), "a review that was left was not wiped");
    }

    internal static bool IsWiped(byte[] value) => value.All(part => part == 0);

    private static void Damaged()
    {
        var world = new World();
        world.Add();
        world.Add("Lab");
        var name = world.Files.Contents.Keys.Single(name => name.Contains("lab"));
        var broken = world.Files.Contents[name] = world.Files.Contents[name][..^40];
        world.Restart();
        Same("Work", world.App.Profiles.Single().Name, "the others are there");
        That(world.App.HasDamaged && world.App.DamagedText.Contains("lab"), "the damaged one is named");
        world.Add("Lab");
        That(world.Files.Contents[name].AsSpan().SequenceEqual(broken), "the damaged file was changed");
        world.Restart();
        Same(2, world.App.Profiles.Count, "the new one has a file of its own");
    }

    private static void AnyDamage()
    {
        var first = new World();
        first.Add();
        var name = first.Files.Contents.Keys.Single(name => name.StartsWith("profiles/"));
        var whole = first.Files.Contents[name];
        var text = Encoding.UTF8.GetString(whole);
        var cases = new List<byte[]> { Array.Empty<byte>(), new byte[] { 0 }, "null"u8.ToArray(), "[]"u8.ToArray(), "{}"u8.ToArray(), new byte[4096] };
        foreach (var (old, changed) in new[]
        {
            ("\"version\": 1", "\"version\": 2"), ("\"version\": 1", "\"version\": \"1\""), ("\"type\": \"openvpn\"", "\"type\": \"other\""),
            ("\"period\": 30", "\"period\": 0"), ("\"digits\": 6", "\"digits\": -1"), ("\"config\": \"", "\"config\": \"?"), ("\"server\": \"", "\"server\": 5, \"x\": \""),
            ("\"id\": \"work\"", "\"id\": \"other\""), ("\"order\": 0", "\"order\": 3000000000"), ("\"order\": 0", "\"order\": \"first\""), ("\"digits\": 6", "\"digits\": 99"),
            ("\"username\": \"alice\"", "\"username\": 5"), ("\"period\": 30", "\"period\": 3000000000")
        })
        {
            That(text.Contains(old), $"{old} is in the file");
            cases.Add(Encoding.UTF8.GetBytes(text.Replace(old, changed)));
        }
        var random = new Random(396);
        for (var i = 0; i < 150; i++)
        {
            var copy = whole.ToArray();
            copy[random.Next(copy.Length)] = (byte)random.Next(256);
            cases.Add(i % 3 == 0 ? copy[..random.Next(copy.Length)] : copy);
        }
        foreach (var content in cases)
        {
            var files = first.Files.Copy();
            files.Contents[name] = content;
            files.Contents["settings.json"] = files.Contents["session.json"] = content;
            var world = new World(files);
            foreach (var profile in world.App.Profiles.ToList()) world.Connect(profile);
            That(world.App.Profiles.Count + world.App.Damaged.Count == 1, "the file is neither there nor named");
        }
    }

    private static void NotSaved()
    {
        var world = new World();
        world.Add();
        world.Files.Fails = _ => true;
        var review = world.Review();
        (review.Name, review.UserName, review.Password) = ("Lab", "alice", Password);
        review.Add.Execute(null);
        That(world.App.Page == review && review.NextStep == Texts.CannotSave, "the review does not say it");
        Same(1, world.App.Profiles.Count, "profiles");

        var work = world.Find("Work");
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Name = "Office";
        edit.Save.Execute(null);
        That(world.App.Dialog == edit && edit.Problem == Texts.CannotSave && work.Name == "Work", "the editor does not say it");
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        That(world.App.Profiles.Contains(work) && work.HasFailure, "a profile that is still on disk is gone from the list");
        world.Files.Fails = _ => false;
        world.Restart();
        Same("Work", world.App.Profiles.Single().Name, "profile");
    }

    private static void Edited()
    {
        var world = new World();
        var work = world.Add();
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        (edit.Name, edit.UserName, edit.FormatIndex) = ("Office", "alice.example", (int)CodeFormat.Comma);
        edit.Save.Execute(null);
        That(!world.App.HasDialog, "the editor is closed");
        world.Restart();
        var office = world.App.Profiles.Single();
        Same(("Office", CodeFormat.Comma), (office.Name, office.Format), "profile");
        world.Connect(office);
        var asked = world.Service.Connects.Single();
        Same(("alice.example", $"{Password},{Code(Start)}"), (asked.UserName, asked.Secret), "sign-in");
        world.Disconnect(office);

        office.Edit.Execute(null);
        edit = (EditState)world.App.Dialog!;
        edit.Password = "another";
        edit.Secret.Remove.Execute(null);
        edit.Save.Execute(null);
        world.Restart();
        office = world.App.Profiles.Single();
        That(!office.HasCode, "the code secret is still there");
        world.Connect(office);
        Same(("another", false), (world.Service.Connects.Last().Secret, world.Service.Connects.Last().OneTime), "sign-in without a code");
    }

    private static void Replaced()
    {
        var world = new World();
        var work = world.Add();
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        world.Actions.ReplaceFile(edit, Write("notes.ovpn", "buy milk\n"));
        world.Loop.Until(() => edit.Problem != null, "the refusal");
        Same("Work.ovpn", edit.File, "file");
        world.Actions.ReplaceFile(edit, Write("new.ovpn", Profile.Replace("vpn.example.com 1194", "vpn2.example.com 443")));
        world.Loop.Until(() => edit.File == "new.ovpn", "the new file");
        That(edit.Problem == null, "the problem of the other file is still there");
        Same("vpn.example.com:1194", work.Server, "nothing is saved before Save");
        edit.Save.Execute(null);
        world.Restart();
        work = world.Find("Work");
        Same(("vpn2.example.com:443", "new.ovpn"), (work.Server, work.FileName), "profile");
        world.Connect(work);
        That(world.Service.Connects.Single().Config!.Contains("vpn2.example.com"), "the service gets the new one");
        Same(Password + Code(Start), world.Service.Connects.Single().Secret, "the sign-in stayed");
    }

    private static void Deleted()
    {
        var world = new World();
        var work = world.Add();
        world.Connect(work);
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        Same("disconnect", world.Service.Ops.Last(), "a connected one is disconnected first");
        That(world.App.IsEmpty && !world.Files.Contents.Keys.Any(name => name.StartsWith("profiles/")), "it is still there");

        work = world.Add();
        world.Pass(30);
        world.Connect(work);
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Actions.Delete(work, world.Actions.HeldBy(work));
        world.Loop.Settle();
        That(world.App.Profiles.Contains(work) && work.IsUp, "a connection without its profile could not be ended");
    }

    private static void Unreadable()
    {
        var world = new World();
        world.Add();
        world.Protector = new FakeProtector("somebody else");
        world.Restart();
        var work = world.Find("Work");
        Same(FailureKind.Unreadable, Failed(work).Kind, "failure at the start");
        world.Connect(work);
        Same(FailureKind.Unreadable, Failed(work).Kind, "failure of a connect");
        That(!world.Service.Connects.Any(), "something was sent");

        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        world.Actions.ReplaceFile(edit, Write("again.ovpn", Profile));
        world.Loop.Until(() => edit.File == "again.ovpn", "the file");
        edit.Password = Password;
        edit.Secret.Text = Secret;
        edit.Save.Execute(null);
        That(!work.HasFailure, "it is still not readable");
        world.Pass(30);
        world.Connect(work);
        That(work.IsUp, "it does not connect");
    }

    private static void TypedSecret()
    {
        var world = new World();
        var review = world.Review();
        foreach (var letter in Secret)
        {
            review.Secret.Text += letter;
            That(review.Secret.IsNotAdded && !review.Secret.IsWrong, "read before it was complete");
        }
        review.Secret.Finish();
        Same(Code(Start), review.Secret.Code!.Current, "code");
        Same("", review.Secret.Text, "the text stays in the field");
        world.Pass(25);
        Same(Code(Start.AddSeconds(25)), review.Secret.Code!.Current, "the code after a while");

        review.Secret.Remove.Execute(null);
        world.Clipboard.Text = "otpauth://totp/Acme:alice?secret=JBSWY3DPEHPK3PXP&digits=8&period=60&algorithm=SHA256";
        review.Secret.Use.Execute(null);
        world.Loop.Until(() => !review.Secret.IsReading, "the clipboard");
        Same((new CodeSettings(8, 60, "sha256"), 60), (review.Secret.Settings, review.Secret.Code!.Period), "settings from the link");
    }

    private static void OtherSecrets()
    {
        var world = new World();
        var review = world.Review();
        review.Secret.Text = "otpauth://hotp/Acme:alice?secret=JBSWY3DPEHPK3PXP&counter=1";
        Same(Texts.SecretCounter, review.Secret.WrongText, "a counting one");
        That(review.Secret.IsWrong && review.Secret.IsNotAdded, "a counting one was taken");
        review.Secret.Text = "482 913 is not one";
        Same(Texts.SecretWrong, review.Secret.WrongText, "a wrong one");
        review.Secret.Text = "";
        world.Clipboard.Text = null;
        review.Secret.Use.Execute(null);
        world.Loop.Until(() => !review.Secret.IsReading, "the clipboard");
        Same(Texts.SecretNothing, review.Secret.WrongText, "an empty clipboard");
    }

    /// As a link has them.
    private static string Link(string settings) => $"otpauth://totp/Acme:alice?secret={Secret}&{settings}";

    private static void ChosenSettings()
    {
        var world = new World();
        var review = world.Review();
        (review.UserName, review.Password) = ("alice", Password);
        That(!review.HasFormat, "a format without a code");
        review.Secret.Text = Secret;
        Same(new CodeSettings(6, 30, "sha1"), review.Secret.Settings, "settings of a secret alone");
        That(!review.Secret.ShowsSettings && review.HasFormat, "the settings are in the way");

        review.Secret.ToggleSettings.Execute(null);
        That(review.Secret.ShowsSettings, "the settings are not shown");
        review.Secret.Period = "60";
        Same(Code(Start, Link("period=60")), review.Secret.Code!.Current, "code with another period");
        review.Secret.DigitsIndex = 2;
        Same(Code(Start, Link("period=60&digits=8")), review.Secret.Code!.Current, "code with more digits");
        review.Secret.AlgorithmIndex = 1;
        var all = Link("period=60&digits=8&algorithm=SHA256");
        Same(Code(Start, all), review.Secret.Code!.Current, "code with another algorithm");
        Same(string.Format(Texts.SecretAdded, 8, 60) + " · SHA-256", review.Secret.AddedText, "text");
        world.Pass(55);
        Same(Code(Start.AddSeconds(55), all), review.Secret.Code!.Current, "code after a while");

        foreach (var wrong in new[] { "", "0", "601", "-30", "1.5", "99999999999", "a minute" })
        {
            review.Secret.Period = wrong;
            That(review.Secret.IsPeriodWrong && !review.IsComplete, $"“{wrong}” is taken as a period");
            Same(Texts.CorrectPeriodToFinish, review.NextStep, "next step");
            Same(60, review.Secret.Settings.Period, "period");
        }
        review.Secret.Period = " 60 ";
        review.FormatIndex = (int)CodeFormat.Prepend;
        review.Add.Execute(null);
        world.Restart();
        var work = world.Find("Work");
        Same((new CodeSettings(8, 60, "sha256"), CodeFormat.Prepend), (work.Codes, work.Format), "saved settings");
        world.Connect(work);
        Same(Code(world.Time.GetUtcNow(), all) + Password, world.Service.Connects.Single().Secret, "sign-in");

        // One that is added after another begins anew, and those of a link are in view.
        review = world.Review();
        review.Secret.Text = all;
        That(review.Secret.ShowsSettings, "the settings of the link are not shown");
        Same(("60", 2, 1), (review.Secret.Period, review.Secret.DigitsIndex, review.Secret.AlgorithmIndex), "settings of the link");
        review.Secret.Period = "";
        review.Secret.Remove.Execute(null);
        That(!review.Secret.IsPeriodWrong && !review.Secret.ShowsSettings, "settings without a secret");
        review.Secret.Text = Secret;
        Same((new CodeSettings(), "30"), (review.Secret.Settings, review.Secret.Period), "settings of the next secret");
    }

    private static void SettingsLimits()
    {
        bool Takes(string settings)
        {
            try { return World.Library.ReadSecret(Link(settings)) != null; }
            catch (RefusedInput) { return false; }
        }
        foreach (var period in new[] { 0, 1, CodeSettings.MaxPeriod, CodeSettings.MaxPeriod + 1 })
            Same(Takes($"period={period}"), CodeSettings.ReadPeriod($"{period}") != null, $"a period of {period} s");
        Same(string.Join(' ', Enumerable.Range(0, 20).Where(digits => Takes($"digits={digits}"))), string.Join(' ', CodeSettings.AllDigits), "digits");
        foreach (var algorithm in CodeSettings.AllAlgorithms)
            Same(algorithm, World.Library.ReadSecret(Link($"algorithm={CodeSettings.NameOf(algorithm)}")).Settings!.Algorithm, "algorithm");
    }

    private static void OtherPeriod()
    {
        var world = new World();
        var work = world.Add();
        string Stored() => (string)System.Text.Json.Nodes.JsonNode.Parse(world.Files.Contents["profiles/work.json"])!["code_secret"]!;
        var stored = Stored();
        var link = Link("period=60");

        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        That(!edit.Secret.ShowsSettings, "the settings are in the way");
        edit.Secret.Period = "60";
        Same(Code(Start, link), edit.Secret.Code!.Current, "the code in the editor");
        Same(Code(Start), work.Code!.Current, "the code of the profile before Save");
        var count = world.Protector.GivenOut.Count;
        world.Pass(300);
        That(world.Protector.GivenOut.Count - count <= 17, "the secret is decrypted more often than there are codes");
        Same(Code(world.Time.GetUtcNow(), link), edit.Secret.Code!.Current, "the code in the editor after a while");
        edit.Secret.Period = "6000";
        That(!edit.CanSave, "a wrong period can be saved");
        edit.Close.Execute(null);
        Same(new CodeSettings(), work.Codes, "settings after Cancel");

        work.Edit.Execute(null);
        edit = (EditState)world.App.Dialog!;
        edit.Secret.Period = "60";
        edit.Save.Execute(null);
        Same(Code(world.Time.GetUtcNow(), link), work.Code!.Current, "the code after Save");
        Same(stored, Stored(), "the encrypted secret");
        That(world.Protector.GivenOut.All(IsWiped), "something decrypted was not wiped");
        world.Restart();
        work = world.Find("Work");
        Same(new CodeSettings(Period: 60), work.Codes, "settings after a restart");
        world.Connect(work);
        Same(Password + Code(world.Time.GetUtcNow(), link), world.Service.Connects.Single().Secret, "sign-in");

        // The editor shows them, and keeps them when something else is changed.
        work.Edit.Execute(null);
        edit = (EditState)world.App.Dialog!;
        Same((true, "60", string.Format(Texts.SecretAdded, 6, 60)), (edit.Secret.ShowsSettings, edit.Secret.Period, edit.Secret.AddedText), "the editor");
        edit.Name = "Office";
        edit.Save.Execute(null);
        Same(60, world.Find("Office").Codes.Period, "period");

        // A new secret alone says nothing about them, so those of the profile stay, as on the Mac.
        world.Find("Office").Edit.Execute(null);
        edit = (EditState)world.App.Dialog!;
        edit.Secret.Remove.Execute(null);
        edit.Secret.Text = Secret;
        Same((true, "60", Code(world.Time.GetUtcNow(), link)), (edit.Secret.ShowsSettings, edit.Secret.Period, edit.Secret.Code!.Current), "what the editor shows of a new secret");
        // Nor does it get those of a link that was tried before it.
        edit.Secret.Remove.Execute(null);
        edit.Secret.Text = Link("digits=8&period=20");
        Same(new CodeSettings(8, 20), edit.Secret.Settings, "settings of the link");
        edit.Secret.Remove.Execute(null);
        edit.Secret.Text = Secret;
        edit.Save.Execute(null);
        Same(new CodeSettings(Period: 60), world.Find("Office").Codes, "settings of a new secret");
        // A link brings all of its own, also those that nobody wrote into it.
        world.Find("Office").Edit.Execute(null);
        edit = (EditState)world.App.Dialog!;
        edit.Secret.Remove.Execute(null);
        edit.Secret.Text = Link("digits=8");
        edit.Save.Execute(null);
        Same(new CodeSettings(8), world.Find("Office").Codes, "settings of a new link");
    }

    private static void CodeFollows()
    {
        var world = new World();
        var work = world.Add();
        for (var second = 0; second < 95; second += 5)
        {
            var now = world.Time.GetUtcNow();
            Same((Code(now), Code(now.AddSeconds(30))), (work.Code!.Current, work.Code.Next), $"codes after {second} s");
            world.Pass(5);
        }
        var count = world.Protector.GivenOut.Count;
        world.Pass(300);
        That(world.Protector.GivenOut.Count - count <= 11, "the secret is decrypted more often than there are codes");
        world.Time.Set(Start.AddHours(-3));
        world.Pass(0.25);
        Same(Code(Start.AddHours(-3)), work.Code!.Current, "the code after the clock was set back");
    }

    private static void Separate()
    {
        var world = new World();
        var text = Profile.Replace("auth-user-pass\n", "auth-user-pass\nstatic-challenge \"Code\" 1\n");
        That(world.Review(text).Secret.IsMissing, "the review does not ask for the secret");
        var work = world.Add(text: text);
        world.Connect(work);
        string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        Same($"SCRV1:{Base64(Password)}:{Base64(Code(Start))}", world.Service.Connects.Single().Secret, "sign-in");
        Same((Code(Start), ""), (work.SeparateCode, work.AfterPassword), "what the page says");
    }

    private static void CertificateOnly()
    {
        var world = new World();
        var review = world.Review(Profile.Replace("auth-user-pass\n", ""));
        That(review is { SignsIn: false, IsComplete: true }, "the review asks for something");
        review.Add.Execute(null);
        world.Restart();
        var work = world.Find("Work");
        That(!work.SignsIn && !work.HasFailure, "it does not know it");
        world.Connect(work);
        var asked = world.Service.Connects.Single();
        Same((null, null, null), (asked.UserName, asked.Secret, asked.OneTime), "sign-in");
        That(work.IsUp, "it does not connect");
    }
}
