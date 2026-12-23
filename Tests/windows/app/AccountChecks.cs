using System.Text.Json.Nodes;
using PassTunnel.App.State;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Accounts: a user name, a password and a code without a VPN.
internal static class AccountChecks
{
    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("an account is added with any of its parts", AnyMix),
        ("an account is stored as the library has it", Stored),
        ("an account needs a name and a secret that can be read", Needs),
        ("the parts of an account are copied, kept out of the history and cleared", Copies),
        ("an account cannot connect", NeverConnects),
        ("an account is changed", Changed),
        ("a password that is taken from an account is gone", RemovesPassword),
        ("a deleted account is gone", Deleted),
        ("secrets of an account of another user are said and can be entered again", Unreadable),
        ("a code secret that cannot be read can be removed", RemovesUnreadable),
        ("a damaged account is named", Damaged)
    ];

    internal static ProfileState Add(World world, string name = "Mail", string userName = "alice@example.com", string password = Password, string secret = Secret)
    {
        world.App.StartAdd();
        ((AddState)world.App.Page).NewAccount.Execute(null);
        var form = (AccountState)world.App.Dialog!;
        (form.Name, form.UserName, form.Password) = (name, userName, password);
        if (secret != "") form.Secret.Text = secret;
        form.Save.Execute(null);
        world.Loop.Settle();
        That(world.App.Dialog == null && world.App.Selected?.Name == name, $"not added: {form.Problem}");
        return world.App.Selected!;
    }

    private static AccountState Edit(World world, ProfileState account)
    {
        account.Edit.Execute(null);
        return (AccountState)world.App.Dialog!;
    }

    private static JsonNode File(World world, string id = "mail") => JsonNode.Parse(world.Files.Contents[$"profiles/{id}.json"])!;

    private static void AnyMix()
    {
        for (var parts = 0; parts < 8; parts++)
        {
            var (hasUser, hasPassword, hasCode) = ((parts & 1) != 0, (parts & 2) != 0, (parts & 4) != 0);
            var world = new World();
            world.Add();
            Add(world, userName: hasUser ? "alice" : "", password: hasPassword ? Password : "", secret: hasCode ? Secret : "");
            for (var i = 0; i < 2; i++)
            {
                var account = world.Find("Mail");
                Same((true, hasUser, hasPassword, hasCode), (account.IsAccount, account.HasUserName, account.HasPassword, account.HasCode), "parts");
                Same(hasCode ? Code(Start) : null, account.Code?.Current, "code");
                Same(hasUser ? "alice" : "Account", account.RowStatus, "row");
                Same((hasUser || hasPassword || !hasCode, !hasCode), (account.ShowsSignIn, account.ShowsNoCode), "cards");
                That(!world.App.HasDamaged && world.App.Profiles is [{ IsVpn: true }, { IsAccount: true }], "the list");
                world.Restart();
            }
        }
    }

    private static void Stored()
    {
        var world = new World();
        Add(world, secret: "otpauth://totp/Acme:alice?secret=JBSWY3DPEHPK3PXP&digits=8&period=60&algorithm=SHA256");
        var profile = File(world)["profile"]!;
        Same(("code", "keychain", "totp"), ((string?)profile["type"], (string?)profile["password_mode"], (string?)profile["otp_mode"]), "fields");
        Same((8, 60, "sha256"), ((int)profile["totp"]!["digits"]!, (int)profile["totp"]!["period"]!, (string?)profile["totp"]!["algorithm"]), "settings of the code");
        That(File(world)["config"] == null, "it has a configuration");
        ProfileChecks.NotOnDisk(world, Password, Secret);
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        Add(world, "Printer", password: "", secret: "");
        Same(("none", "none"), ((string?)File(world, "printer")["profile"]!["password_mode"], (string?)File(world, "printer")["profile"]!["otp_mode"]), "of one without secrets");
    }

    private static void Needs()
    {
        var world = new World();
        world.App.StartAccount();
        var form = (AccountState)world.App.Dialog!;
        That(!form.CanSave && !form.CanDelete, "it can be saved without a name");
        form.Name = "  ";
        That(!form.CanSave, "spaces are a name");
        form.Name = "Mail";
        That(form.CanSave, "a name is not enough");
        form.Secret.Text = "482 913 is not one";
        form.Save.Execute(null);
        That(world.App.Dialog == form && form.Secret.IsWrong && world.App.IsEmpty, "a wrong secret is taken");
        form.Close.Execute(null);
        That(world.App.Dialog == null && world.Files.Contents.Count == 0, "a cancel saves something");

        world.App.StartAccount();
        form = (AccountState)world.App.Dialog!;
        form.Name = "Mail";
        world.Files.Fails = _ => true;
        form.Save.Execute(null);
        That(world.App.Dialog == form && form.Problem != null && world.App.IsEmpty, "a full disk is not said");
    }

    private static void Copies()
    {
        var world = new World();
        var account = Add(world);
        foreach (var (copy, expected, isCopied) in new (Command, string, Func<bool>)[]
        {
            (account.CopyUserName, "alice@example.com", () => account.UserNameCopied), (account.CopyPasswordAlone, Password, () => account.PasswordAloneCopied),
            (account.CopyCode, Code(Start), () => account.CodeCopied)
        })
        {
            copy.Execute(null);
            Same((expected, true, true), (world.Clipboard.Text, world.Clipboard.IsSecret, isCopied()), "copied");
        }
        world.Pass(300);
        Same((null, false), (world.Clipboard.Text, account.PasswordAloneCopied), "after a while");
        That(world.Protector.GivenOut.All(ProfileChecks.IsWiped), "something was not wiped");
        That(!account.CanCopyPasswordAndCode, "both together are for a VPN");

        // What it does not have leaves the clipboard alone.
        var empty = Add(world, "Printer", "", "", "");
        world.Clipboard.Put("something else", isSecret: false);
        foreach (var copy in new[] { empty.CopyUserName, empty.CopyPasswordAlone, empty.CopyCode, empty.CopyPassword }) copy.Execute(null);
        Same("something else", world.Clipboard.Text, "clipboard");
    }

    private static void NeverConnects()
    {
        var world = new World();
        var account = Add(world);
        account.Act.Execute(null);
        account.IsSwitchedOn = true;
        world.App.Connect(account);
        world.Actions.Connect(account);
        world.Pass(5);
        That(world.App.Dialog == null && account is { IsActive: false, HasNoActivity: true, ShowsAccount: true, ShowsOff: false }, "something happened");
        That(!world.Service.Connects.Any(), "the service was asked");
        // It is in nobody's way.
        var work = world.Add();
        world.Connect(work);
        That(work.IsUp && world.App.Dialog == null, "another profile does not connect");
    }

    private static void Changed()
    {
        var world = new World();
        var account = Add(world);
        var form = Edit(world, account);
        That(form is { CanDelete: true, Password: "", CanRemovePassword: true } && form.Secret.IsAdded, "the form of a saved one");
        form.Name = "Office mail";
        form.Save.Execute(null);
        account.CopyPasswordAlone.Execute(null);
        Same(("Office mail", Password, Code(Start)), (account.Name, world.Clipboard.Text, account.Code?.Current), "what was not changed");

        form = Edit(world, account);
        (form.UserName, form.Password) = ("bob", "another one");
        form.Secret.Remove.Execute(null);
        form.Save.Execute(null);
        world.Restart();
        account = world.Find("Office mail");
        account.CopyPasswordAlone.Execute(null);
        Same(("bob", "another one", false), (account.UserName, world.Clipboard.Text, account.HasCode), "what was changed");
        That(File(world)["code_secret"] == null, "the removed secret is still in the file");
    }

    private static void RemovesPassword()
    {
        var world = new World();
        var account = Add(world);
        var form = Edit(world, account);
        form.RemovesPassword = true;
        form.Save.Execute(null);
        That(!account.HasPassword && File(world)["password"] == null && (string?)File(world)["profile"]!["password_mode"] == "none", "it is still there");
        Same(Code(Start), account.Code?.Current, "the code");
        form = Edit(world, account);
        That(!form.CanRemovePassword, "there is none to remove");
        form.Password = Password;
        form.Save.Execute(null);
        That(account.HasPassword && (string?)File(world)["profile"]!["password_mode"] == "keychain", "it cannot be saved again");

        // Typed after the choice: the new one counts.
        form = Edit(world, account);
        form.RemovesPassword = true;
        form.Password = "another one";
        form.Save.Execute(null);
        account.CopyPasswordAlone.Execute(null);
        Same("another one", world.Clipboard.Text, "the new password");
    }

    private static void Deleted()
    {
        var world = new World();
        var account = Add(world);
        account.Delete.Execute(null);
        var question = (DeleteQuestion)world.App.Dialog!;
        Same(Texts.DeleteAccountText, question.Text, "question");
        question.Delete.Execute(null);
        world.Loop.Settle();
        That(world.App.IsEmpty && !world.Files.Contents.Keys.Any(name => name.StartsWith("profiles/")), "it is still there");
    }

    private static void Unreadable()
    {
        var world = new World();
        Add(world);
        var other = new World(world.Files, new FakeProtector("bob"));
        var account = other.Find("Mail");
        Same(FailureKind.Unreadable, Failed(account).Kind, "failure");
        account.CopyPasswordAlone.Execute(null);
        Same(null, other.Clipboard.Text, "clipboard");
        var form = Edit(other, account);
        form.Password = Password;
        form.Secret.Remove.Execute(null);
        form.Secret.Text = Secret;
        form.Save.Execute(null);
        That(account.HasNoFailure && account.Code?.Current == Code(Start), "it is not well again");
    }

    private static void RemovesUnreadable()
    {
        var world = new World();
        Add(world);
        world.Add();
        world.Protector = new FakeProtector("bob");
        world.Restart();
        var account = world.Find("Mail");
        var form = Edit(world, account);
        That(form.Secret is { IsAdded: false, IsLost: true }, "the form does not say that there is one");
        form.Password = Password;
        form.Save.Execute(null);
        That(account.HasFailure && File(world)["code_secret"] != null, "a secret is gone that nobody removed");

        form = Edit(world, account);
        form.Secret.Remove.Execute(null);
        That(!form.Secret.IsLost, "it is still offered");
        form.Save.Execute(null);
        That(account.HasNoFailure && File(world)["code_secret"] == null && (string?)File(world)["profile"]!["otp_mode"] == "none", "it is still there");

        var work = world.Find("Work");
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        That(edit.Secret.IsLost, "the form of a VPN does not say that there is one");
        world.Actions.ReplaceFile(edit, Write("again.ovpn", Profile));
        world.Loop.Until(() => edit.File == "again.ovpn", "the file");
        edit.Password = Password;
        edit.Secret.Remove.Execute(null);
        edit.Save.Execute(null);
        That(work.HasNoFailure && !work.HasCode && File(world, "work")["code_secret"] == null, "it is still there, in the VPN");
        world.Restart();
        That(!world.App.HasDamaged && world.App.Profiles.All(profile => profile.HasNoFailure), "not after a restart");
    }

    private static void Damaged()
    {
        foreach (var (from, to) in new[] { ("\"type\": \"code\"", "\"type\": \"openvpn\""), ("\"config\": null", "\"config\": \"AAAA\""), ("\"type\": \"code\"", "\"type\": \"other\"") })
        {
            var world = new World();
            Add(world);
            var text = System.Text.Encoding.UTF8.GetString(world.Files.Contents["profiles/mail.json"]);
            That(text.Contains(from), $"no {from}");
            world.Files.Contents["profiles/mail.json"] = System.Text.Encoding.UTF8.GetBytes(text.Replace(from, to));
            world.Restart();
            That(world.App.IsEmpty && world.App.HasDamaged, $"{to} is taken");
        }
    }
}
