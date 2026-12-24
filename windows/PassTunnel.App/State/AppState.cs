namespace PassTunnel.App.State;

/// The add page, and why the last file could not be added.
public sealed class AddState(AppState app) : Observable
{
    private string? errorTitle, errorText;

    public Command NewAccount => new(app.StartAccount);
    public bool IsFirst => app.Profiles.Count == 0;
    public string Title => IsFirst ? Texts.AddFirstVpn : Texts.AddVpn;
    public string? ErrorTitle => errorTitle;
    public string? ErrorText => errorText;
    public bool HasError => errorTitle != null;

    public void Refuse(string fileName, string reason)
    {
        (errorTitle, errorText) = (string.Format(Texts.CannotAdd, fileName), reason);
        Changed();
    }
}

/// What the window and the tray's flyout show.
public sealed class AppState : Observable
{
    private readonly IAppActions actions;
    private readonly List<ProfileState> profiles = [];
    private IReadOnlyList<ProfileState> visible = [];
    private ProfileState? selected;
    private object page;
    private DialogState? dialog;
    private string search = "";
    private IReadOnlyList<string> damaged = [];

    public AppState(Func<AppState, IAppActions> makeActions)
    {
        actions = makeActions(this);
        Settings = new SettingsState(this, actions);
        page = new AddState(this);
    }

    public IAppActions Actions => actions;
    public SettingsState Settings { get; }
    public IReadOnlyList<ProfileState> Profiles => profiles;

    /// Those that match the search.
    public IReadOnlyList<ProfileState> Visible => visible;

    public string Search { get => search; set { search = value; Filter(); } }

    /// `ProfileState`, `AddState`, `ReviewState`, `SetupState` or `SettingsState`.
    public object Page
    {
        get => page;
        private set
        {
            if (value != page) (page as ReviewState)?.Forget();
            Set(ref page, value);
        }
    }

    public DialogState? Dialog
    {
        get => dialog;
        set
        {
            if (value != dialog) dialog?.Forget();
            Set(ref dialog, value);
        }
    }
    public bool HasDialog => dialog != null;

    /// The profile of the page. The list has no selection while the page shows something else.
    public ProfileState? Selected
    {
        get => page as ProfileState;
        set
        {
            if (value == null || value == page) return; // null: the list was filtered or filled again
            selected = value;
            Page = value;
        }
    }

    public bool IsEmpty => profiles.Count == 0;

    /// Files of profiles that could not be read.
    public IReadOnlyList<string> Damaged { get => damaged; set => Set(ref damaged, value); }
    public bool HasDamaged => damaged.Count > 0;
    public string DamagedText => string.Format(damaged.Count == 1 ? Texts.DamagedFilesOne : Texts.DamagedFilesMany, string.Join(", ", damaged));
    public bool HasNoMatch => !IsEmpty && visible.Count == 0;
    public string NoMatchText => string.Format(Texts.NoMatch, search);
    public bool IsAddOpen => page is AddState or ReviewState;
    public bool IsSettingsOpen => page is SettingsState;

    /// The one that is connected or about to be.
    public ProfileState? Active =>
        profiles.Find(profile => profile is { IsActive: true, IsDisconnecting: false }) ?? profiles.Find(profile => profile.IsActive);
    public string TrayStatus => Active switch
    {
        { IsUp: true } profile => string.Format(Texts.ConnectedTo, profile.Name),
        { IsDisconnecting: true } => Texts.Disconnecting,
        { Reconnect: not null } profile => string.Format(Texts.ReconnectingTo, profile.Name),
        { } => Texts.Connecting,
        null => Texts.NotConnected
    };
    public string TrayTip => Active switch
    {
        { IsUp: true } profile => string.Format(Texts.TrayConnected, profile.Name),
        { Reconnect: not null, IsDisconnecting: false } profile => string.Format(Texts.TrayReconnecting, profile.Name),
        _ => Texts.TrayNotConnected
    };

    public Command OpenAdd => new(StartAdd);
    public Command OpenSettings => new(() => Page = Settings);

    // From the tray's flyout.
    public Command OpenWindow => new(actions.ShowWindow);
    public Command OpenSettingsWindow => new(() => { Page = Settings; actions.ShowWindow(); });
    public Command Quit => new(actions.Quit);

    public void StartAdd() => Page = new AddState(this);
    public void ShowReview(ReviewState review) => Page = review;
    public void StartEdit(ProfileState profile) => Dialog = profile.IsAccount ? new AccountState(profile, this, actions) : new EditState(profile, this, actions);
    public void StartAccount() => Dialog = new AccountState(null, this, actions);
    public void OpenFile(string path) => actions.OpenFile(path);
    public void CloseSettings() => ShowProfile();

    /// What to do before anything can connect.
    public void ShowSetup(ServiceState problem) => ShowSetup(new SetupState(problem, actions));
    public void ShowSetup(SetupState setup) => Page = setup;

    public void Connect(ProfileState profile) => Connect(profile, null);

    /// Asks one thing after the other until there is nothing left to ask. Each answer comes here again, because meanwhile another profile can have
    /// been connected from the tray.
    /// <param name="agreed">The connection that the user has agreed to end for this one. It stays until there is all that this one needs.</param>
    /// <param name="typed">What the profile does not save.</param>
    public void Connect(ProfileState profile, ProfileState? agreed, (string? Password, string? Code)? typed = null)
    {
        if (profile.IsAccount) return;
        if (profiles.Find(other => other is { HoldsConnection: true, CanAct: true } && other != profile && other != agreed) is { } active)
            Ask(new SwitchQuestion(active, profile, this));
        else if (profile.Asks && typed == null) Ask(new CredentialQuestion(profile, agreed, this));
        else
        {
            if (agreed is { IsActive: true }) actions.Disconnect(agreed);
            actions.Connect(profile, typed?.Password, typed?.Code);
        }
    }

    /// The connect may come from the tray, with the window hidden. A form that is open there keeps what was typed into it: the user sees it, and
    /// can connect when it is closed. So does the same question.
    private void Ask(DialogState question)
    {
        actions.ShowWindow();
        if (dialog is FormState || dialog is CredentialQuestion old && question is CredentialQuestion same && old.Profile == same.Profile) return;
        // Closed first, so that the keyboard goes into the new one.
        Dialog = null;
        Dialog = question;
    }

    /// The window was closed, which cancels a connect that waits for something typed. It must not stay in a window that nobody sees.
    public void WindowClosed()
    {
        if (dialog is CredentialQuestion) Dialog = null;
    }

    public void Insert(ProfileState profile)
    {
        profiles.Add(profile);
        profile.PropertyChanged += (_, _) => { Changed(nameof(TrayStatus)); Changed(nameof(TrayTip)); };
        Filter();
    }

    public void Remove(ProfileState profile)
    {
        profiles.Remove(profile);
        if (selected == profile) selected = null;
        ShowProfile();
        Filter();
    }

    /// The last profile shown, else the first, else the page to add one.
    public void ShowProfile() => Page = (object?)selected ?? (object?)profiles.FirstOrDefault() ?? new AddState(this);

    private void Filter()
    {
        var text = search.Trim();
        visible = [.. profiles.Where(profile => profile.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))];
        Changed();
    }
}
