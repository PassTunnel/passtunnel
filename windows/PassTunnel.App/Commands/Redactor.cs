using System.Text.RegularExpressions;
using PassTunnel.App.Live;

namespace PassTunnel.App.Commands;

/// Takes out whatever looks like a credential, as `LogRedactor` on the Mac and with the same patterns. What a server says is only kept without what was sent
/// to it (`Echo`), so this is a second line of defence, for unusual servers and configurations.
/// <param name="secrets">Values that never come out.</param>
internal sealed partial class Redactor(IEnumerable<string> secrets)
{
    public const string Mask = "<redacted>";

    /// A shorter one is in any text by chance. The longest first: another one can be a part of it.
    private readonly IReadOnlyList<string> secrets = [.. secrets.Where(secret => secret.Length >= 3).OrderByDescending(secret => secret.Length)];

    /// A token that the server gives, which is as good as a sign-in.
    [GeneratedRegex(@"\b(auth-token(?:-user)?)([ ,=]+)[^\s,]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    /// Answers to a challenge of OpenVPN.
    [GeneratedRegex(@"\b((?:SC|C)?RV1:)\S+")]
    private static partial Regex Challenge();

    /// "password = …", "otp: …", "token=…"
    [GeneratedRegex(@"\b(pass(?:word|wd|phrase)?|secret|otp|token|response)(\s*[=:]\s*)\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Named();

    public string? Redact(string? text)
    {
        if (text == null) return null;
        foreach (var secret in secrets) text = text.Replace(secret, Mask);
        return Named().Replace(Challenge().Replace(Token().Replace(text, "$1$2" + Mask), "$1" + Mask), "$1$2" + Mask);
    }

    /// What comes from outside in it.
    public ActivityEvent Redact(ActivityEvent what) =>
        what with { Host = Redact(what.Host), Username = Redact(what.Username), Reply = Redact(what.Reply), Reason = Redact(what.Reason) };
}
