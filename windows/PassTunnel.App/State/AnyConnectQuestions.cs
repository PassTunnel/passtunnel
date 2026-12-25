using System.Text.Json.Serialization;

namespace PassTunnel.App.State;

/// Whom a sign-in to a Cisco AnyConnect server is for, as the profile was when it began. The user can change the profile meanwhile. So what comes of the
/// sign-in, a question or an offer, names this one, and changes nothing in a profile that is about another.
public sealed record SignInTarget(string Host, int Port, string UserGroup, string Group, string UserName, string Pin)
{
    /// "vpn.example.com:8443/engineering", without the usual port.
    [JsonIgnore] public string Address => HostText + (Port == 443 ? "" : $":{Port}") + (UserGroup.Length == 0 ? "" : "/" + UserGroup);

    /// "vpn.example.com:443", as `ProfileState.Server`.
    [JsonIgnore] public string Server => $"{HostText}:{Port}";
    private string HostText => Host.Contains(':') ? $"[{Host}]" : Host;

    public bool IsSameAs(SignInTarget other) => string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) && this with { Host = "" } == other with { Host = "" };

    /// Whether the same networks can be expected from both.
    public bool IsSameNetworkAs(SignInTarget other) => (this with { UserName = "", Pin = "" }).IsSameAs(other with { UserName = "", Pin = "" });
}

/// What a server asks for in the middle of a sign-in, and what the user has to say to it.
/// <param name="Target">Where the code goes.</param>
/// <param name="Words">The server's own, or null.</param>
/// <param name="IsClear">It wants a code. Otherwise it can also be that the password, or the last code, was wrong: servers often say that with nothing but the
/// same question again. No code is sent then unless the user says so.</param>
/// <param name="MakesCode">The app makes the code, and the user only says whether it goes.</param>
public sealed record CodeRequest(SignInTarget Target, string? Words, bool IsClear = true, bool MakesCode = false);

/// The server of a Cisco AnyConnect profile asks for the one-time code, and the profile does not save a secret, or it is not clear what the server wants. The
/// sign-in waits for the answer.
/// <param name="answer">Called once: with the code, empty if the app makes it, or with null when the user gives up.</param>
public sealed class CodeQuestion(ProfileState profile, CodeRequest request, Action<string?> answer) : DialogState
{
    private string code = "";
    private bool isAnswered;

    public ProfileState Profile => profile;
    public override string Title => string.Format(Texts.CodeFor, profile.Name);
    public string Text => string.Format(request switch
    {
        { IsClear: true } => Texts.CodeAskedNow,
        { MakesCode: true } => Texts.CodeAskedUnclearMakes,
        _ => Texts.CodeAskedUnclear
    }, request.Target.Address, request.Target.UserName);
    public string? Words => request.Words;
    public bool HasWords => !string.IsNullOrWhiteSpace(Words);

    /// Otherwise there is only a yes or no. Then Return says nothing: the dialog comes by itself, while the user may be typing somewhere else.
    public bool TypesCode => !request.MakesCode;
    public string SendText => TypesCode ? Texts.SendCode : Texts.SendNewCode;
    public string Code { get => code; set => Set(ref code, value); }

    /// Without the space that many apps show in the middle of it.
    private string Digits => string.Concat(code.Where(letter => !char.IsWhiteSpace(letter)));
    public bool CanSend => !TypesCode || Digits.Length > 0;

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
        Answer(TypesCode ? Digits : "");
        profile.App.Dialog = null;
    });
    public override Command Close => new(() => profile.App.Dialog = null);
}

/// What the user can trust after a sign-in that ended because of the server's certificate.
/// <param name="Pin">The key that the server showed, `pin-sha256:` and 44 characters.</param>
public sealed record TrustOffer(SignInTarget Target, string Pin)
{
    /// The key that the profile trusted. Empty if it trusted none.
    public string Replaces => Target.Pin;
    public bool IsChange => Replaces.Length > 0;
}

/// The groups of the server, after a sign-in that ended for want of one.
/// <param name="Names">As the server lists them. It can have said none.</param>
public sealed record GroupOffer(SignInTarget Target, IReadOnlyList<string> Names);

/// Before a profile trusts a key. Nothing is ever trusted without it.
public sealed class TrustQuestion(ProfileState profile, TrustOffer offer, IAppActions actions) : DialogState
{
    private string? problem;

    public override string Title => string.Format(Texts.TrustQuestion, offer.Target.Address);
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
public sealed class GroupQuestion(ProfileState profile, GroupOffer offer, IAppActions actions) : DialogState
{
    private string? chosen, problem;

    public override string Title => string.Format(Texts.GroupQuestion, profile.Name);
    public string Text => string.Format(Texts.GroupQuestionText, offer.Target.Address);
    public IReadOnlyList<string> Groups => offer.Names;
    public string? Chosen { get => chosen; set => Set(ref chosen, value); }
    public bool CanConnect => chosen != null;
    public string? Problem { get => problem; private set => Set(ref problem, value); }

    public Command Connect => new(() =>
    {
        if (chosen == null || (Problem = actions.UseGroup(profile, offer, chosen)) != null) return;
        var app = profile.App;
        app.Dialog = null;
        app.Connect(profile);
    });
    public override Command Close => new(() => profile.App.Dialog = null);
}
