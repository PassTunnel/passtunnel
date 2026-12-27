using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// A password or a code that is not saved, and the question for it at each connect.
internal static class AskChecks
{
    private const string Typed = "typed Tr0ub4dor", TypedCode = "731264";

    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("the profiles of 0.9.2 open and stay as they are", OldStore),
        ("a password that is not saved is asked for and sent", AsksPassword),
        ("a code that is not saved is asked for and sent", AsksCode),
        ("both are asked for, and sent as if they were saved", AsksBoth),
        ("a server with a field for the code gets a typed one there", AsksSeparately),
        ("what is typed is in no file, text or notification, and is wiped", LeavesNothing),
        ("a saved password is gone once the user does not want it saved", Gone),
        ("a password can be saved again", SavedAgain),
        ("another file keeps what is asked", KeepsAsking),
        ("without all that is asked nothing is sent", Incomplete),
        ("a cancelled question changes nothing", Cancelled),
        ("a refused sign-in is not repeated, and the next try asks again", Refused),
        ("with a typed password a code is still used only once", UsedOnce),
        ("a wait for a code with a typed password can be cancelled", CancelWait),
        ("a connection the app has lost costs no second question", LostConnection),
        ("a cancel while a lost connection is found sends nothing and ends nothing", CancelLost),
        ("another connection that came up meanwhile is asked about", OtherMeanwhile),
        ("what was sent is not in what the server says of it", Echoed),
        ("version 0.9.2 does not take a profile that asks, and all others", OlderVersion),
        ("the question opens the window when it comes from the tray", FromTray),
        ("a form that is open is not lost to the question", KeepsForm),
        ("closing the window cancels the question", WindowClosed),
        ("the first connection stays until all is typed for the second", Switches)
    ];

    private static (World, ProfileState) Ready(bool password, bool code, string text = Profile)
    {
        var world = new World();
        var review = world.Review(text);
        (review.Name, review.UserName, review.AsksPassword, review.AsksCode) = ("Work", "alice", password, code);
        if (!password) review.Password = Password;
        if (!code) review.Secret.Text = Secret;
        That(review.IsComplete, $"not complete: {review.NextStep}");
        review.Add.Execute(null);
        world.Loop.Settle();
        return (world, world.Find("Work"));
    }

    private static CredentialQuestion Question(World world) =>
        world.App.Dialog as CredentialQuestion ?? throw new CheckFailed($"no question, but {world.App.Dialog}");

    private static void Answer(World world, string? password = null, string? code = null)
    {
        var question = Question(world);
        if (password != null) question.Password = password;
        if (code != null) question.Code = code;
        question.Connect.Execute(null);
        world.Loop.Settle();
    }

    private static JsonNode Stored(World world, string id = "work") => JsonNode.Parse(world.Files.Contents[$"profiles/{id}.json"])!;

    private static void OldStore()
    {
        var files = new FakeFiles();
        foreach (var (name, content) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "store-0.9.2.json")))!)
            files.Contents[name] = Convert.FromBase64String(content);
        var before = files.Copy();
        var world = new World(files);
        Same("Work Lab Data Center Certificate", string.Join(' ', world.App.Profiles.Select(profile => profile.Name)), "profiles");
        That(!world.App.HasDamaged && world.App.Profiles.All(profile => profile is { IsVpn: true, Asks: false, HasNoFailure: true }), "one is damaged or asks");
        foreach (var (name, content) in before.Contents) That(files.Contents[name].AsSpan().SequenceEqual(content), $"{name} was changed");
        Same((true, false, true, false), (world.Find("Work").HasCode, world.Find("Lab").HasCode, world.Find("Data Center").HasCode, world.Find("Certificate").SignsIn), "what they have");
        Same((60, 8, "sha256"), (world.Find("Data Center").Codes.Period, world.Find("Data Center").Codes.Digits, world.Find("Data Center").Codes.Algorithm), "settings of a code");
        Same(2, world.App.Settings.ClearCodeIndex, "a setting");

        // Its list of used codes can be read: a lost one would make this wait.
        world.Pass(21);
        world.Connect(world.Find("Work"));
        Same(Password + Code(Start.AddSeconds(21)), world.Service.Connects.Single().Secret, "sign-in");
        world.Disconnect(world.Find("Work"));
        world.Connect(world.Find("Lab"));
        Same(Password, world.Service.Connects.Last().Secret, "sign-in without a code");
        world.Disconnect(world.Find("Lab"));
        world.Connect(world.Find("Certificate"));
        Same((null, null), (world.Service.Connects.Last().UserName, world.Service.Connects.Last().Secret), "with a certificate only");
    }

    private static void AsksPassword()
    {
        var (world, work) = Ready(password: true, code: false);
        That(work is { AsksPassword: true, AsksCode: false, HasCode: true, HasPassword: false }, "what the page knows");
        Same(("ask", "totp", true), ((string?)Stored(world)["profile"]!["password_mode"], (string?)Stored(world)["profile"]!["otp_mode"], Stored(world)["password"] == null), "file");
        world.Restart();
        world.Connect(world.Find("Work"));
        That(Question(world) is { AsksPassword: true, AsksCode: false, CanConnect: false } && !world.Service.Connects.Any(), "it does not ask first");
        Answer(world, password: " " + Typed);
        That(world.App.Dialog == null && world.Find("Work").IsUp, "it does not connect");
        // As typed, also with a space in front.
        Same(("alice", " " + Typed + Code(Start), true), Sent(world), "sign-in");
    }

    private static void AsksCode()
    {
        var (world, work) = Ready(password: false, code: true);
        That(work is { AsksPassword: false, AsksCode: true, HasCode: false }, "what the page knows");
        Same(("keychain", "ask", true), ((string?)Stored(world)["profile"]!["password_mode"], (string?)Stored(world)["profile"]!["otp_mode"], Stored(world)["code_secret"] == null), "file");
        Same(("123456", "Format: Append · asks for the code when connecting"), (work.ExampleAfter, work.ReceivesNote), "what the server receives");
        world.Connect(work);
        That(Question(world) is { AsksPassword: false, AsksCode: true }, "it asks for something else");
        // As many apps show it.
        Answer(world, code: " 731 264 ");
        Same(("alice", Password + TypedCode, true), Sent(world), "sign-in");
    }

    private static void AsksBoth()
    {
        var (world, work) = Ready(password: true, code: true);
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        That(edit is { HasFormat: true, CanSave: true }, "the format of a typed code cannot be chosen");
        edit.FormatIndex = (int)CodeFormat.Prepend;
        edit.Save.Execute(null);
        world.Connect(work);
        Answer(world, Typed, TypedCode);
        Same(("alice", TypedCode + Typed, true), Sent(world), "sign-in");
    }

    private static void AsksSeparately()
    {
        var (world, work) = Ready(password: false, code: true, Profile + "static-challenge \"Code\" 1\n");
        Same("123456", work.SeparateCode, "example");
        world.Connect(work);
        Answer(world, code: TypedCode);
        var typed = world.Service.Connects.Single().Secret!;
        var expected = $"SCRV1:{Convert.ToBase64String(Encoding.UTF8.GetBytes(Password))}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(TypedCode))}";
        Same(expected, typed, "sign-in");
    }

    private static (string?, string?, bool?) Sent(World world) =>
        world.Service.Connects.Single() is var asked ? (asked.UserName, asked.Secret, asked.OneTime) : default;

    private static void LeavesNothing()
    {
        foreach (var isRefused in new[] { false, true })
        {
            var (world, work) = Ready(password: true, code: true);
            if (isRefused) world.Service.AnswerConnect(new("sign_in_refused", "AUTH_FAILED", true));
            world.Desktop.IsWindowVisible = false;
            world.Connect(work);
            var question = Question(world);
            Answer(world, Typed, TypedCode);
            Same(("", ""), (question.Password, question.Code), "the closed question");
            if (isRefused) world.Actions.CopyDetails(work);
            else
            {
                // A drop, with its notification.
                world.Service.Status = new("not_connected", "the server no longer answers");
                world.Pass(10);
            }
            ProfileChecks.NotOnDisk(world, Typed, TypedCode);
            var shown = string.Join('\n', [.. work.Activity.Select(entry => entry.Text), .. world.Desktop.Notices.Select(notice => $"{notice}"), world.Clipboard.Text ?? "", work.Spoken, work.ReceivesSpoken]);
            // Not even the half of the code that is shown of a generated one.
            foreach (var secret in new[] { Typed, TypedCode, TypedCode[..3] }) That(!shown.Contains(secret), $"what was typed is in a text: {shown}");
            That(shown.Contains("Sending alice / ••••••••+••• •••"), "the activity does not say that a code was sent");
            var asked = world.Service.Connects.Single().Original;
            That(ProfileChecks.IsWiped(asked.Secret!) && world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
            world.Restart();
            That(world.Find("Work") is { Asks: true }, "it does not ask after a restart");
        }
    }

    private static void Gone()
    {
        var world = new World();
        var work = world.Add();
        That(Stored(world)["password"] != null && Stored(world)["code_secret"] != null, "they were not saved");
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Password = "typed before the choice";
        (edit.AsksPassword, edit.AsksCode) = (true, true);
        Same("", edit.Password, "what was typed before the choice");
        That(Stored(world)["password"] != null, "gone before Save");
        edit.Save.Execute(null);
        That(world.App.Dialog == null && Stored(world)["password"] == null && Stored(world)["code_secret"] == null, "still in the file");
        That(work is { HasCode: false, HasPassword: false, Code: null }, "still on the page");
        world.Restart();
        world.Connect(world.Find("Work"));
        That(Question(world) is { AsksPassword: true, AsksCode: true }, "it does not ask");
        That(!world.Service.Connects.Any(), "something was sent");

        // A disk that takes nothing: the user is told, and nothing is said to be gone that is not.
        var other = new World();
        work = other.Add();
        work.Edit.Execute(null);
        edit = (EditState)other.App.Dialog!;
        edit.AsksPassword = true;
        other.Files.Fails = _ => true;
        edit.Save.Execute(null);
        That(other.App.Dialog == edit && edit.Problem != null && !work.AsksPassword, "a failure is not said");
    }

    private static void SavedAgain()
    {
        var (world, work) = Ready(password: true, code: true);
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        (edit.AsksPassword, edit.AsksCode) = (false, false);
        That(!edit.CanSave, "it can be saved without a password");
        edit.Password = Password;
        edit.Secret.Text = Secret;
        edit.Save.Execute(null);
        world.Connect(work);
        Same(("alice", Password + Code(Start), true), Sent(world), "sign-in");
    }

    private static void KeepsAsking()
    {
        var (world, work) = Ready(password: true, code: true);
        foreach (var (name, text, signsIn) in new[] { ("new.ovpn", Profile.Replace("1194", "443"), true), ("other.ovpn", Profile.Replace("auth-user-pass\n", ""), false) })
        {
            work.Edit.Execute(null);
            var edit = (EditState)world.App.Dialog!;
            world.Actions.ReplaceFile(edit, Write(name, text));
            world.Loop.Until(() => edit.File == name, "the new file");
            That(edit.CanSave, "it cannot be saved");
            edit.Save.Execute(null);
            Same((signsIn, signsIn, signsIn), (work.SignsIn, work.AsksPassword, work.AsksCode), "what is asked");
        }
        world.Connect(work);
        That(world.App.Dialog == null && world.Service.Connects.Single().Secret == null, "a certificate alone asks for something");
    }

    private static void Incomplete()
    {
        var (world, work) = Ready(password: true, code: true);
        world.Connect(work);
        foreach (var (password, code) in new[] { ("", ""), (Typed, ""), (Typed, "  "), ("", TypedCode) })
        {
            Answer(world, password, code);
            That(world.App.Dialog is CredentialQuestion { CanConnect: false } && !world.Service.Connects.Any(), $"“{password}” and “{code}” are enough");
        }
    }

    private static void Cancelled()
    {
        var (world, work) = Ready(password: true, code: false);
        world.Connect(work);
        var question = Question(world);
        question.Password = Typed;
        question.Close.Execute(null);
        world.Loop.Settle();
        Same((null, ""), (world.App.Dialog, question.Password), "after the cancel");
        That(work is { Connection: Connection.None, HasNoActivity: true } && !world.Service.Connects.Any(), "something happened");
        // The code was not used up.
        world.Connect(work);
        Answer(world, Typed);
        That(work.IsUp, "it has to wait");
    }

    private static void Refused()
    {
        var (world, work) = Ready(password: true, code: true);
        world.Service.AnswerConnect(new("sign_in_refused", "AUTH_FAILED", true));
        world.Connect(work);
        Answer(world, Typed, TypedCode);
        world.Pass(120);
        Same((1, FailureKind.SignInRejected), (world.Service.Connects.Count(), Failed(work).Kind), "tries");
        That(world.App.Dialog == null && work.Failure!.Facts.All(fact => fact.Title != Texts.ChangedPassword), "a saved password is blamed");
        work.Act.Execute(null);
        That(Question(world) is { Password: "", Code: "" }, "the next try does not ask anew");
    }

    private static void UsedOnce()
    {
        var (world, work) = Ready(password: true, code: false);
        world.Connect(work);
        Answer(world, Typed);
        world.Disconnect(work);
        world.Connect(work);
        Answer(world, Typed);
        Same(20, (work.Connection as Connection.WaitingForCode)?.Seconds, "seconds to wait");
        Same(1, world.Service.Connects.Count(), "connects before the next code");
        world.Pass(21);
        Same($"{Typed}{Code(Start)} {Typed}{Code(Start.AddSeconds(21))}", string.Join(' ', world.Service.Connects.Select(asked => asked.Secret)), "sign-ins");
    }

    private static void CancelWait()
    {
        var (world, work) = Ready(password: true, code: false);
        world.Connect(work);
        Answer(world, Typed);
        world.Disconnect(work);
        world.Connect(work);
        Answer(world, Typed);
        world.Disconnect(work);
        world.Pass(60);
        That(work.Connection is Connection.None && world.Service.Connects.Count() == 1, "it went on");
    }

    private static void LostConnection()
    {
        var (world, work) = Ready(password: true, code: true);
        world.Service.Put(FakeService.Connected with { ProfileId = work.Id, Since = Start });
        world.Connect(work);
        Answer(world, Typed, TypedCode);
        That(work.IsUp && world.App.Dialog == null, "it is not connected");
        Same($"{Typed}{TypedCode}", string.Join(' ', world.Service.Connects.Select(asked => asked.Secret)), "sign-ins");
    }

    private static void CancelLost()
    {
        var wrong = new List<string>();
        foreach (var (asksPassword, asksCode, text) in new[]
            { (true, true, Profile), (false, true, Profile), (true, false, Profile), (false, false, Profile), (false, false, Profile.Replace("auth-user-pass\n", "")) })
        foreach (var hasSecret in new[] { true, false })
        {
            var world = new World();
            var review = world.Review(text);
            (review.Name, review.UserName, review.AsksPassword, review.AsksCode) = ("Work", "alice", asksPassword, asksCode);
            if (!asksPassword) review.Password = Password;
            if (!asksCode && hasSecret) review.Secret.Text = Secret;
            review.Add.Execute(null);
            var work = world.Find("Work");
            var looking = new TaskCompletionSource<Reply>();
            world.Service.Put(FakeService.Connected with { ProfileId = work.Id, Since = Start });
            world.Service.AnswersStatus = () => looking.Task;
            world.Connect(work);
            if (work.Asks) Answer(world, Typed, TypedCode);
            Same("connect", string.Join(' ', world.Service.Ops.Where(op => op != "status")), "requests before the cancel");
            world.Actions.Disconnect(work);
            world.Service.AnswersStatus = null;
            looking.SetResult(world.Service.Status);
            world.Loop.Settle();
            world.Pass(60);
            if (world.Service.Connects.Count() != 1 || work.Connection is not Connection.None || world.Service.Of(work.Id) == null)
                wrong.Add($"password asked: {asksPassword}, code asked: {asksCode}, secret: {hasSecret}, signs in: {work.SignsIn}");
        }
        That(wrong.Count == 0, "sent or ended after the cancel: " + string.Join("; ", wrong));
    }

    private static void OtherMeanwhile()
    {
        var (world, work) = Ready(password: true, code: false, text: Overlapping);
        var lab = world.Add("Lab", secret: null, text: Overlapping);
        var office = world.Add("Office", secret: null, text: Overlapping);
        world.Connect(work);
        lab.IsSwitchedOn = true;
        world.Loop.Settle();
        That(lab.IsUp, "the other one does not connect");
        Answer(world, Typed);
        That(lab.IsUp && world.App.Dialog is OverlapQuestion && world.Service.Connects.Count() == 1, "the other one was ended without a question");
        ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
        Answer(world, Typed);
        That(work.IsUp && !lab.IsActive, "it did not switch");

        // Agreed to end one, and it is another by now: with a question for a password in between, and without.
        foreach (var target in new[] { work, lab })
        {
            foreach (var profile in world.App.Profiles) world.Disconnect(profile);
            var first = target == work ? lab : work;
            world.Connect(first);
            if (first.Asks) Answer(world, Typed);
            world.Pass(31);
            That(first.IsUp, "the first one is not up");
            world.Connect(target);
            if (target.Asks) ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
            world.Disconnect(first);
            world.Actions.Connect(office);
            world.Loop.Settle();
            if (target.Asks) Answer(world, Typed);
            else ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
            world.Loop.Settle();
            That(office.IsUp && !target.IsActive && world.App.Dialog is OverlapQuestion, $"the third one was ended without a question, for {target.Name}");
            ((OverlapQuestion)world.App.Dialog!).Close.Execute(null);
        }
    }

    private static void Echoed()
    {
        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        const string odd = "pass \"wörd\" <&> 100%+/\\";
        foreach (var isTyped in new[] { true, false })
        foreach (var separately in new[] { true, false })
        foreach (var password in new[] { Typed, odd })
        {
            var code = isTyped ? TypedCode : Code(Start);
            var both = separately ? $"SCRV1:{Base64(password)}:{Base64(code)}" : password + code;
            foreach (var (name, echo) in new[]
            {
                ("the password", password), ("in capitals", password.ToUpperInvariant()), ("the code", code), ("the code in halves", $"{code[..3]} {code[3..]}"), ("all", both),
                ("the code with a line", $"{code[..3]}-{code[3..]}"), ("the code in pairs", $"{code[..2]}.{code[2..4]}.{code[4..]}"), ("the code letter by letter", string.Join('_', code.ToCharArray())),
                ("the code with a long line", $"{code[..3]}\u2013{code[3..]}"),
                ("Base64", Base64(password)), ("Base64 of all", Base64(both)), ("Base64 of the code", Base64(code)), ("Base64 with the name", Base64("alice:" + password)),
                ("Base64 with another name", Base64("al:" + password)), ("Base64 for addresses", Base64(password).Replace('+', '-').Replace('/', '_').TrimEnd('=')),
                ("percent signs", Uri.EscapeDataString(password)), ("a form", System.Net.WebUtility.UrlEncode(password)), ("HTML", System.Net.WebUtility.HtmlEncode(password)),
                ("JSON", JsonSerializer.Serialize(password).Trim('"')), ("hex", Convert.ToHexString(Encoding.UTF8.GetBytes(password))), ("the start", password[..^2]),
            })
            foreach (var reply in new[]
            {
                // The start alone is what is left of a longer text that was cut.
                new Reply("sign_in_refused", name == "the start" ? "bad: " + echo : $"bad: {echo} (alice)", true), new Reply("sign_in_unavailable", $"try again, {echo}", true),
                new Reply("dns_not_allowed", $"dhcp-option DOMAIN {echo}", true)
            })
            {
                var world = new World();
                var review = world.Review(separately ? Profile + "static-challenge \"Code\" 1\n" : Profile);
                (review.Name, review.UserName, review.AsksPassword, review.AsksCode) = ("Work", "alice", isTyped, isTyped);
                if (!isTyped) (review.Password, review.Secret.Text) = (password, Secret);
                review.Add.Execute(null);
                var work = world.Find("Work");
                world.Service.AnswerConnect(reply);
                world.Desktop.IsWindowVisible = false;
                world.Connect(work);
                if (isTyped) Answer(world, password, code);
                world.Actions.CopyDetails(work);
                That(work.HasFailure && world.Clipboard.Text != null, "no failure");
                var shown = string.Join('\n', [Failed(work).Reason, work.Failure!.Message, .. work.Failure.Facts.Select(fact => fact.Title + fact.Detail), world.Clipboard.Text,
                    .. work.Activity.Select(entry => entry.Text), .. world.Desktop.Notices.Select(notice => $"{notice.Title} {notice.Text}")]);
                That(!shown.Contains(echo, StringComparison.OrdinalIgnoreCase), $"{name} is shown after {reply.Code}: {shown}");
            }
        }

        // And the other way round: typed in groups, and said in one.
        var (other, plain) = Ready(password: true, code: true);
        other.Service.AnswerConnect(new("sign_in_refused", $"wrong value {TypedCode}", true));
        other.Connect(plain);
        Answer(other, Typed, $"{TypedCode[..3]}-{TypedCode[3..]}");
        That(Failed(plain).Reason?.Contains(TypedCode) != true, "a code that was typed in groups is shown");

        // The words of a server that repeats nothing stay.
        (other, plain) = Ready(password: true, code: true);
        other.Service.AnswerConnect(new("sign_in_refused", "account locked until 18:00", true));
        other.Connect(plain);
        Answer(other, Typed, TypedCode);
        Same("account locked until 18:00", Failed(plain).Reason, "reason");

        // What a server pushes, and what it says later, when nothing is known any more of what was sent.
        (other, plain) = Ready(password: true, code: true);
        other.Service.AnswerConnect(other.Service.Status = FakeService.Connected with { LeftOut = [$"route {Typed} (not a network)", "route 10.30.0.0/16"] });
        other.Connect(plain);
        Answer(other, Typed, TypedCode);
        Same("•••|route 10.30.0.0/16", string.Join('|', plain.NotSet), "what was left out");
        other.Service.Status = new("sign_in_refused", $"wrong: {Typed}{TypedCode}", true);
        other.Pass(5);
        That(Failed(plain) is { Kind: FailureKind.SignInRejected, Reason: null }, "what was sent is shown after the connection was up");
    }

    private static void OlderVersion()
    {
        var world = new World();
        var work = world.Add();
        void Has(int version, string what)
        {
            Same(version, (int)Stored(world)["version"]!, what);
            world.Restart();
            That(!world.App.HasDamaged && !world.Find("Work").HasFailure, $"{what}: this version does not take it");
            work = world.Find("Work");
        }
        void Change(bool asksPassword, bool asksCode)
        {
            work.Edit.Execute(null);
            var edit = (EditState)world.App.Dialog!;
            (edit.AsksPassword, edit.AsksCode) = (asksPassword, asksCode);
            if (!asksPassword) edit.Password = Password;
            edit.Save.Execute(null);
            That(world.App.Dialog == null, "not saved");
        }
        Has(1, "everything saved");
        Change(false, true);
        Has(2, "the code asked, the password saved");
        Change(true, false);
        Has(2, "the password asked");
        Change(false, false);
        Has(1, "nothing asked any more");
    }

    private static void FromTray()
    {
        var (world, work) = Ready(password: true, code: false);
        world.Desktop.IsWindowVisible = false;
        var told = 0;
        work.PropertyChanged += (_, e) => told += e.PropertyName is null or "" or nameof(ProfileState.IsSwitchedOn) ? 1 : 0;
        work.IsSwitchedOn = true;
        That(world.Desktop.IsWindowVisible && Question(world).Profile == work, "the window does not ask");
        That(!work.IsSwitchedOn && told > 0, "the switch in the tray stays on");
        // A second click keeps what was typed since.
        Question(world).Password = Typed;
        work.IsSwitchedOn = true;
        Same(Typed, Question(world).Password, "what was typed");

        // A profile with everything saved needs no window.
        var other = new World();
        var saved = other.Add();
        other.Desktop.IsWindowVisible = false;
        saved.IsSwitchedOn = true;
        other.Loop.Settle();
        That(saved.IsUp && !other.Desktop.IsWindowVisible, "the window opens for nothing");
    }

    private static void KeepsForm()
    {
        var (world, work) = Ready(password: true, code: false);
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Name = "Office";
        world.Desktop.IsWindowVisible = false;
        work.IsSwitchedOn = true;
        That(world.App.Dialog == edit && edit.Name == "Office" && world.Desktop.IsWindowVisible, "the form is lost or not shown");
    }

    private static void WindowClosed()
    {
        var (world, work) = Ready(password: true, code: false);
        world.Connect(work);
        var question = Question(world);
        question.Password = Typed;
        world.App.WindowClosed();
        Same((null, ""), (world.App.Dialog, question.Password), "after the window was closed");
        work.Edit.Execute(null);
        world.App.WindowClosed();
        That(world.App.Dialog is EditState, "a form is lost with the window");
    }

    private static void Switches()
    {
        var (world, work) = Ready(password: true, code: false, text: Overlapping);
        var lab = world.Add("Lab", secret: null);
        world.Connect(lab);
        world.Connect(work);
        ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
        world.Loop.Settle();
        That(Question(world).Profile == work && lab.IsUp, "the first one was ended before the answer");
        Question(world).Close.Execute(null);
        That(lab.IsUp, "a cancel ends the first one");
        world.Connect(work);
        ((OverlapQuestion)world.App.Dialog!).Switch.Execute(null);
        Answer(world, Typed);
        That(work.IsUp && !lab.IsActive, "it did not switch");
    }
}
