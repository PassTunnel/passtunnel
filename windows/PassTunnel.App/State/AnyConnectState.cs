namespace PassTunnel.App.State;

/// The settings of a Cisco AnyConnect profile that the form shows as text and switches.
/// <param name="Server">As the user pasted it: `https://vpn.example.com:8443/engineering`.</param>
/// <param name="Pin">The key of the server that the profile trusts, or empty.</param>
/// <param name="Format">Of the password and the code in one field, also when the code goes separately now.</param>
/// <param name="Template">For `CodeFormat.Custom`.</param>
public sealed record AnyConnectFields(
    string Server = "", string Group = "", string Pin = "", bool TlsOnly = false, bool SendsCodeSeparately = true, CodeFormat Format = CodeFormat.Append, string Template = "");

/// The form of a Cisco AnyConnect profile: a new one, one from a shared file, or one that is saved.
public sealed class AnyConnectState : FormState
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private string name = "", userName = "", password = "", server, group, pin;
    private bool tlsOnly, asksPassword, asksCode, reconnects;
    private int formatIndex;
    private string? problem;

    /// <param name="saved">Null for a new one.</param>
    public AnyConnectState(ProfileState? saved, AnyConnectFields fields, AppState app, IAppActions actions)
    {
        (this.app, this.actions, Profile) = (app, actions, saved);
        (server, group, pin, tlsOnly) = (fields.Server, fields.Group, fields.Pin, fields.TlsOnly);
        if (saved != null)
        {
            (name, userName) = (saved.Name, saved.UserName);
            (asksPassword, asksCode, reconnects) = (saved.AsksPassword, saved.AsksCode, saved.Reconnects);
        }
        formatIndex = fields.SendsCodeSeparately ? 0 : 1 + (int)fields.Format;
        Formats = [Texts.FormatAsked, .. ProfileState.FormatNames(fields.Format == CodeFormat.Custom ? fields.Template : null).Select(format => string.Format(Texts.FormatTogether, format))];
        Secret = new SecretState(actions, saved?.Codes) { IsSaved = saved?.HasSecret == true, Code = saved?.Code, OptionalText = Texts.SecretOptionalAnyConnect };
        Secret.PropertyChanged += (_, _) => Changed();
    }

    public override ProfileState? Profile { get; }
    public override SecretState Secret { get; }

    /// A shared file as it was read, for whoever read it.
    public object? Source { get; init; }

    /// "From Work.passtunnel", or null.
    public string? From { get; init; }
    public bool IsShared => From != null;

    /// What the profile has from a Mac and this version does not do. It stays in the profile.
    public IReadOnlyList<string> Notes { get; init; } = [];
    public bool HasNotes => Notes.Count > 0;

    public string Name { get => name; set => Set(ref name, ProfileState.ShortName(value)); }
    public string Server { get => server; set { problem = null; Set(ref server, value); } }
    public string Group { get => group; set => Set(ref group, value); }
    public string UserName { get => userName; set => Set(ref userName, value); }
    public string Pin { get => pin; set => Set(ref pin, value); }
    public bool TlsOnly { get => tlsOnly; set => Set(ref tlsOnly, value); }

    /// Empty: a saved one stays.
    public string Password { get => password; set => Set(ref password, value); }
    public string PasswordHint => HasSaved ? Texts.SavedPassword : "";
    private bool HasSaved => Profile is { HasPassword: true, AsksPassword: false };
    private bool IsPasswordMissing => !asksPassword && !HasSaved && password.Length == 0;

    /// Then nothing of it is saved, and what was typed is gone.
    public bool AsksPassword
    {
        get => asksPassword;
        set
        {
            if (value) password = "";
            Set(ref asksPassword, value);
        }
    }

    /// Then no secret is needed, and what is still being read for one must not bring one later.
    public bool AsksCode
    {
        get => asksCode;
        set
        {
            if (value) Secret.StopReading();
            Set(ref asksCode, value);
        }
    }
    public string AskPasswordWhy => Texts.AskPasswordWhy + (HasSaved ? " " + Texts.AskPasswordRemoves : "");
    public string AskCodeWhy => (SendsCodeSeparately ? Texts.AskCodeWhyServer : Texts.AskCodeWhy) + (Profile is { HasCode: true } ? " " + Texts.AskCodeRemoves : "");

    /// The first is the server's own question, as most have it. Then the password and the code in one field, in the order of `CodeFormat`.
    public IReadOnlyList<string> Formats { get; }
    public int FormatIndex { get => formatIndex; set { if (value >= 0) Set(ref formatIndex, value); } }
    public bool SendsCodeSeparately => formatIndex == 0;
    public CodeFormat Format => (CodeFormat)Math.Max(0, formatIndex - 1);
    public bool HasFormat => asksCode || Secret.IsAdded || Secret.IsRequired;

    /// Without the user there is nobody to ask. What was chosen comes back when nothing is asked any more.
    public bool CanReconnect => !asksPassword && !asksCode;
    public bool Reconnects { get => reconnects && CanReconnect; set { if (CanReconnect) Set(ref reconnects, value); } }
    public string ReconnectWhy => CanReconnect ? Texts.ReconnectWhyAnyConnect : Texts.ReconnectAsks;

    /// Why it could not be saved.
    public string? Problem { get => problem; set => Set(ref problem, value); }

    public override void Forget()
    {
        Secret.Forget();
        password = "";
    }

    public override string Title => Profile == null ? Texts.NewAnyConnect : string.Format(Texts.EditProfile, Profile.Name);
    public string SaveText => Profile == null ? Texts.AddProfile : Texts.Save;
    public bool CanDelete => Profile != null;
    public bool IsActive => Profile is { IsActive: true };

    /// What applies when. A sign-in or a connection goes on with what it began with, so the server of that is named.
    public string ActiveNote => Profile?.ServerInUse is { } now ? string.Format(Texts.EditInUse, now) : Texts.EditConnected;

    /// What is still to do. An editor has it all already, so only a new one says it.
    public string? NextStep => name.Trim().Length == 0 ? Texts.AddNameToFinish
        : server.Trim().Length == 0 ? Texts.AddServerToFinish
        : userName.Trim().Length == 0 ? Texts.AddUserToFinish
        : IsPasswordMissing ? Texts.AddPasswordToFinish
        : asksCode ? null
        : Secret.IsWrong || Secret.IsMissing || Secret.IsReading ? Texts.AddSecretToFinish
        : Secret.IsPeriodWrong ? Texts.CorrectPeriodToFinish : null;
    public bool CanSave => NextStep == null;

    public Command Save => new(() =>
    {
        if (!CanSave) return;
        if (!asksCode) Secret.Finish();
        if (!asksCode && Secret.IsWrong || actions.Save(this) is not { } saved) return;
        app.Dialog = null;
        app.Selected = saved;
    });
    public Command Delete => new(() => Profile?.Delete.Execute(null));
    public override Command Close => new(() => app.Dialog = null);
}
