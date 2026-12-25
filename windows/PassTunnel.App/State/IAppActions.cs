namespace PassTunnel.App.State;

/// What the views can ask for beyond showing something else: `LiveActions` does it, and `ExampleActions` pretends to for the pictures.
public interface IAppActions
{
    /// <param name="password">What the user typed, for a profile that asks for it. So is <paramref name="code"/>.</param>
    /// <param name="instead">Connections that end first, and are over before this one begins, each with the name of the one that the user has agreed to end
    /// (`HeldBy`). If there is another one of that profile by then, it stays, and the user is asked again.</param>
    void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<(ProfileState Other, string? Held)>? instead = null);

    /// The connections, also those that come up, end or are made again, that would take something this profile takes too.
    IReadOnlyList<Overlap> OverlapsOf(ProfileState profile);

    /// The name of the connection that the user sees of this profile now, and can agree to end. Another one has another. Null when there is none.
    string? HeldBy(ProfileState profile);

    /// Also ends a connect that is under way. Other connections stay.
    void Disconnect(ProfileState profile);

    /// Ends these, and no other.
    void Disconnect(IReadOnlyList<Stranger> strangers);

    /// Reads an .ovpn file and shows its review, or a shared profile and shows its form, or why it cannot be added.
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

    /// False when it could not be saved. Then `edit` says why.
    bool Save(EditState edit);

    /// Adds the account or changes it. Null when it could not be saved. Then `edit` says why.
    ProfileState? Save(AccountState edit);

    /// Also for a Cisco AnyConnect profile.
    ProfileState? Save(AnyConnectState edit);

    /// The form of a Cisco AnyConnect profile, with what is saved.
    FormState Edit(ProfileState profile);

    /// Writes a shared profile, without a user name, a password or a secret. A notice on the page says whether it worked.
    void Share(ProfileState profile, string path);

    /// Null, or why the profile does not trust that key now.
    string? Trust(ProfileState profile, TrustOffer offer);

    /// Saves the group for the sign-in. Null, or why it could not be saved, or does not fit the profile any more.
    string? UseGroup(ProfileState profile, GroupOffer offer, string group);
    /// <param name="held">`HeldBy` when the user was asked. If there is another connection by now, they are asked again.</param>
    void Delete(ProfileState profile, string? held);
    void CopyUserName(ProfileState profile);

    /// The saved password alone.
    void CopyPassword(ProfileState profile);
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
