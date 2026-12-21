namespace PassTunnel.App.State;

/// The text of a notification. Windows draws it, with the app's name and icon above. The words are those of the Mac app.
public sealed record Notice(string Title, string Text, string? Action = null)
{
    /// Not a failure: the server or the network ended it.
    public static Notice Dropped(ProfileState profile) =>
        new(string.Format(Texts.NoticeDropped, profile.Name), Texts.NoticeDroppedText, Texts.Connect);

    public static Notice SignInExpired(ProfileState profile) =>
        new(string.Format(Texts.NoticeExpired, profile.Name), Texts.NoticeExpiredText, Texts.Connect);

    /// Only while the window is not visible, as is `Failed`.
    public static Notice Connected(ProfileState profile) =>
        new(string.Format(Texts.ConnectedTo, profile.Name), $"{profile.Address} · {profile.Server.Split(':')[0]}");

    public static Notice Failed(ProfileState profile) =>
        new(string.Format(Texts.NoticeFailed, profile.Name), profile.LongStatus, Texts.TryAgain);
}
