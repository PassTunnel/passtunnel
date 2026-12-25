namespace PassTunnel.App.State;

/// The server of a Cisco AnyConnect profile asks for the one-time code, and the profile does not save a secret. The sign-in waits for the answer.
/// <param name="Words">The server's own, or null.</param>
/// <param name="answer">Called once: with the code, or with null when the user gives up.</param>
public sealed class CodeQuestion(ProfileState profile, string? words, Action<string?> answer) : DialogState
{
    private string code = "";
    private bool isAnswered;

    public ProfileState Profile => profile;
    public override string Title => string.Format(Texts.CodeFor, profile.Name);
    public string? Words => words;
    public bool HasWords => !string.IsNullOrWhiteSpace(words);
    public string Code { get => code; set => Set(ref code, value); }

    /// Without the space that many apps show in the middle of it.
    private string Digits => string.Concat(code.Where(letter => !char.IsWhiteSpace(letter)));
    public bool CanSend => Digits.Length > 0;

    /// However the dialog goes away, the sign-in does not wait any longer.
    public override void Forget()
    {
        code = "";
        Answer(null);
    }

    private void Answer(string? value)
    {
        if (isAnswered) return;
        isAnswered = true;
        answer(value);
    }

    public Command Send => new(() =>
    {
        if (!CanSend) return;
        Answer(Digits);
        profile.App.Dialog = null;
    });
    public override Command Close => new(() => profile.App.Dialog = null);
}

/// What the user can trust after a sign-in that ended because of the server's certificate. Only for the server of the profile as it was then.
/// <param name="Pin">The key that the server showed, `pin-sha256:` and 44 characters.</param>
/// <param name="Replaces">The key that the profile trusted. Empty if it trusted none.</param>
public sealed record TrustOffer(string Host, int Port, string UserGroup, string Pin, string Replaces)
{
    public bool IsChange => Replaces.Length > 0;
}

/// Before a profile trusts a key. Nothing is ever trusted without it.
public sealed class TrustQuestion(ProfileState profile, TrustOffer offer, IAppActions actions) : DialogState
{
    private string? problem;

    public override string Title => string.Format(Texts.TrustQuestion, profile.Server);
    public string Text => string.Format(offer.IsChange ? Texts.TrustReplaces : Texts.TrustText, profile.Name);
    public string Pin => offer.Pin;
    public string Replaces => offer.Replaces;
    public bool IsChange => offer.IsChange;
    public string Warning => offer.IsChange ? Texts.KeyChangedCheck : Texts.TrustCheck;
    public string TrustText => offer.IsChange ? Texts.ReplaceKey : Texts.TrustServer;
    public string? Problem { get => problem; private set => Set(ref problem, value); }

    public Command Trust => new(() =>
    {
        if ((Problem = actions.Trust(profile, offer)) == null) profile.App.Dialog = null;
    });
    public override Command Close => new(() => profile.App.Dialog = null);
}

/// The server has several groups, and the profile names none of them.
/// <param name="groups">As the server lists them.</param>
public sealed class GroupQuestion(ProfileState profile, IReadOnlyList<string> groups, IAppActions actions) : DialogState
{
    private string? chosen, problem;

    public override string Title => string.Format(Texts.GroupQuestion, profile.Name);
    public IReadOnlyList<string> Groups => groups;
    public string? Chosen { get => chosen; set => Set(ref chosen, value); }
    public bool CanConnect => chosen != null;
    public string? Problem { get => problem; private set => Set(ref problem, value); }

    public Command Connect => new(() =>
    {
        if (chosen == null || (Problem = actions.UseGroup(profile, chosen)) != null) return;
        var app = profile.App;
        app.Dialog = null;
        app.Connect(profile);
    });
    public override Command Close => new(() => profile.App.Dialog = null);
}
