namespace PassTunnel.App.State;

/// What the views can ask for beyond showing something else: `LiveActions` does it, and `ExampleActions` pretends to for the pictures.
public interface IAppActions
{
    /// <param name="password">What the user typed, for a profile that asks for it. So is <paramref name="code"/>.</param>
    /// <param name="instead">Connections that end first, and are over before this one begins.</param>
    void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<ProfileState>? instead = null);

    /// The connections, also those that come up, end or are made again, that would take something this profile takes too.
    IReadOnlyList<Overlap> OverlapsOf(ProfileState profile);

    /// The name of the connection that the user sees of this profile now, and can agree to end. Another one has another. Null when there is none.
    string? HeldBy(ProfileState profile);

    /// Also ends a connect that is under way. Other connections stay.
    void Disconnect(ProfileState profile);

    /// Ends these, and no other.
    void Disconnect(IReadOnlyList<Stranger> strangers);

    /// Reads an .ovpn file and shows its review, or why it cannot be added.
    void OpenFile(string path);

    /// Reads the clipboard into `secret`: a picture of a QR code, or text.
    void PasteSecret(SecretState secret);

    /// Reads the QR code in a picture file into `secret`.
    void ReadPicture(SecretState secret, string path);

    /// Reads a QR code that is on the screen now into `secret`.
    void ScanScreen(SecretState secret);

    /// Checks what was typed into `secret`.
    void ReadSecret(SecretState secret);

    /// Works out the code of `secret` again, after its settings were changed.
    void ShowCode(SecretState secret);

    /// Null when it could not be saved. Then the review says why.
    ProfileState? Add(ReviewState review);

    /// Reads another .ovpn file for the profile, or says in `edit` why it cannot be used. Nothing is saved yet.
    void ReplaceFile(EditState edit, string path);

    /// Whether Windows Hello can protect a profile on this PC, for `form`.
    void CheckHello(FormState form);

    /// False when it could not be saved. Then `edit` says why. At once, unless Windows Hello has to ask.
    Task<bool> Save(EditState edit);

    /// Adds the account or changes it. Null when it could not be saved. Then `edit` says why.
    Task<ProfileState?> Save(AccountState edit);
    /// <param name="held">`HeldBy` when the user was asked. If there is another connection by now, they are asked again.</param>
    void Delete(ProfileState profile, string? held);
    void CopyUserName(ProfileState profile);

    /// The saved password alone.
    void CopyPassword(ProfileState profile);

    /// Of a protected profile, after Windows Hello has asked. It is hidden again after a minute, as soon as the PC is locked, and when it sleeps.
    void ShowCode(ProfileState profile);
    void CopyCode(ProfileState profile);
    void CopyPasswordAndCode(ProfileState profile);
    void CopyDetails(ProfileState profile);
    void CopyCommand(SetupState setup);

    /// Asks the service again, and leaves the page `SetupState` when it answers.
    void CheckService();

    /// Asks GitHub now. The settings show the answer.
    void CheckForUpdates();

    /// Downloads the new version, checks it and starts its installer. Asks before it ends connections. The settings show how it goes.
    void InstallUpdate();

    /// Only while it downloads.
    void CancelUpdate();
    void OpenDateAndTime();
    void OpenPage(AppPage page);
    void ShowWindow();
    void Quit();

    /// After the question whether to disconnect.
    void DisconnectAndQuit(QuitQuestion question);
}

/// What the links in the settings open.
public enum AppPage { Licenses, Privacy, SourceCode, NewVersion }
