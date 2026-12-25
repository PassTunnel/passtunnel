using System.Text.RegularExpressions;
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
            string.Format(Texts.DetailsServer, failure.Server ?? profile.Server, profile.Transport),
            string.Format(Texts.DetailsResult, WithoutUser(profile.Failure!.Long, profile.UserName)),
            failure.Reason is { Length: > 0 } reason ? string.Format(Texts.DetailsReason, WithoutUser(failure.Word is { } word ? $"{reason} ({word})" : reason, profile.UserName)) : null,
            failure.Pin is { } pin ? string.Format(Texts.DetailsKey, pin) : null,
            failure.Line is { } line ? string.Format(Texts.LineAndReason, line.Number, line.Text) : null,
            failure.SignInSent ? Texts.DetailsSent : Texts.DetailsNotSent,
            failure is { SignInSent: true, SecondsLeft: { } left } ? string.Format(Texts.DetailsCode, left) : null,
            profile.Activity is [.., var last] ? string.Format(Texts.DetailsAt, last.At.ToString("yyyy-MM-dd HH:mm:ss zzz")) : null
        };
        return string.Join(Environment.NewLine, lines.Where(text => text != null));
    }

    /// What the server says can name the user, with or without the domain.
    private static string WithoutUser(string text, string userName)
    {
        var alone = userName[(userName.LastIndexOf('\\') + 1)..].Split('@')[0];
        foreach (var name in new[] { userName, alone }.Where(name => name.Length > 0))
            text = Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])", "•••", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text;
    }
}
