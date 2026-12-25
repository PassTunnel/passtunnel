using System.Globalization;

namespace PassTunnel.App.State;

/// Where the code goes in what the server receives.
public enum CodeFormat
{
    Append, Prepend, Colon, Comma,
    /// Any other, as a Mac can have it (`ProfileState.Template`). It is shown and kept, and cannot be made here.
    Custom
}

public enum StatusSign { Off, Busy, Waiting, On, Error, Unreachable, Notice }

/// A saved profile and what it is doing.
public sealed class ProfileState(AppState app, IAppActions actions) : Observable
{
    private string name = "", server = "", transport = "UDP", fileName = "", userName = "", template = "";
    private SignInTarget? target, inUse;
    private bool isEdited;
    private CodeFormat format;
    private CodeState? code;
    private CodeSettings codes = new();
    private Connection connection = new Connection.None();
    private DateTimeOffset now;
    private IReadOnlyList<ProfileLine> leftOut = [];
    private IReadOnlyList<ActivityEntry> activity = [];
    private bool signsIn = true, sendsCodeSeparately, asksPassword, asksCode, hasPassword = true, reconnects;
    private Reconnect? reconnect;
    private IReadOnlyList<string> notSet = [];
    private IReadOnlyList<ServerWords> serverWords = [];
    private string? shared;
    private bool codeCopied, passwordCopied, detailsCopied, userNameCopied, passwordAloneCopied;
    private FailureCard? failure;
    private LastEnd? lastEnd;

    public AppState App => app;

    /// Of the saved profile. Empty for example data.
    public string Id { get; init; } = "";

    /// A user name, a password and a code to copy, any of them. It has no VPN, so it never connects.
    public bool IsAccount { get; init; }
    public bool IsVpn => !IsAccount;

    /// Cisco AnyConnect. All others are OpenVPN.
    public bool IsAnyConnect { get; init; }

    public string Name { get => name; set => Set(ref name, value); }

    /// "vpn.example.com:1194"
    public string Server { get => server; set => Set(ref server, value); }

    /// Cisco AnyConnect: whom the next sign-in is for, as the profile is saved.
    public SignInTarget? Target { get => target; set => Set(ref target, value); }

    /// Cisco AnyConnect: whom the sign-in or the connection of now is with. An edit does not change it. Null without one, or if the app does not know.
    public SignInTarget? InUse { get => inUse; set => Set(ref inUse, value); }
    public string? ServerInUse => inUse?.Server;

    /// Since that began, the profile was saved with another sign-in. What the page has of it is for the next connect.
    public bool IsEdited { get => isEdited; set => Set(ref isEdited, value); }
    public string ShownServer => ServerInUse ?? server;
    public string Transport { get => transport; set => Set(ref transport, value); }
    public string FileName { get => fileName; set => Set(ref fileName, value); }
    public string UserName { get => userName; set => Set(ref userName, value); }
    public CodeFormat Format { get => format; set => Set(ref format, value); }

    /// The library's template, for `CodeFormat.Custom` alone: `{password}#{otp}`.
    public string Template { get => template; set => Set(ref template, value); }

    /// False for a profile that has only its certificate.
    public bool SignsIn { get => signsIn; set => Set(ref signsIn, value); }

    // The user types them at each connect.
    public bool AsksPassword { get => asksPassword; set => Set(ref asksPassword, value); }
    public bool AsksCode { get => asksCode; set => Set(ref asksCode, value); }
    public bool Asks => asksPassword || asksCode;

    /// Not a code that the server itself asks for: that is typed while it signs in.
    public bool AsksCodeBefore => asksCode && !(IsAnyConnect && sendsCodeSeparately);
    public bool AsksBefore => asksPassword || AsksCodeBefore;

    /// A lost connection is made again without the user.
    public bool Reconnects { get => reconnects; set => Set(ref reconnects, value); }

    /// While that goes on.
    public Reconnect? Reconnect { get => reconnect; set => Set(ref reconnect, value); }

    /// A code secret is saved, whether it can be decrypted or not.
    public bool HasSecret { get; set; }

    /// One is saved.
    public bool HasPassword { get => hasPassword; set => Set(ref hasPassword, value); }

    /// `static-challenge`: the server has a field of its own for the code.
    public bool SendsCodeSeparately { get => sendsCodeSeparately; set => Set(ref sendsCodeSeparately, value); }

    /// Null for a profile without a code secret.
    public CodeState? Code { get => code; set => Set(ref code, value); }

    /// How the code secret makes codes.
    public CodeSettings Codes { get => codes; set => Set(ref codes, value); }

    /// The lines the service leaves out on Windows, such as `block-outside-dns`.
    public IReadOnlyList<ProfileLine> LeftOut { get => leftOut; set => Set(ref leftOut, value); }

    /// Routes and DNS servers of the VPN that the service did not set, with its reasons. For the connection that is up.
    public IReadOnlyList<string> NotSet { get => notSet; set => Set(ref notSet, value); }

    /// What the server said at the last sign-in, Cisco AnyConnect alone.
    public IReadOnlyList<ServerWords> ServerWords { get => serverWords; set => Set(ref serverWords, value); }
    public bool HasServerWords => serverWords.Count > 0;

    /// How the last "Share…" went, until something else happens.
    public string? Shared { get => shared; set => Set(ref shared, value); }
    public bool HasShared => shared != null;

    /// Oldest first.
    public IReadOnlyList<ActivityEntry> Activity { get => activity; set => Set(ref activity, value); }

    /// The time the texts are worked out for.
    public DateTimeOffset Now { get => now; set => Set(ref now, value); }

    // "Copied ✓" on the button for a moment.
    public bool CodeCopied { get => codeCopied; set => Set(ref codeCopied, value); }
    public bool PasswordCopied { get => passwordCopied; set => Set(ref passwordCopied, value); }
    public bool UserNameCopied { get => userNameCopied; set => Set(ref userNameCopied, value); }
    public bool PasswordAloneCopied { get => passwordAloneCopied; set => Set(ref passwordAloneCopied, value); }
    public bool DetailsCopied { get => detailsCopied; set => Set(ref detailsCopied, value); }

    public Connection Connection
    {
        get => connection;
        set
        {
            failure = value is Connection.Failed failed ? new FailureCard(failed.Failure, this, actions) : null;
            shared = null;
            Set(ref connection, value);
        }
    }

    // MARK: status

    public Connection.Up? Up => connection as Connection.Up;
    public bool IsUp => Up != null;
    public bool IsBusy => connection is Connection.Connecting or Connection.WaitingForCode or Connection.Disconnecting or Connection.Reconnecting;
    public bool IsDisconnecting => connection is Connection.Disconnecting;

    /// Nothing to ask for until the disconnect is done.
    public bool CanAct => !IsDisconnecting;
    public bool IsActive => IsUp || IsBusy;

    /// There is a connection, or one is about to be. Not while the next try is only waited for.
    public bool HoldsConnection => IsActive && connection is not Connection.Reconnecting;
    public FailureCard? Failure => failure;
    public bool HasFailure => failure != null;
    public bool HasNoFailure => failure == null;

    public StatusSign Sign => connection switch
    {
        Connection.Up { IsBroken: true } => StatusSign.Waiting,
        Connection.Up => StatusSign.On,
        Connection.Connecting or Connection.Disconnecting => StatusSign.Busy,
        Connection.WaitingForCode or Connection.Reconnecting => StatusSign.Waiting,
        Connection.Failed { Failure.Kind: FailureKind.Unreachable } => StatusSign.Unreachable,
        Connection.Failed when failure!.IsError => StatusSign.Error,
        Connection.Failed => StatusSign.Notice,
        _ => StatusSign.Off
    };

    /// An account is not disconnected either: it has a sign of its own in this place.
    public bool ShowsOff => IsVpn && Sign == StatusSign.Off;
    public bool ShowsAccount => IsAccount && HasNoFailure;
    public bool ShowsStatus => !ShowsAccount;
    public bool ShowsOn => Sign == StatusSign.On;
    public bool ShowsBusy => Sign == StatusSign.Busy;
    public bool ShowsWaiting => Sign is StatusSign.Waiting or StatusSign.Notice;
    public bool ShowsError => Sign is StatusSign.Error or StatusSign.Unreachable;

    /// Short, for the list and the tray: "Connected · 1h 12m".
    public string RowStatus => connection switch
    {
        Connection.Up { IsBroken: true } => Texts.BrokenRow,
        Connection.Up up => Join(Texts.Connected, Uptime(up)),
        Connection.Reconnecting { Seconds: { } seconds } => Tries(Texts.ReconnectRow, seconds),
        Connection.Reconnecting => Texts.ReconnectRowOffline,
        Connection.Connecting when reconnect != null => Tries(Texts.ReconnectRowNow),
        Connection.WaitingForCode waiting when reconnect != null => Tries(Texts.ReconnectRowCode, waiting.Seconds),
        Connection.Connecting => Texts.Connecting,
        Connection.Disconnecting => Texts.Disconnecting,
        Connection.WaitingForCode waiting => string.Format(Texts.WaitingRow, waiting.Seconds),
        _ => failure?.Row ?? (IsVpn ? Texts.Disconnected : HasUserName ? userName : Texts.Account)
    };

    /// For the profile's page: "Connected · 1h 12m · 10.8.0.6".
    public string LongStatus => connection switch
    {
        Connection.Up { IsBroken: true } => string.Format(Texts.BrokenLong, ShownServer),
        Connection.Up up => Join(Texts.Connected, Uptime(up), up.Address),
        Connection.Reconnecting { Seconds: { } seconds } => Tries(Texts.ReconnectLong, seconds),
        Connection.Reconnecting => Texts.ReconnectLongOffline,
        Connection.Connecting when reconnect != null => Tries(Texts.ReconnectLongNow, ShownServer),
        Connection.WaitingForCode waiting when reconnect != null => Tries(Texts.ReconnectLongCode, waiting.Seconds),
        Connection.Connecting => string.Format(Texts.ConnectingTo, ShownServer),
        Connection.Disconnecting => Texts.Disconnecting,
        Connection.WaitingForCode waiting => string.Format(Texts.WaitingLong, waiting.Seconds),
        _ => failure?.Long ?? (IsVpn ? Texts.Disconnected : Texts.Account)
    };

    /// {0} and {1} are the try, {2} the rest.
    private string Tries(string text, object? rest = null) => string.Format(text, reconnect?.Try ?? 1, Reconnect.MaxTries, rest);

    public LastEnd? LastEnd { get => lastEnd; set => Set(ref lastEnd, value); }

    /// Below "Disconnected": "Last connection ended at 8:29 AM · you disconnected". A failure has a card of its own.
    /// Also while it reconnects, because then it says why.
    public string? LastLine => connection is Connection.None or Connection.Reconnecting && lastEnd is { } last
        ? Join(string.Format(last.WasUp ? Texts.LastEnded : Texts.LastFailed, last.At.ToString(last.At.Date == now.Date ? "t" : "g", CultureInfo.CurrentCulture)), last.Why ?? "")
        : null;
    public bool HasLastLine => LastLine != null;

    public string Subtitle => IsAccount ? Texts.Account : IsAnyConnect ? Join(ShownServer, Texts.CiscoAnyConnect) : Join(server, "OpenVPN", transport);

    // MARK: the main button

    public string ActionText => connection switch
    {
        Connection.Up or Connection.Disconnecting => Texts.Disconnect,
        Connection.Connecting or Connection.WaitingForCode or Connection.Reconnecting => Texts.Cancel,
        Connection.Failed { Failure.Kind: FailureKind.SignInExpired or FailureKind.Dropped } => Texts.Connect,
        Connection.Failed => Texts.TryAgain,
        _ => Texts.Connect
    };

    public bool IsMainAction => !IsBusy;
    public Command Act => new(() => { if (!CanAct || IsAccount) return; if (IsActive) actions.Disconnect(this); else app.Connect(this); });

    /// The switch in the tray's flyout.
    public bool IsSwitchedOn
    {
        get => IsActive;
        set
        {
            if (value == IsActive) return;
            Act.Execute(null);
            // The user was asked something first. The switch shows what is, not what was clicked.
            if (value != IsActive) Changed(nameof(IsSwitchedOn));
        }
    }

    // MARK: cards

    public bool HasCode => code != null;
    public bool ShowsCode => HasCode && HasNoFailure;
    public bool CanCopyPasswordAndCode => HasCode && hasPassword && IsVpn;
    public bool HasUserName => userName.Length > 0;
    public bool HasNoUserName => !HasUserName;
    public bool HasNoPassword => !hasPassword;

    public bool CanCopyUserName => IsAccount && HasUserName;
    public bool CanCopyPassword => IsAccount && hasPassword;
    public bool HasActions => IsVpn || CanCopyUserName || CanCopyPassword || HasCode;

    /// Not beside a code that is all there is.
    public bool ShowsSignIn => IsAccount && (HasUserName || hasPassword || !HasCode);
    public bool ShowsNoCode => IsAccount && !HasCode;
    public bool HasLeftOut => leftOut.Count > 0 && HasNoFailure;
    public string LeftOutTitle => leftOut.Count == 1 ? Texts.LeftOutOne : string.Format(Texts.LeftOutMany, leftOut.Count);
    public string LeftOutWhy => leftOut.Count == 1 ? Texts.LeftOutWhyOne : Texts.LeftOutWhyMany;
    public bool HasNotSet => notSet.Count > 0 && IsUp;
    public string NotSetTitle => notSet.Count == 1 ? Texts.NotSetOne : string.Format(Texts.NotSetMany, notSet.Count);
    public string NotSetWhy => notSet.Count == 1 ? Texts.NotSetWhyOne : Texts.NotSetWhyMany;
    public bool HasNoActivity => activity.Count == 0;
    public string NoActivityText => HasLastLine ? Texts.NothingYet : Texts.NotConnectedYet;

    private bool SendsNext => connection is Connection.WaitingForCode && !isEdited;

    /// What stands before and after the hidden password: "" and "482913".
    public string BeforePassword => Before(ShownCode);
    public string AfterPassword => After(ShownCode);

    /// For a server that has a field of its own for it.
    public string? SeparateCode => sendsCodeSeparately ? ShownCode ?? ExampleCode : null;
    public bool HasSeparateCode => SeparateCode != null;

    /// Dimmed in place of a code that nobody knows yet, because the user types it.
    public string ExampleBefore => Before(ExampleCode);
    public string ExampleAfter => After(ExampleCode);
    private string? ExampleCode => asksCode ? "12345678"[..Math.Clamp(codes.Digits, 6, 8)] : null;

    private string Before(string? c) => c != null && !sendsCodeSeparately
        ? format switch { CodeFormat.Prepend => c, CodeFormat.Custom => Fill(template.Split(PasswordToken)[0], c), _ => "" }
        : "";
    private string After(string? c) => c != null && !sendsCodeSeparately
        ? format switch
        {
            CodeFormat.Append => c, CodeFormat.Colon => ":" + c, CodeFormat.Comma => "," + c,
            CodeFormat.Custom => Fill(template[Math.Min(template.Length, template.Split(PasswordToken)[0].Length + PasswordToken.Length)..], c), _ => ""
        }
        : "";

    private const string PasswordToken = "{password}", CodeToken = "{otp}", Bullets = "••••••••";
    private static string Fill(string part, string code) => part.Replace(PasswordToken, Bullets).Replace(CodeToken, code);

    /// The hidden password between the two. A custom format can be without it.
    public string PasswordShown => format == CodeFormat.Custom && !sendsCodeSeparately && (code != null || asksCode) && !template.Contains(PasswordToken) ? "" : Bullets;

    private string? ShownCode => code == null ? null : SendsNext ? code.Next : code.Current;

    private string FormatText => sendsCodeSeparately ? Texts.FormatSeparate : format == CodeFormat.Custom ? CustomName(template) : FormatName(format);

    public string ReceivesNote => isEdited ? Texts.ReceivesEdited
        : !signsIn ? Texts.CertificateOnly
        : asksCode ? string.Format(Texts.FormatAsks, FormatText)
        : code == null ? Texts.PasswordOnly
        : SendsNext ? string.Format(Texts.FormatNext, FormatText)
        : Up?.CodeSentAt is { } sent ? string.Format(Texts.FormatSent, FormatText, sent.ToString("HH:mm:ss"))
        : string.Format(Texts.FormatPreview, FormatText);

    public string ReceivesSpoken => !signsIn ? Texts.CertificateOnly
        : $"{Texts.FieldUserName} {userName}, {Texts.FieldPassword} {Spell(BeforePassword + " ")} "
        + $"{(PasswordShown.Length > 0 ? Texts.HiddenPassword : "")} {Spell(AfterPassword)}, "
        + (SeparateCode is { } separate && !asksCode ? $"{Texts.FieldCode} {string.Join(' ', separate.ToCharArray())}, " : "") + ReceivesNote;

    private static string Spell(string text) => string.Join(Texts.HiddenPassword, text.Split(Bullets).Select(part => string.Join(' ', part.ToCharArray())));

    public string? Address => Up?.Address;
    public string? Since => Up is not { } up ? null
        : Join(up.Since.ToString("t", CultureInfo.CurrentCulture), up.ConnectMilliseconds is { } took ? string.Format(Texts.Took, (took / 1000.0).ToString("0.0", CultureInfo.CurrentCulture)) : "");
    public IReadOnlyList<string> Routes => Up switch
    {
        null => [],
        { Routes: null } => [Texts.NotReported],
        { Routes: ["0.0.0.0/0"] } => [Texts.AllTraffic],
        { Routes: var routes } => routes
    };
    public IReadOnlyList<string> Excluded => Up?.Excluded ?? [];
    public bool HasExcluded => Excluded.Count > 0;

    /// When the server ends it: "9:41 PM".
    public string? Expires => Up?.Expires is { } at ? at.ToLocalTime().ToString(at.ToLocalTime().Date == now.Date ? "t" : "g", CultureInfo.CurrentCulture) : null;
    public bool HasExpires => Expires != null;
    public string? Dns => Up is not { } up ? null
        : up.DnsServers == null ? Texts.NotReported
        : up.DnsServers.Count == 0 ? Texts.DnsUnchanged
        : up.DnsDomains.Count == 0 ? string.Join(", ", up.DnsServers)
        : string.Format(Texts.DnsFor, string.Join(", ", up.DnsServers), string.Join(", ", up.DnsDomains));

    public string CopyCodeText => codeCopied ? Texts.Copied : Texts.CopyCode;
    public string CopyPasswordText => passwordCopied ? Texts.Copied : Texts.CopyPasswordCode;
    public string CopyUserNameText => userNameCopied ? Texts.Copied : Texts.Copy;
    public string CopyPasswordAloneText => passwordAloneCopied ? Texts.Copied : Texts.Copy;
    public string CopyUserNameSpoken => userNameCopied ? Texts.Copied : string.Format(Texts.CopyUserNameFor, name);
    public string CopyPasswordSpoken => passwordAloneCopied ? Texts.Copied : string.Format(Texts.CopyPasswordFor, name);
    public string CopyDetailsText => detailsCopied ? Texts.Copied : Texts.CopyDetails;

    // MARK: commands

    public Command CopyCode => new(() => actions.CopyCode(this));
    public Command CopyPassword => new(() => actions.CopyPasswordAndCode(this));
    public Command CopyUserName => new(() => actions.CopyUserName(this));
    public Command CopyPasswordAlone => new(() => actions.CopyPassword(this));
    public Command CopyDetails => new(() => actions.CopyDetails(this));
    public Command Edit => new(() => app.StartEdit(this));
    public Command Delete => new(() => app.Dialog = new DeleteQuestion(this, app, actions));

    /// "Work, Connected · 1h 12m, 4 8 2 9 1 3, 12 seconds left", for screen readers.
    public string Spoken =>
        $"{name}, " + (ShowsAccount && HasUserName ? Texts.Account + ", " : "") + RowStatus + (code == null ? "" : $", {code.Spoken}");

    /// On every change of the page, a screen reader would read the seconds aloud. It hears this instead.
    public string Announced => connection switch
    {
        Connection.Up { IsBroken: false } up => Join(Texts.Connected, up.Address),
        Connection.WaitingForCode => Texts.FreshCode,
        Connection.Reconnecting { Seconds: not null } => Tries(Texts.ReconnectSpoken),
        _ => LongStatus
    };

    /// Longer than any name somebody gives, and short enough for every place that shows it. Also for the text fields.
    public const int MaxName = 100;

    /// Does not cut a character in two.
    public static string ShortName(string name) =>
        name.Length <= MaxName ? name : name[..(char.IsHighSurrogate(name[MaxName - 1]) ? MaxName - 1 : MaxName)];

    public static string FormatName(CodeFormat format) => format switch
    {
        CodeFormat.Append => Texts.FormatAppend,
        CodeFormat.Prepend => Texts.FormatPrepend,
        CodeFormat.Colon => Texts.FormatColon,
        _ => Texts.FormatComma
    };

    private const int MaxFormatName = 40;

    /// `{password}#{otp}` as "password#code (custom)".
    public static string CustomName(string template)
    {
        var text = string.Concat(template.Replace(PasswordToken, Texts.FieldPassword).Replace(CodeToken, Texts.FieldCode).Select(letter => char.IsControl(letter) ? ' ' : letter));
        if (text.Length > MaxFormatName) text = text[..(char.IsHighSurrogate(text[MaxFormatName - 2]) ? MaxFormatName - 2 : MaxFormatName - 1)] + "…";
        return string.Format(Texts.FormatCustom, text);
    }

    /// In the order of `CodeFormat`.
    /// <param name="custom">The template of the profile, if it is none of them. It is the last one, so that it stays until the user chooses another.</param>
    public static IReadOnlyList<string> FormatNames(string? custom = null) =>
        [.. Enum.GetValues<CodeFormat>().Where(format => format != CodeFormat.Custom).Select(FormatName), .. custom == null ? [] : new[] { CustomName(custom) }];

    public void Log(DateTimeOffset at, string text, Tone tone = Tone.Normal) =>
        Activity = [.. activity.TakeLast(MaxActivity - 1), new ActivityEntry(at, text, tone)];

    private const int MaxActivity = 200;

    private string Uptime(Connection.Up up)
    {
        var time = now - up.Since;
        return time.TotalHours >= 1 ? string.Format(Texts.UptimeHours, (int)time.TotalHours, time.Minutes)
            : time.TotalMinutes >= 1 ? string.Format(Texts.UptimeMinutes, time.Minutes)
            : Texts.JustNow;
    }

    private static string Join(params string[] parts) => string.Join(" · ", parts.Where(part => part.Length > 0));
}
