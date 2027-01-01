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

/// A connection that another program has made, for no profile of this app.
/// <param name="Session">The service's name for it.</param>
public sealed record Stranger(string Session, string Name);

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
    private IReadOnlyList<Stranger> strangers = [];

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

    /// Connections of this user that no profile here belongs to. The app has not made them and does not end them by itself.
    public IReadOnlyList<Stranger> Strangers { get => strangers; set { if (!strangers.SequenceEqual(value)) Set(ref strangers, value); } }
    public bool HasStrangers => strangers.Count > 0;
    public string StrangersText => string.Format(Texts.Strangers, string.Join(Texts.ListSeparator, strangers.Select(stranger => stranger.Name)));
    public string EndStrangersText => strangers.Count == 1 ? Texts.Disconnect : Texts.DisconnectAll;
    public Command EndStrangers => new(() => actions.Disconnect(strangers));
    public bool HasNoMatch => !IsEmpty && visible.Count == 0;
    public string NoMatchText => string.Format(Texts.NoMatch, search);
    public bool IsAddOpen => page is AddState or ReviewState;
    public bool IsSettingsOpen => page is SettingsState;

    /// Those that are connected, about to be or just ending, the ones that are up first.
    public IReadOnlyList<ProfileState> Connections => [.. profiles.Where(profile => profile.IsActive).OrderBy(profile => !profile.IsUp)];
    public bool IsAnyUp => profiles.Exists(profile => profile.IsUp);

    /// One has its own switch already.
    public bool CanDisconnectAll => profiles.Count(profile => profile is { IsActive: true, IsDisconnecting: false }) > 1;
    public Command DisconnectAll => new(() =>
    {
        foreach (var profile in Connections)
            if (profile.CanAct) actions.Disconnect(profile);
    });

    /// One by its name, more by how many there are of each kind: "2 connected, 1 reconnecting".
    public string TrayStatus => Connections switch
    {
        [] => Texts.NotConnected,
        [{ IsUp: true } profile] => string.Format(Texts.ConnectedTo, profile.Name),
        [{ IsDisconnecting: true }] => Texts.Disconnecting,
        [{ Reconnect: not null } profile] => string.Format(Texts.ReconnectingTo, profile.Name),
        [_] => Texts.Connecting,
        var some => string.Join(Texts.ListSeparator, new[]
        {
            Count(some, Texts.CountConnected, profile => profile.IsUp),
            Count(some, Texts.CountReconnecting, IsReconnecting),
            Count(some, Texts.CountConnecting, profile => profile is { IsUp: false, IsDisconnecting: false, Reconnect: null }),
            Count(some, Texts.CountDisconnecting, profile => profile.IsDisconnecting)
        }.Where(text => text != null))
    };

    private static bool IsReconnecting(ProfileState profile) => profile is { Reconnect: not null, IsDisconnecting: false };
    private static string? Count(IEnumerable<ProfileState> some, string text, Func<ProfileState, bool> isMeant) => some.Count(isMeant) is > 0 and var count ? string.Format(text, count) : null;

    /// Windows shows no more of it.
    public const int MaxTip = 127;

    public string TrayTip
    {
        get
        {
            var some = Connections;
            var (up, again) = (some.Where(profile => profile.IsUp).ToList(), some.Where(IsReconnecting).ToList());
            if (up.Count + again.Count == 0) return Texts.TrayNotConnected;
            var tip = up.Count == 0 ? string.Format(Texts.TrayReconnecting, Names.Join(again))
                : again.Count == 0 ? string.Format(Texts.TrayConnected, Names.Join(up))
                : string.Format(Texts.TrayBoth, Names.Join(up), Names.Join(again));
            return tip.Length <= MaxTip || some.Count == 1 ? tip : string.Format(Texts.TrayMany, TrayStatus);
        }
    }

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

    public void Connect(ProfileState profile) => Connect(profile, Agreed.Nothing);

    /// Asks one thing after the other until there is nothing left to ask. Each answer comes here again, because meanwhile another profile can have
    /// been connected from the tray.
    /// <param name="agreed">What the user has answered about the connections that this one overlaps with.</param>
    /// <param name="typed">What the profile does not save.</param>
    public void Connect(ProfileState profile, Agreed agreed, (string? Password, string? Code)? typed = null)
    {
        if (profile.IsAccount) return;
        if (profile.IsUserNameMissing)
        {
            Ask(new EditState(profile, this, actions));
            return;
        }
        var overlaps = actions.OverlapsOf(profile);
        var open = overlaps.Where(overlap => overlap.Other.CanAct && !agreed.Covers(overlap)).ToList();
        if (open.Count > 0) Ask(new OverlapQuestion(profile, open, agreed, this));
        else if (profile.Asks && typed == null) Ask(new CredentialQuestion(profile, agreed, this));
        else
        {
            // Windows Hello does not say what it asks for, so the page does. What is being added there stays.
            if (profile.IsProtected)
            {
                if (page is not ReviewState) Selected = profile;
                actions.ShowWindow();
            }
            // One that is just ending is waited for: its networks are taken until then.
            actions.Connect(profile, typed?.Password, typed?.Code,
                [.. overlaps.Where(overlap => agreed.Ends(overlap) || overlap.Other.IsDisconnecting).Select(overlap => overlap.Other)]);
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

    private static readonly string[] OfConnections = [nameof(TrayStatus), nameof(TrayTip), nameof(CanDisconnectAll)];

    public void Insert(ProfileState profile)
    {
        profiles.Add(profile);
        profile.PropertyChanged += (_, _) => { foreach (var name in OfConnections) Changed(name); };
        Filter();
    }

    public void Remove(ProfileState profile)
    {
        profiles.Remove(profile);
        if (selected == profile) selected = null;
        CloseAbout(profile);
        // The command line can do it too, while the user is at something else.
        if (page == profile) ShowProfile();
        Filter();
    }

    /// What was asked or typed was about a profile that is gone.
    public void CloseAbout(ProfileState profile)
    {
        if (dialog?.IsAbout(profile) == true) Dialog = null;
    }

    /// In the order of these ids.
    public void Arrange(IReadOnlyList<string> ids)
    {
        var places = ids.ToList();
        var sorted = profiles.OrderBy(profile => places.IndexOf(profile.Id)).ToList();
        if (sorted.SequenceEqual(profiles)) return;
        profiles.Clear();
        profiles.AddRange(sorted);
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
