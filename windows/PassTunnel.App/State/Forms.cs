namespace PassTunnel.App.State;

/// The field for the code secret, in the review and in the editor. The secret itself is only in `Text`, and only until it was read.
public sealed class SecretState(IAppActions actions) : Observable
{
    private string text = "";
    private CodeState? code;
    private bool isWrong, isRequired;
    private int digits = 6;

    public string Text
    {
        get => text;
        set { Set(ref text, value); actions.ReadSecret(this); }
    }

    /// The code of the secret that was added, to compare with an authenticator app.
    public CodeState? Code { get => code; set => Set(ref code, value); }
    public int Digits { get => digits; set => Set(ref digits, value); }
    public bool IsWrong { get => isWrong; set => Set(ref isWrong, value); }

    /// The profile says that the server asks for a code.
    public bool IsRequired { get => isRequired; set => Set(ref isRequired, value); }

    public bool IsAdded => code != null;
    public bool IsNotAdded => code == null;
    public bool IsMissing => IsRequired && IsNotAdded && !isWrong;
    public bool IsOptional => !IsRequired && IsNotAdded && !isWrong;
    public string AddedText => string.Format(Texts.SecretAdded, digits, code?.Period);
    public Command Paste => new(() => actions.PasteSecret(this));
    public Command Remove => new(() => { text = ""; Code = null; });
}

/// The review of a file before it becomes a profile.
public sealed class ReviewState : Observable
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private string name = "", userName = "", password = "";

    public ReviewState(AppState app, IAppActions actions)
    {
        (this.app, this.actions) = (app, actions);
        Secret = new SecretState(actions);
        Secret.PropertyChanged += (_, _) => Changed();
    }

    public required string FileName { get; init; }
    public required string Folder { get; init; }
    public required string Server { get; init; }
    public required string Transport { get; init; }

    /// "CA, client certificate and key, inside the file"
    public required string Certificates { get; init; }
    public IReadOnlyList<ProfileLine> Skipped { get; init; } = [];
    public bool SkipsScripts { get; init; }
    public bool SkipsWindowsOptions { get; init; }

    public string Name { get => name; set => Set(ref name, value); }
    public string UserName { get => userName; set => Set(ref userName, value); }
    public string Password { get => password; set => Set(ref password, value); }
    public SecretState Secret { get; }

    public string Title => string.Format(Texts.Review, FileName);
    public string Subtitle => string.Format(Texts.ReviewFrom, Folder);
    public string SignIn => Secret.IsRequired ? Texts.SignInWithCode : Texts.SignInPassword;
    public bool HasSkipped => Skipped.Count > 0;
    public string SkippedTitle => Skipped.Count == 1 ? Texts.SkippedOne : string.Format(Texts.SkippedMany, Skipped.Count);

    private string?[] Missing =>
    [
        name.Trim().Length == 0 ? Texts.AddNameToFinish : null,
        userName.Trim().Length == 0 ? Texts.AddUserToFinish : null,
        password.Length == 0 ? Texts.AddPasswordToFinish : null,
        Secret.IsWrong || Secret.IsMissing ? Texts.AddSecretToFinish : null
    ];

    public bool IsComplete => Missing.All(text => text == null);
    public string? NextStep => Missing.FirstOrDefault(text => text != null);
    public string MissingText => IsComplete ? Texts.NothingMissing
        : string.Format(Texts.MissingOf, Missing.Count(text => text != null), Secret.IsRequired || Secret.IsWrong ? 4 : 3);

    public Command Add => new(() => { if (IsComplete) app.Selected = actions.Add(this); });
    public Command Cancel => new(app.StartAdd);
}

/// The dialogs over the window. One at a time.
public abstract class DialogState : Observable
{
    public abstract string Title { get; }

    /// A form instead of a question.
    public virtual bool IsWide => false;

    /// Escape, and the button Cancel.
    public abstract Command Close { get; }
}

/// The editor of a saved profile. Nothing changes until Save.
public sealed class EditState : DialogState
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private string name, userName, password = "", file;
    private int formatIndex;

    public EditState(ProfileState profile, AppState app, IAppActions actions)
    {
        (this.app, this.actions, Profile) = (app, actions, profile);
        (name, userName, file, formatIndex) = (profile.Name, profile.UserName, profile.FileName, (int)profile.Format);
        Secret = new SecretState(actions) { Code = profile.Code };
        Secret.PropertyChanged += (_, _) => Changed();
    }

    public ProfileState Profile { get; }
    public string Name { get => name; set => Set(ref name, value); }
    public string UserName { get => userName; set => Set(ref userName, value); }

    /// Empty: the saved one stays.
    public string Password { get => password; set => Set(ref password, value); }
    public string File { get => file; set => Set(ref file, value); }
    public SecretState Secret { get; }
    public int FormatIndex { get => formatIndex; set => Set(ref formatIndex, value); }
    public IReadOnlyList<string> Formats { get; } = [.. Enum.GetValues<CodeFormat>().Select(ProfileState.FormatName)];

    public override string Title => string.Format(Texts.EditProfile, Profile.Name);
    public override bool IsWide => true;
    public string FileText => $"{Profile.Server} · {Profile.Transport}";
    public bool IsActive => Profile.IsActive;
    public bool CanSave => name.Trim().Length > 0 && userName.Trim().Length > 0 && !Secret.IsWrong;

    public Command Save => new(() =>
    {
        if (!CanSave) return;
        actions.Save(this);
        app.Dialog = null;
    });
    public Command Delete => Profile.Delete;
    public override Command Close => new(() => app.Dialog = null);
}

public sealed class DeleteQuestion(ProfileState profile, AppState app, IAppActions actions) : DialogState
{
    public override string Title => string.Format(Texts.DeleteQuestion, profile.Name);
    public bool IsActive => profile.IsActive;
    public Command Delete => new(() => { app.Dialog = null; actions.Delete(profile); });
    public override Command Close => new(() => app.Dialog = null);
}

/// Before a second connection: there is one at a time.
public sealed class SwitchQuestion(ProfileState from, ProfileState to, AppState app, IAppActions actions) : DialogState
{
    public override string Title => string.Format(Texts.SwitchQuestion, to.Name);
    public string Text => string.Format(Texts.SwitchText, from.Name);
    public string SwitchText => string.Format(Texts.SwitchTo, to.Name);
    public Command Switch => new(() => { app.Dialog = null; actions.Disconnect(from); actions.Connect(to); });
    public override Command Close => new(() => app.Dialog = null);
}
