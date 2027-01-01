namespace PassTunnel.App.State;

/// The field for the code secret, in the review and in the editor. The secret itself is only in `Text`, and only until it was read.
public sealed partial class SecretState(IAppActions actions, CodeSettings? saved = null) : Observable
{
    private string text = "";
    private CodeState? code;
    private bool isWrong, isRequired;
    private CodeSettings settings = saved ?? new();
    private string period = $"{(saved ?? new()).Period}";
    private bool isOpen = IsUnusual(saved ?? new()), isOfLink;
    private string? wrongText;

    /// While the form is being saved.
    public bool IsLocked { get; set; }

    /// A secret that is typed is only read when the user says that it is complete: every 2 letters are a secret, too. One that
    /// comes all at once is pasted.
    public string Text
    {
        get => text;
        set
        {
            if (IsLocked) return;
            var isPasted = Inserted(text, value) > 1;
            reading = null;
            Set(ref text, value);
            IsWrong = false;
            if (isPasted) actions.ReadSecret(this);
        }
    }

    /// How much is new between what stayed at both ends.
    private static int Inserted(string old, string value)
    {
        var start = old.AsSpan().CommonPrefixLength(value);
        var end = 0;
        while (end < Math.Min(old.Length, value.Length) - start && old[^(end + 1)] == value[^(end + 1)]) end++;
        return value.Length - start - end;
    }

    /// The secret itself, for whoever read it.
    public IDisposable? Key { get; private set; }

    /// <param name="ofLink">What a link says about the codes. Null for a secret alone: then it is as the profile has it.</param>
    public void Accept(IDisposable key, CodeState first, CodeSettings? ofLink)
    {
        reading = null;
        Key?.Dispose();
        (Key, text, isWrong, IsRemoved, isOfLink) = (key, "", false, false, ofLink != null);
        var codes = ofLink ?? Saved;
        (settings, period, isOpen) = (codes, $"{codes.Period}", IsUnusual(codes));
        Code = first;
    }

    public void Refuse(string? why = null)
    {
        (reading, wrongText, isWrong) = (null, why, true);
        // Also when another reason was shown.
        Changed();
    }

    public void Forget()
    {
        reading = null;
        Key?.Dispose();
        (Key, text) = (null, "");
    }

    /// The code of the secret that was added, to compare with an authenticator app.
    public CodeState? Code { get => code; set => Set(ref code, value); }
    public bool IsWrong { get => isWrong; set => Set(ref isWrong, value); }

    /// The profile says that the server asks for a code.
    public bool IsRequired { get => isRequired; set => Set(ref isRequired, value); }

    /// One is saved, but Windows cannot decrypt it any more. It stays until it is removed or there is another one.
    public bool IsLost => IsSaved && !IsProtected && IsNotAdded && !IsRemoved;
    public bool IsSaved { get; init; }

    /// What is saved is only decrypted after Windows Hello has asked, so its code is not shown here.
    public bool IsProtected { get; init; }

    /// The saved one is there and stays.
    public bool IsHidden => IsSaved && IsProtected && IsNotAdded && !IsRemoved;

    /// The profile will have one.
    public bool IsThere => IsAdded || IsHidden;
    public bool IsAdded => code != null;
    public bool IsNotAdded => code == null;
    public bool IsMissing => IsRequired && !IsThere && !isWrong && !IsReading;
    public string OptionalText { get; init; } = Texts.SecretOptional;
    public bool IsOptional => !IsRequired && !IsThere && !isWrong && !IsReading;
    public string AddedText => string.Format(Texts.SecretAdded, settings.Digits, settings.Period)
        + (settings.Algorithm == new CodeSettings().Algorithm ? "" : " · " + CodeSettings.NameOf(settings.Algorithm));
    public string WrongText => wrongText ?? Texts.SecretWrong;

    /// The button beside the field pastes, or takes what was typed.
    public bool IsTyped => text.Length > 0;
    public string UseText => IsTyped ? Texts.UseSecret : Texts.Paste;
    public string UseSpoken => IsTyped ? Texts.UseSecretSpoken : Texts.PasteSecret;
    public Command Use => new(() => { if (IsTyped) Finish(); else actions.PasteSecret(this); });

    /// Also when the user goes on to another field.
    public void Finish()
    {
        if (IsTyped && IsNotAdded && !IsLocked) actions.ReadSecret(this);
    }

    /// The user took out the saved one.
    public bool IsRemoved { get; private set; }
    public Command Remove => new(() => { if (IsLocked) return; Forget(); IsRemoved = true; Code = null; Changed(); });

    // MARK: how it makes codes

    /// From the link, from the saved profile, or chosen here.
    public CodeSettings Settings
    {
        get => settings;
        private set
        {
            if (value == settings) return;
            settings = value;
            actions.ShowCode(this);
            Changed();
        }
    }

    /// Those of the profile, or the usual ones for a new one.
    public CodeSettings Saved { get; } = saved ?? new();

    /// What of them is to be saved: all that a link says, and otherwise only what was changed here. `passtunnel set` can have changed the others meanwhile.
    public CodeChange? NewSettings => !IsAdded ? null : new CodeChange(
        isOfLink || settings.Digits != Saved.Digits ? settings.Digits : null, isOfLink || settings.Period != Saved.Period ? settings.Period : null,
        isOfLink || settings.Algorithm != Saved.Algorithm ? settings.Algorithm : null);

    /// Few users ever need them. Those who do have them in view.
    public bool ShowsSettings => IsAdded && (isOpen || IsPeriodWrong);
    public string SettingsSpoken => ShowsSettings ? Texts.AdvancedHide : Texts.AdvancedShow;
    public Command ToggleSettings => new(() => Set(ref isOpen, !isOpen, nameof(ShowsSettings)));
    private static bool IsUnusual(CodeSettings settings) => settings != new CodeSettings();

    /// The usual ones to choose from. Any other can be typed.
    public IReadOnlyList<string> Periods { get; } = ["15", "30", "60"];

    /// As it is in the field. What is no period changes nothing, and has to be put right before the profile is saved.
    public string? Period
    {
        get => period;
        set
        {
            Set(ref period, value ?? "");
            if (CodeSettings.ReadPeriod(period) is { } seconds) Settings = settings with { Period = seconds };
        }
    }

    public bool IsPeriodWrong => IsAdded && CodeSettings.ReadPeriod(period) == null;
    public string PeriodWrongText => string.Format(Texts.PeriodWrong, CodeSettings.MaxPeriod);

    // A list that is going away says that nothing is chosen.
    public IReadOnlyList<string> DigitChoices { get; } = [.. CodeSettings.AllDigits.Select(digits => $"{digits}")];
    public int DigitsIndex
    {
        get => CodeSettings.AllDigits.ToList().IndexOf(settings.Digits);
        set { if (value >= 0) Settings = settings with { Digits = CodeSettings.AllDigits[value] }; }
    }

    public IReadOnlyList<string> Algorithms { get; } = [.. CodeSettings.AllAlgorithms.Select(CodeSettings.NameOf)];
    public int AlgorithmIndex
    {
        get => CodeSettings.AllAlgorithms.ToList().IndexOf(settings.Algorithm);
        set { if (value >= 0) Settings = settings with { Algorithm = CodeSettings.AllAlgorithms[value] }; }
    }
}

/// Files that a profile names and that are not in its folder. A profile from somebody else could take any file of the user into itself, and with
/// that to the server, so the user decides.
public sealed class OutsideFiles(IReadOnlyList<string> paths) : Observable
{
    private bool isAllowed;
    public string Text { get; } = string.Join('\n', paths);
    public string Title { get; } = paths.Count == 1 ? Texts.OutsideTitleOne : Texts.OutsideTitleMany;
    public string Why { get; } = paths.Count == 1 ? Texts.OutsideWhyOne : Texts.OutsideWhyMany;
    public string Allow { get; } = paths.Count == 1 ? Texts.OutsideAllowOne : Texts.OutsideAllowMany;
    public string ToFinish { get; } = paths.Count == 1 ? Texts.AllowOutsideToFinishOne : Texts.AllowOutsideToFinishMany;
    public bool IsAllowed { get => isAllowed; set => Set(ref isAllowed, value); }
}

/// The review of a file before it becomes a profile.
public sealed class ReviewState : Observable
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private readonly OutsideFiles? outside;
    private string name = "", userName = "", password = "";
    private string? problem;
    private bool asksPassword, asksCode;
    private int formatIndex;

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
    /// Null when there are none.
    public OutsideFiles? Outside
    {
        get => outside;
        init { if ((outside = value) != null) outside.PropertyChanged += (_, _) => Changed(); }
    }

    public IReadOnlyList<ProfileLine> Skipped { get; init; } = [];
    public bool SkipsScripts { get; init; }
    public bool SkipsWindowsOptions { get; init; }

    /// False for a file that has only its certificate.
    public bool SignsIn { get; init; } = true;

    /// The file as it was read, for whoever read it.
    public IDisposable? Source { get; init; }

    /// Why it could not be saved.
    public string? Problem { get => problem; set => Set(ref problem, value); }

    public void Forget()
    {
        Source?.Dispose();
        Secret.Forget();
        password = "";
    }

    public string Name { get => name; set => Set(ref name, ProfileState.ShortName(value)); }
    public string UserName { get => userName; set => Set(ref userName, value); }
    public string Password { get => password; set => Set(ref password, value); }
    public SecretState Secret { get; }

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
    public int FormatIndex { get => formatIndex; set => Set(ref formatIndex, value); }
    public IReadOnlyList<string> Formats => ProfileState.FormatNames;

    public string CodeLabel => asksCode ? Texts.OneTimeCode : Texts.CodeSecret;

    /// As in `EditState`.
    public bool HasFormat => SignsIn && !Secret.IsRequired && (asksCode || Secret.IsAdded);

    public string Title => string.Format(Texts.Review, FileName);
    public string Subtitle => string.Format(Texts.ReviewFrom, Folder);
    public string SignIn => !SignsIn ? Texts.SignInCertificate : Secret.IsRequired ? Texts.SignInWithCode : Texts.SignInPassword;
    public bool HasSkipped => Skipped.Count > 0;
    public string SkippedTitle => Skipped.Count == 1 ? Texts.SkippedOne : string.Format(Texts.SkippedMany, Skipped.Count);

    private string?[] Missing =>
    [
        outside is { IsAllowed: false } ? outside.ToFinish : null,
        name.Trim().Length == 0 ? Texts.AddNameToFinish : null,
        .. SignsIn ? MissingSignIn : []
    ];

    private string?[] MissingSignIn =>
    [
        userName.Trim().Length == 0 ? Texts.AddUserToFinish : null,
        password.Length == 0 && !asksPassword ? Texts.AddPasswordToFinish : null,
        asksCode ? null : Secret.IsWrong || Secret.IsMissing || Secret.IsReading ? Texts.AddSecretToFinish : Secret.IsPeriodWrong ? Texts.CorrectPeriodToFinish : null
    ];

    public bool IsComplete => Missing.All(text => text == null);
    public string? NextStep => problem ?? Missing.FirstOrDefault(text => text != null);
    public string MissingText => IsComplete ? Texts.NothingMissing
        : string.Format(
            Texts.MissingOf, Missing.Count(text => text != null),
            (outside == null ? 0 : 1) + (!SignsIn ? 1 : Secret.IsRequired || Secret.IsWrong || Secret.IsReading || Secret.IsPeriodWrong ? 4 : 3));

    public Command Add => new(() => { if (!asksCode) Secret.Finish(); if (IsComplete) app.Selected = actions.Add(this) ?? app.Selected; });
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

    /// Of what was typed, as soon as the dialog is closed.
    public virtual void Forget() { }

    /// Whether it makes no sense any more without this profile.
    public virtual bool IsAbout(ProfileState profile) => false;
}

/// A dialog in which a profile is made or changed. Nothing changes until Save.
public abstract class FormState(ProfileState? profile) : DialogState
{
    private bool isProtected = profile?.IsProtected == true;
    private bool? isHelloThere;
    private CancellationTokenSource? saving;

    /// Null for a new one.
    public abstract ProfileState? Profile { get; }
    public abstract SecretState Secret { get; }

    // MARK: Windows Hello

    /// As it was when the form was opened. A command can have changed it since.
    public bool WasProtected { get; } = profile?.IsProtected == true;

    /// Whether a password or a code secret will be saved.
    protected abstract bool HasSomethingSaved { get; }

    /// Null until Windows has said so.
    public bool? IsHelloThere { get => isHelloThere; set => Set(ref isHelloThere, value); }

    /// Turning it off is always possible here. Windows Hello asks for that, too.
    public bool CanProtect => HasSomethingSaved && (WasProtected || isHelloThere == true);
    public bool IsProtected { get => isProtected && HasSomethingSaved; set { if (CanProtect) Set(ref isProtected, value); } }
    public bool? NewProtects => IsProtected != WasProtected && HasSomethingSaved ? IsProtected : null;
    public string ProtectWhy => !HasSomethingSaved ? Texts.HelloNothingSaved
        : !WasProtected && isHelloThere == false ? Texts.HelloNotSetUp
        : Texts.HelloWhy + (IsProtected && !WasProtected ? " " + Texts.HelloSeveral : "");

    /// While Windows Hello asks. Nothing can be changed then, and what was typed stays when the answer is no.
    public bool IsSaving => saving != null;
    public bool IsNotSaving => saving == null;

    /// For `IAppActions.Save`: nobody waits for the answer any more.
    public CancellationToken Cancelled => saving?.Token ?? default;

    public async Task<T> Saving<T>(Func<Task<T>> save)
    {
        using var mine = saving = new();
        Secret.IsLocked = true;
        var task = save();
        if (!task.IsCompleted) Changed();
        try { return await task; }
        finally
        {
            saving = null;
            Secret.IsLocked = false;
            Changed();
        }
    }

    /// While Windows asks, the first one only ends the question.
    protected Command CloseIn(AppState app) => new(() => { if (saving is { } mine) mine.Cancel(); else app.Dialog = null; });

    public override void Forget() => saving?.Cancel();
    public override bool IsWide => true;
    public override bool IsAbout(ProfileState profile) => profile == Profile;
}

/// The editor of a saved profile.
public sealed class EditState : FormState
{
    private readonly AppState app;
    private readonly IAppActions actions;
    private string name, userName, password = "", file, fileText;
    private string? fileNote, problem;
    private bool signsIn, asksPassword, asksCode, reconnects;
    private int formatIndex;

    /// What the user has seen first. The profile can have changed since: `passtunnel set` does that too.
    private readonly (string Name, string UserName, int Format, bool AsksPassword, bool AsksCode, bool Reconnects) before;

    public EditState(ProfileState profile, AppState app, IAppActions actions) : base(profile)
    {
        (this.app, this.actions, Profile) = (app, actions, profile);
        (name, userName, file, formatIndex) = (profile.Name, profile.UserName, profile.FileName, (int)profile.Format);
        (asksPassword, asksCode, reconnects) = (profile.AsksPassword, profile.AsksCode, profile.Reconnects);
        (signsIn, fileText) = (profile.SignsIn, $"{profile.Server} · {profile.Transport}");
        before = (name, userName, formatIndex, asksPassword, asksCode, reconnects);
        Secret = new SecretState(actions, profile.Codes)
        {
            IsSaved = profile.HasSecret, IsProtected = profile.IsProtected, Code = profile.IsProtected ? null : profile.Code, IsRequired = profile.SendsCodeSeparately
        };
        Secret.PropertyChanged += (_, _) => Changed();
        actions.CheckHello(this);
    }

    public IAppActions Actions => actions;
    public override ProfileState Profile { get; }
    public string Name { get => name; set => Set(ref name, ProfileState.ShortName(value)); }
    public string UserName { get => userName; set => Set(ref userName, value); }

    /// Empty: the saved one stays.
    public string Password { get => password; set => Set(ref password, value); }
    public string PasswordHint => HasSaved ? Texts.SavedPassword : "";
    public bool IsPasswordMissing => !asksPassword && !HasSaved && password.Length == 0;

    /// Then Save takes away what was saved.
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

    /// Without the user there is nobody to ask. What was chosen comes back when nothing is asked any more.
    public bool CanReconnect => !signsIn || !asksPassword && !asksCode;
    public bool Reconnects { get => reconnects && CanReconnect; set { if (CanReconnect) Set(ref reconnects, value); } }
    public string ReconnectWhy => !CanReconnect ? Texts.ReconnectAsks : IsProtected ? Texts.ReconnectHello : Texts.ReconnectWhy;
    public string AskPasswordWhy => Texts.AskPasswordWhy + (HasSaved ? " " + Texts.AskPasswordRemoves : "");
    public string AskCodeWhy => Texts.AskCodeWhy + (Profile.GivesCodes ? " " + Texts.AskCodeRemoves : "");

    /// A profile that had only its certificate has none, and neither has one that asked for it.
    private bool HasSaved => Profile.SignsIn && !Profile.AsksPassword;
    protected override bool HasSomethingSaved => signsIn && (!asksPassword || !asksCode && Secret.IsThere);
    public string File { get => file; set => Set(ref file, value); }
    public string FileText { get => fileText; set => Set(ref fileText, value); }

    // What the user has changed. Null: nothing, so that whatever somebody else has changed meanwhile stays.

    public string? NewName => name.Trim() is var now && now != before.Name ? now : null;
    public string? NewUserName => userName.Trim() is var now && now != before.UserName ? now : null;
    public int? NewFormat => formatIndex != before.Format ? formatIndex : null;

    /// Whoever enters one wants it to be saved.
    public bool? NewAsksPassword => asksPassword != before.AsksPassword || password.Length > 0 ? asksPassword : null;
    public bool? NewAsksCode => asksCode != before.AsksCode || Secret.Key != null ? asksCode : null;
    public bool? NewReconnects => reconnects != before.Reconnects ? reconnects : null;

    /// How many lines of a new file will be skipped.
    public string? FileNote { get => fileNote; set => Set(ref fileNote, value); }

    /// Why a new file cannot be used, or why nothing could be saved.
    public string? Problem { get => problem; set => Set(ref problem, value); }

    public bool SignsIn { get => signsIn; set => Set(ref signsIn, value); }

    /// A new file as it was read, for whoever read it.
    public IDisposable? Source { get; private set; }

    /// Of a new file. Null when there are none.
    public OutsideFiles? Outside { get; private set; }

    public void Replace(IDisposable source, OutsideFiles? outside)
    {
        Source?.Dispose();
        (Source, Outside) = (source, outside);
        if (outside != null) outside.PropertyChanged += (_, _) => Changed();
        Changed();
    }

    public override void Forget()
    {
        base.Forget();
        Source?.Dispose();
        Secret.Forget();
        password = "";
    }

    public override SecretState Secret { get; }
    public int FormatIndex { get => formatIndex; set => Set(ref formatIndex, value); }
    public IReadOnlyList<string> Formats => ProfileState.FormatNames;

    public override string Title => string.Format(Texts.EditProfile, Profile.Name);
    public bool IsActive => Profile.IsActive;

    /// The server has a field of its own for the code, so there is nothing to choose.
    public bool HasFormat => SignsIn && !Secret.IsRequired && (asksCode || Secret.IsThere);
    public bool CanSave => !IsSaving && Outside is not { IsAllowed: false } && name.Trim().Length > 0 && (!SignsIn || CanSignIn);

    private bool CanSignIn =>
        userName.Trim().Length > 0 && !IsPasswordMissing && (asksCode || Secret is { IsWrong: false, IsMissing: false, IsReading: false, IsPeriodWrong: false });

    public Command Save => new(async () =>
    {
        if (!CanSave) return;
        if (!asksCode) Secret.Finish();
        if ((asksCode || !Secret.IsWrong) && await Saving(() => actions.Save(this)) && app.Dialog == this) app.Dialog = null;
    });
    public Command Delete => Profile.Delete;
    public override Command Close => CloseIn(app);
}

public sealed class DeleteQuestion(ProfileState profile, AppState app, IAppActions actions) : DialogState
{
    /// The connection that ends with it, and no other.
    private readonly string? held = actions.HeldBy(profile);

    public override bool IsAbout(ProfileState other) => other == profile;

    public override string Title => string.Format(Texts.DeleteQuestion, profile.Name);
    public string Text => profile.IsAccount ? Texts.DeleteAccountText : Texts.DeleteText;

    /// What that does to a connection. Null when there is none.
    public string? Ends => profile.IsUp ? Texts.DeleteConnected : profile is { IsActive: true, IsDisconnecting: false } ? Texts.DeleteConnecting : null;
    public bool HasEnds => Ends != null;
    public Command Delete => new(() => { app.Dialog = null; actions.Delete(profile, held); });
    public override Command Close => new(() => app.Dialog = null);
}

/// Before the app ends with connections up.
/// <param name="held">The connections that the question is about, by profile. No other one ends with a yes.</param>
public sealed class QuitQuestion(IReadOnlyList<ProfileState> profiles, AppState app, IAppActions actions, IReadOnlyDictionary<ProfileState, string?>? held = null) : DialogState
{
    public IReadOnlyDictionary<ProfileState, string?> Held => held ?? profiles.ToDictionary(profile => profile, _ => (string?)null);

    private bool isDisconnecting;
    private IReadOnlyList<ProfileState> stillUp = [];

    public override string Title => Texts.QuitQuestion;
    public string Text => HasFailed ? string.Format(stillUp.Count == 1 ? Texts.QuitFailed : Texts.QuitFailedMany, Names.Join(stillUp))
        : string.Format(profiles.Count == 1 ? Texts.QuitText : Texts.QuitTextMany, Names.Join(profiles));
    public string QuitText => isDisconnecting ? Texts.Disconnecting : HasFailed ? Texts.QuitAnyway : Texts.DisconnectAndQuit;
    public bool IsDisconnecting { get => isDisconnecting; set => Set(ref isDisconnecting, value); }
    public bool CanQuit => !isDisconnecting;

    /// Those of which the service did not confirm the end. The user decides what then.
    public IReadOnlyList<ProfileState> StillUp { get => stillUp; set => Set(ref stillUp, value); }
    public bool HasFailed => stillUp.Count > 0;

    public Command Quit => new(() => { if (CanQuit) actions.DisconnectAndQuit(this); });
    public override Command Close => new(() => app.Dialog = null);
}

/// Before an update ends connections.
/// <param name="profiles">Those that are connected or about to be, or only wait for the next try.</param>
public sealed class UpdateQuestion(IReadOnlyList<ProfileState> profiles, AppState app) : DialogState
{
    private readonly IReadOnlyList<ProfileState> connected = [.. profiles.Where(profile => profile.HoldsConnection)], waiting = [.. profiles.Where(profile => !profile.HoldsConnection)];

    private readonly TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override string Title => Texts.UpdateQuestion;

    public string Text => string.Join(' ', new[]
    {
        connected.Count == 0 ? null : string.Format(connected.Count == 1 ? Texts.UpdateQuestionText : Texts.UpdateQuestionTextMany, Names.Join(connected)),
        waiting.Count == 0 ? null : string.Format(Texts.UpdateQuestionWaiting, Names.Join(waiting))
    }.Where(text => text != null));

    /// Also when the question is closed in any other way.
    public Task<bool> Answer => answer.Task;
    public Command Update => new(() => { answer.TrySetResult(true); app.Dialog = null; });
    public override Command Close => new(() => app.Dialog = null);
    public override void Forget() => answer.TrySetResult(false);
}
