namespace PassTunnel.App.State;

/// Before a connect: what the profile does not save. It is used for this connect alone.
/// <param name="agreed">What the user has answered before about other connections.</param>
public sealed class CredentialQuestion(ProfileState profile, Agreed agreed, AppState app) : DialogState
{
    private readonly SignInTarget? target = profile.Target;
    private string password = "", code = "";

    public ProfileState Profile => profile;
    public override string Title => string.Format(Texts.ConnectTo, profile.Name);

    /// For Cisco AnyConnect with the server and the user: it can come from the tray, while the window shows another profile.
    public string Text => target == null ? Texts.OnlyNotSaved : string.Format(Texts.OnlyNotSavedFor, target.Address, target.UserName);
    public bool AsksPassword => profile.AsksPassword;

    /// Not one that the server asks for itself: that is typed when it does (`CodeQuestion`).
    public bool AsksCode => profile.AsksCodeBefore;
    public string Password { get => password; set => Set(ref password, value); }
    public string Code { get => code; set => Set(ref code, value); }

    /// Without the space that many apps show in the middle of it.
    private string Digits => string.Concat(code.Where(letter => !char.IsWhiteSpace(letter)));

    public bool CanConnect => (!AsksPassword || password.Length > 0) && (!AsksCode || Digits.Length > 0);

    public override void Forget() => (password, code) = ("", "");

    public Command Connect => new(() =>
    {
        if (!CanConnect) return;
        var (givenPassword, givenCode) = (AsksPassword ? password : null, AsksCode ? Digits : null);
        app.Dialog = null;
        // What was typed for one server or user is for no other. Then it is asked anew.
        if (target != null && profile.Target?.IsSameAs(target) != true) app.Connect(profile, agreed);
        else app.Connect(profile, agreed, (givenPassword, givenCode));
    });
    public override Command Close => new(() => app.Dialog = null);
}
