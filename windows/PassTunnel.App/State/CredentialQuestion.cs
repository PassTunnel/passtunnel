namespace PassTunnel.App.State;

/// Before a connect: what the profile does not save. It is used for this connect alone.
/// <param name="before">What the user has agreed to, once there is all that the connect needs: the end of another connection.</param>
public sealed class CredentialQuestion(ProfileState profile, AppState app, Action? before, IAppActions actions) : DialogState
{
    private string password = "", code = "";

    public ProfileState Profile => profile;
    public override string Title => string.Format(Texts.ConnectTo, profile.Name);
    public bool AsksPassword => profile.AsksPassword;
    public bool AsksCode => profile.AsksCode;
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
        before?.Invoke();
        actions.Connect(profile, givenPassword, givenCode);
    });
    public override Command Close => new(() => app.Dialog = null);
}
