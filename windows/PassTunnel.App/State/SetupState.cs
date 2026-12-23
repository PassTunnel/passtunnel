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
        ServiceState.NotInstalled => Texts.SetupMissing,
        ServiceState.Limited => Texts.SetupLimited,
        _ => Texts.NoServiceLong
    };
    public string Text => problem switch
    {
        ServiceState.NoAccess => Texts.NoAccessMessage,
        ServiceState.NotInstalled => Texts.SetupMissingText,
        ServiceState.Limited => Texts.SetupLimitedText,
        _ => Texts.NoServiceMessage
    } + " " + Texts.SetupMeanwhile;

    public IReadOnlyList<SetupStep> Steps => problem switch
    {
        ServiceState.NoAccess => [new(1, Texts.SetupAddUser, Texts.SetupAddUserWhy, CommandText)],
        ServiceState.NotInstalled => [new(1, Texts.SetupInstall, Texts.SetupInstallWhy)],
        ServiceState.Limited =>
        [
            new(1, Texts.SetupWait, Texts.SetupWaitWhy),
            new(2, Texts.SetupSignIn, Texts.SetupSignInWhy)
        ],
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
