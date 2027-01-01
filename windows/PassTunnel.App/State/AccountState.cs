namespace PassTunnel.App.State;

/// The form of an account: a new one, or one that is saved. Only the name is needed, as on the Mac.
public sealed class AccountState : FormState
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private string name, userName, password = "";
    private bool removesPassword;
    private string? problem;
    private readonly (string Name, string UserName) seen;

    public AccountState(ProfileState? profile, AppState app, IAppActions actions) : base(profile)
    {
        (this.app, this.actions, Profile) = (app, actions, profile);
        (name, userName) = (profile?.Name ?? "", profile?.UserName ?? "");
        seen = (name, userName);
        Secret = new SecretState(actions, profile?.Codes) 
        {
            IsSaved = profile?.HasSecret == true, IsProtected = profile?.IsProtected == true, Code = profile?.IsProtected == true ? null : profile?.Code,
            OptionalText = Texts.SecretOptionalAccount
        };
        Secret.PropertyChanged += (_, _) => Changed();
        if (profile != null) actions.CheckHello(this);
    }

    public override ProfileState? Profile { get; }
    public override SecretState Secret { get; }
    public string Name { get => name; set => Set(ref name, ProfileState.ShortName(value)); }
    public string UserName { get => userName; set => Set(ref userName, value); }

    /// As in `EditState`: null if the user has not changed it.
    public string? NewName => name.Trim() is var now && (Profile == null || now != seen.Name) ? now : null;
    public string? NewUserName => userName.Trim() is var now && (Profile == null || now != seen.UserName) ? now : null;

    /// Empty: a saved one stays.
    public string Password { get => password; set => Set(ref password, value); }
    public string PasswordHint => removesPassword ? "" : HasSaved ? Texts.SavedPassword : Texts.Optional;
    public bool CanRemovePassword => HasSaved && password.Length == 0;
    public bool RemovesPassword { get => removesPassword; set => Set(ref removesPassword, value); }
    public bool TakesPassword => !removesPassword;
    private bool HasSaved => Profile?.HasPassword == true;
    protected override bool HasSomethingSaved => password.Length > 0 || HasSaved && !removesPassword || Secret.IsThere;

    /// A new one is saved first.
    public bool OffersHello => Profile != null;

    /// Why it could not be saved.
    public string? Problem { get => problem; set => Set(ref problem, value); }

    public override void Forget()
    {
        base.Forget();
        Secret.Forget();
        password = "";
    }

    public override string Title => Profile == null ? Texts.NewAccount : string.Format(Texts.EditProfile, Profile.Name);
    public string SaveText => Profile == null ? Texts.AddAccount : Texts.Save;
    public bool CanDelete => Profile != null;
    public bool CanSave => !IsSaving && name.Trim().Length > 0 && Secret is { IsWrong: false, IsReading: false, IsPeriodWrong: false };

    public Command Save => new(async () =>
    {
        if (!CanSave) return;
        Secret.Finish();
        if (Secret.IsWrong || await Saving(() => actions.Save(this)) is not { } saved || app.Dialog != this) return;
        app.Dialog = null;
        app.Selected = saved;
    });
    public Command Delete => new(() => Profile?.Delete.Execute(null));
    public override Command Close => CloseIn(app);
}
