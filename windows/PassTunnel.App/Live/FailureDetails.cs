using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// "Copy details" of a failure, for the user's IT team: never a password, a code, a user name or a secret.
public static class FailureDetails
{
    public static string Text(ProfileState profile, Failure failure, string version)
    {
        var lines = new List<string?>
        {
            $"PassTunnel, {version}, {Environment.OSVersion.VersionString}",
            string.Format(Texts.DetailsProfile, profile.Name),
            string.Format(Texts.DetailsServer, profile.Server, profile.Transport),
            string.Format(Texts.DetailsResult, profile.Failure!.Long),
            failure.Reason is { Length: > 0 } reason ? string.Format(Texts.DetailsReason, reason) : null,
            failure.Line is { } line ? string.Format(Texts.LineAndReason, line.Number, line.Text) : null,
            failure.SignInSent ? Texts.DetailsSent : Texts.DetailsNotSent,
            failure is { SignInSent: true, SecondsLeft: { } left } ? string.Format(Texts.DetailsCode, left) : null,
            profile.Activity is [.., var last] ? string.Format(Texts.DetailsAt, last.At.ToString("yyyy-MM-dd HH:mm:ss zzz")) : null
        };
        return string.Join(Environment.NewLine, lines.Where(text => text != null));
    }
}
