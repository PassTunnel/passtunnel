namespace PassTunnel.App.State;

/// What the views can ask for beyond showing something else. Implemented with example data now (`ExampleActions`), and later by the
/// part that talks to the service, the profile library and Windows.
public interface IAppActions
{
    void Connect(ProfileState profile);

    /// Also ends a connect that is under way.
    void Disconnect(ProfileState profile);

    /// Reads an .ovpn file and shows its review, or why it cannot be added.
    void OpenFile(string path);

    /// Reads the clipboard into `secret`.
    void PasteSecret(SecretState secret);

    /// Checks what was typed into `secret`.
    void ReadSecret(SecretState secret);

    ProfileState Add(ReviewState review);
    void Save(EditState edit);
    void Delete(ProfileState profile);
    void CopyCode(ProfileState profile);
    void CopyPasswordAndCode(ProfileState profile);
    void CopyDetails(ProfileState profile);
    void OpenDateAndTime();
    void OpenPage(AppPage page);
    void ShowWindow();
    void Quit();
}

/// What the links in the settings open.
public enum AppPage { Licenses, Privacy, SourceCode }
