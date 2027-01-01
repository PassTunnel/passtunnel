namespace PassTunnel.App.State;

/// The text of a notification. Windows draws it, with the app's name and icon above. A click opens the window with the profile. The words are
/// those of the Mac app.
/// <param name="Connects">A click is also the wish to connect: Windows Hello asks then.</param>
public sealed record Notice(ProfileState Profile, string Title, string Text, bool Connects = false)
{
    /// Not a failure: the server or the network ended it.
    public static Notice Dropped(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeDropped, profile.Name), Texts.NoticeDroppedText);

    /// It dropped, and the app makes it again.
    public static Notice Reconnecting(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeDropped, profile.Name),
            profile.Connection is Connection.Reconnecting { Seconds: null } ? Texts.NoticeReconnectingOffline
            : profile.GivesCodes ? Texts.NoticeReconnectingCode : Texts.NoticeReconnecting);

    public static Notice NotReconnected(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeNotReconnected, profile.Name), profile.Failure!.WhyItStopped!);

    /// It dropped, and the user has to confirm the next one.
    public static Notice NeedsConfirmation(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeDropped, profile.Name), Texts.NoticeConfirm, Connects: true);

    public static Notice SignInExpired(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeExpired, profile.Name), Texts.NoticeExpiredText);

    /// Only while the window is not visible, as is `Failed`. After a drop always, because then nobody clicked.
    public static Notice Connected(ProfileState profile) =>
        new(profile, string.Format(Texts.ConnectedTo, profile.Name), $"{profile.Address} · {profile.Server.Split(':')[0]}");

    public static Notice Failed(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeFailed, profile.Name), profile.LongStatus);
}
