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
        ("a file that cannot be used is refused with a reason", Refused),
        ("a file may name others in its folder", NamesOthers),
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
        foreach (var (name, content) in world.Files.Contents)
        {
            var text = Encoding.Latin1.GetString(content);
            // What is encrypted is in Base64.
            foreach (var part in text.Split('"').Where(part => part.Length > 40))
                if (Convert.TryFromBase64String(part, new byte[part.Length], out var length) && length > 0) text += Encoding.Latin1.GetString(Convert.FromBase64String(part));
            foreach (var secret in secrets) That(!text.Contains(secret, StringComparison.OrdinalIgnoreCase), $"a secret is in {name}");
        }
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

    private static bool IsWiped(byte[] value) => value.All(part => part == 0);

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
            ("\"id\": \"work\"", "\"id\": \"other\"")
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
        world.Actions.Delete(work);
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
        world.Actions.Delete(work);
        world.Loop.Settle();
        Same("disconnect", world.Service.Ops.Last(), "a connected one is disconnected first");
        That(world.App.IsEmpty && !world.Files.Contents.Keys.Any(name => name.StartsWith("profiles/")), "it is still there");

        work = world.Add();
        world.Pass(30);
        world.Connect(work);
        world.Service.Disconnect = () => Task.FromException<Reply>(new ServiceFailure(null, true));
        world.Actions.Delete(work);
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
        Same((8, 60.0), (review.Secret.Digits, review.Secret.Code!.Period), "settings from the link");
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
        Same(Texts.SecretNothing, review.Secret.WrongText, "an empty clipboard");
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
