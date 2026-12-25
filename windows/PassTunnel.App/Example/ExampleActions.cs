using PassTunnel.App.State;

namespace PassTunnel.App.Example;

/// Answers every wish of the views at once and in memory. It reads no file, sends nothing and leaves the clipboard alone.
public sealed class ExampleActions(AppState app) : IAppActions
{
    public void Connect(ProfileState profile, string? password = null, string? code = null, IReadOnlyList<(ProfileState Other, string? Held)>? instead = null)
    {
        foreach (var (other, _) in instead ?? []) Disconnect(other);
        profile.Connection = ExampleData.Up(profile.Now);
        profile.Activity = ExampleData.ConnectedActivity(profile, profile.Now);
    }

    /// "Lab" overlaps with "Work".
    public IReadOnlyList<Overlap> OverlapsOf(ProfileState profile) =>
        profile.Name == "Lab" && app.Profiles.FirstOrDefault(other => other is { Name: "Work", IsActive: true }) is { } work ? [ExampleData.Overlap(work)] : [];

    public string? HeldBy(ProfileState profile) => profile.HoldsConnection ? profile.Id : null;

    public void Disconnect(ProfileState profile)
    {
        profile.Connection = new Connection.None();
        profile.Activity = [.. profile.Activity, new(profile.Now, Texts.ActivityDisconnected)];
    }

    public void Disconnect(IReadOnlyList<Stranger> strangers) => app.Strangers = [];

    public void OpenFile(string path) => app.ShowReview(ExampleData.Review(app, Path.GetFileName(path), Folder(path)));

    private static string Folder(string path) => Path.GetFileName(Path.GetDirectoryName(path)) ?? "";

    public void PasteSecret(SecretState secret) => secret.Code = ExampleData.Code("New", DateTimeOffset.Now);

    public void ReadPicture(SecretState secret, string path) => PasteSecret(secret);
    public void ScanScreen(SecretState secret) => PasteSecret(secret);

    public void ReadSecret(SecretState secret)
    {
        // Base32, as an authenticator app shows it, or a link. The real check is the library's.
        var text = secret.Text.Replace(" ", "");
        if (text == "") return;
        var isLink = text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase);
        secret.IsWrong = !isLink && text.Any(letter => !(char.IsAsciiLetter(letter) || letter is >= '2' and <= '7' or '='));
        if (!secret.IsWrong && (isLink || text.Length >= 16)) secret.Code = ExampleData.Code("New", DateTimeOffset.Now);
    }

    /// At the time of the example, so that the pictures are always the same.
    public void ShowCode(SecretState secret) => secret.Code = ExampleData.Code(
        (app.Dialog as FormState)?.Profile?.Name ?? "New", app.Profiles.FirstOrDefault()?.Now ?? DateTimeOffset.Now, secret.Settings);

    public ProfileState? Add(ReviewState review) =>
        ExampleData.Add(app, review.Name.Trim(), review.Server, DateTimeOffset.Now, review.Transport, review.Secret.IsAdded);

    public void ReplaceFile(EditState edit, string path) => edit.File = Path.GetFileName(path);

    public bool Save(EditState edit)
    {
        var profile = edit.Profile;
        (profile.Name, profile.UserName, profile.FileName) = (edit.Name.Trim(), edit.UserName.Trim(), edit.File);
        (profile.Format, profile.Code, profile.Codes) = ((CodeFormat)edit.FormatIndex, edit.AsksCode ? null : edit.Secret.Code, edit.Secret.Settings);
        profile.Reconnects = edit.Reconnects;
        (profile.AsksPassword, profile.AsksCode, profile.HasPassword) = (edit.AsksPassword, edit.AsksCode, !edit.AsksPassword);
        return true;
    }

    public ProfileState? Save(AccountState edit)
    {
        var profile = edit.Profile ?? ExampleData.AddAccount(app, edit.Name.Trim(), DateTimeOffset.Now);
        (profile.Name, profile.UserName, profile.Code, profile.Codes) = (edit.Name.Trim(), edit.UserName.Trim(), edit.Secret.Code, edit.Secret.Settings);
        profile.HasPassword = !edit.RemovesPassword && (edit.Password.Length > 0 || edit.Profile?.HasPassword == true);
        return profile;
    }

    public ProfileState? Save(AnyConnectState edit)
    {
        var profile = edit.Profile ?? ExampleData.AddAnyConnect(app, edit.Name.Trim(), DateTimeOffset.Now);
        (profile.Name, profile.UserName, profile.Code) = (edit.Name.Trim(), edit.UserName.Trim(), edit.AsksCode ? null : edit.Secret.Code);
        return profile;
    }

    public FormState Edit(ProfileState profile) => new AnyConnectState(
        profile, new("https://vpn.example.com/engineering", "Staff", SendsCodeSeparately: profile.SendsCodeSeparately, Format: profile.Format, Template: profile.Template), app, this);
    public void Share(ProfileState profile, string path) => profile.Shared = string.Format(Texts.Shared, Path.GetFileName(path));
    public string? Trust(ProfileState profile, TrustOffer offer) => null;
    public string? UseGroup(ProfileState profile, GroupOffer offer, string group) => null;

    public void Delete(ProfileState profile, string? held) => app.Remove(profile);
    public void CopyCode(ProfileState profile) => ShowCopied(isCopied => profile.CodeCopied = isCopied);
    public void CopyUserName(ProfileState profile) => ShowCopied(isCopied => profile.UserNameCopied = isCopied);
    public void CopyPassword(ProfileState profile) => ShowCopied(isCopied => profile.PasswordAloneCopied = isCopied);
    public void CopyPasswordAndCode(ProfileState profile) => ShowCopied(isCopied => profile.PasswordCopied = isCopied);
    public void CopyDetails(ProfileState profile) => ShowCopied(isCopied => profile.DetailsCopied = isCopied);

    public void CopyCommand(SetupState setup) => ShowCopied(isCopied => setup.CommandCopied = isCopied);
    public void CheckService() => app.ShowProfile();

    private static async void ShowCopied(Action<bool> show)
    {
        show(true);
        await Task.Delay(1600);
        show(false);
    }

    public void CheckForUpdates() { }
    public void InstallUpdate() { }
    public void CancelUpdate() { }
    public void OpenDateAndTime() { }
    public void OpenPage(AppPage page) { }
    public void ShowWindow() { }
    public void Quit() { }
    public void DisconnectAndQuit(QuitQuestion question) { }
}
