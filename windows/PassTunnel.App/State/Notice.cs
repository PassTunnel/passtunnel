namespace PassTunnel.App.State;

/// The text of a notification. Windows draws it, with the app's name and icon above. A click opens the window with the profile. The words are
/// those of the Mac app.
public sealed record Notice(ProfileState Profile, string Title, string Text)
{
    /// Not a failure: the server or the network ended it.
    public static Notice Dropped(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeDropped, profile.Name), Texts.NoticeDroppedText);

    /// It dropped, and the app makes it again.
    public static Notice Reconnecting(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeDropped, profile.Name),
            profile.Connection is Connection.Reconnecting { Seconds: null } ? Texts.NoticeReconnectingOffline
            : profile.HasCode ? Texts.NoticeReconnectingCode : Texts.NoticeReconnecting);

    public static Notice NotReconnected(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeNotReconnected, profile.Name), profile.Failure!.WhyItStopped!);

    public static Notice SignInExpired(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeExpired, profile.Name), Texts.NoticeExpiredText);

    /// Only while the window is not visible, as is `Failed`. After a drop always, because then nobody clicked.
    public static Notice Connected(ProfileState profile) =>
        new(profile, string.Format(Texts.ConnectedTo, profile.Name), $"{profile.Address} · {HostOf(profile.ShownServer)}");

    /// "vpn.example.com" of "vpn.example.com:443", and "2001:db8::1" of "[2001:db8::1]:443".
    private static string HostOf(string server) => (server.LastIndexOf(':') is > 0 and var at && at > server.LastIndexOf(']') ? server[..at] : server).Trim('[', ']');

    public static Notice Failed(ProfileState profile) =>
        new(profile, string.Format(Texts.NoticeFailed, profile.Name), profile.LongStatus);
}
