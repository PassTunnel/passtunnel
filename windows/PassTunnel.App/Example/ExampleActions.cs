using PassTunnel.App.State;

namespace PassTunnel.App.Example;

/// Answers every wish of the views at once and in memory. It reads no file, sends nothing and leaves the clipboard alone.
public sealed class ExampleActions(AppState app) : IAppActions
{
    /// Set by the window's side: showing and closing windows is not for the state.
    public Action? WindowWanted { get; set; }
    public Action? QuitWanted { get; set; }

    public void Connect(ProfileState profile)
    {
        profile.Connection = ExampleData.Up(profile.Now);
        profile.Activity = ExampleData.ConnectedActivity(profile, profile.Now);
    }

    public void Disconnect(ProfileState profile)
    {
        profile.Connection = new Connection.None();
        profile.Activity = [.. profile.Activity, new(profile.Now, Texts.ActivityDisconnected)];
    }

    public void OpenFile(string path) => app.ShowReview(ExampleData.Review(app, Path.GetFileName(path), Folder(path)));

    private static string Folder(string path) => Path.GetFileName(Path.GetDirectoryName(path)) ?? "";

    public void PasteSecret(SecretState secret) => secret.Code = ExampleData.Code("New", DateTimeOffset.Now);

    public void ReadSecret(SecretState secret)
    {
        // Base32, as an authenticator app shows it, or a link. The real check is the library's.
        var text = secret.Text.Replace(" ", "");
        var isLink = text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase);
        secret.IsWrong = !isLink && text.Any(letter => !(char.IsAsciiLetter(letter) || letter is >= '2' and <= '7' or '='));
        if (!secret.IsWrong && (isLink || text.Length >= 16)) secret.Code = ExampleData.Code("New", DateTimeOffset.Now);
    }

    public ProfileState Add(ReviewState review) =>
        ExampleData.Add(app, review.Name.Trim(), review.Server, DateTimeOffset.Now, review.Transport, review.Secret.IsAdded);

    public void Save(EditState edit)
    {
        var profile = edit.Profile;
        (profile.Name, profile.UserName, profile.FileName) = (edit.Name.Trim(), edit.UserName.Trim(), edit.File);
        (profile.Format, profile.Code) = ((CodeFormat)edit.FormatIndex, edit.Secret.Code);
    }

    public void Delete(ProfileState profile) => app.Remove(profile);
    public void CopyCode(ProfileState profile) => ShowCopied(isCopied => profile.CodeCopied = isCopied);
    public void CopyPasswordAndCode(ProfileState profile) => ShowCopied(isCopied => profile.PasswordCopied = isCopied);
    public void CopyDetails(ProfileState profile) => ShowCopied(isCopied => profile.DetailsCopied = isCopied);

    private static async void ShowCopied(Action<bool> show)
    {
        show(true);
        await Task.Delay(1600);
        show(false);
    }

    public void OpenDateAndTime() { }
    public void OpenPage(AppPage page) { }
    public void ShowWindow() => WindowWanted?.Invoke();
    public void Quit() => QuitWanted?.Invoke();
}
