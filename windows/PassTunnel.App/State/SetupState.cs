namespace PassTunnel.App.State;

/// <param name="Command">For an administrator's terminal.</param>
public sealed record SetupStep(int Number, string Title, string Detail, string? Command = null)
{
    public bool HasCommand => Command != null;
}

/// The page for a user who cannot connect because of the service: why, and what to do.
public sealed class SetupState(ServiceState problem, IAppActions actions) : Observable
{
    private bool commandCopied;

    /// As Windows knows this user. Set for the pictures.
    public string UserName { get; init; } = Environment.UserDomainName + "\\" + Environment.UserName;

    public ServiceState Problem => problem;
    public string Title => problem switch
    {
        ServiceState.NoAccess => Texts.NoAccessLong,
        ServiceState.NeedsSignIn => Texts.NeedsSignInLong,
        ServiceState.NotInstalled => Texts.SetupMissing,
        _ => Texts.NoServiceLong
    };
    public string Text => problem switch
    {
        ServiceState.NoAccess => Texts.NoAccessMessage,
        ServiceState.NeedsSignIn => Texts.NeedsSignInMessage,
        ServiceState.NotInstalled => Texts.SetupMissingText,
        _ => Texts.NoServiceMessage
    } + " " + Texts.SetupMeanwhile;

    public IReadOnlyList<SetupStep> Steps => problem switch
    {
        ServiceState.NoAccess =>
        [
            new(1, Texts.SetupAddUser, Texts.SetupAddUserWhy, CommandText),
            new(2, Texts.SetupSignOut, Texts.SetupSignOutWhy)
        ],
        ServiceState.NeedsSignIn => [new(1, Texts.SetupSignOut, Texts.NeedsSignInWhy)],
        ServiceState.NotInstalled => [new(1, Texts.SetupInstall, Texts.SetupInstallWhy)],
        _ =>
        [
            new(1, Texts.NoServiceRestart, Texts.NoServiceRestartWhy),
            new(2, Texts.NoServiceStill, Texts.NoServiceStillWhy)
        ]
    };

    public string? CommandText => problem == ServiceState.NoAccess ? $"net localgroup \"PassTunnel Users\" \"{UserName}\" /add" : null;
    public bool HasCommand => CommandText != null;
    public bool CommandCopied { get => commandCopied; set => Set(ref commandCopied, value); }
    public string CopyText => commandCopied ? Texts.Copied : Texts.CopyCommand;
    public Command CopyCommand => new(() => actions.CopyCommand(this));
    public Command CheckAgain => new(actions.CheckService);
}
