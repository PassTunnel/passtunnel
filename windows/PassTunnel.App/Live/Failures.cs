using System.Globalization;
using System.Text.RegularExpressions;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the service's replies mean for the user (docs/WINDOWS_PRIVILEGED_SERVICE.md, "Sign-in").
public static partial class Failures
{
    /// The service gives a connect this long.
    private const int ServiceSeconds = 60;

    /// <param name="sent">Whether the sign-in went to the server, or may have.</param>
    /// <param name="wasUp">It was connected before.</param>
    public static Failure Explain(Reply reply, bool sent, bool wasUp, int? secondsLeft = null)
    {
        var detail = reply.Detail ?? "";
        switch (reply.Code)
        {
            case "sign_in_refused": return new(FailureKind.SignInRejected, sent, Shown(reply.Detail), secondsLeft);
            case "sign_in_expired": return new(FailureKind.SignInExpired, sent);
            case "service_stopping": return new(FailureKind.ServiceNotRunning, sent);
            case "config_not_allowed" when LinePattern().Match(detail) is { Success: true } line:
                return new(FailureKind.ProfileRefused, sent, line.Groups[3].Value,
                    Line: new ProfileLine(int.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture), line.Groups[2].Value));
            case "config_not_allowed" or "config_too_large": return new(FailureKind.ProfileRefused, sent, Shown(reply.Detail));
            // Somebody else's session can only be there when this one is over.
            case "in_use" when !wasUp: return new(FailureKind.InUse, sent);
        }
        if (wasUp) return new(FailureKind.Dropped, sent, reply.Code == "disconnected" ? Shown(reply.Detail) : Reason(reply));
        // The service has no code of its own for "no server answered". `openvpn_exited 0x…` is an openvpn.exe that did not even start.
        if (reply.Code == "connect_failed" && detail == "timeout")
            return new(FailureKind.Unreachable, sent, string.Format(Texts.TimedOut, ServiceSeconds));
        if (reply.Code == "connect_failed" && (detail.StartsWith("server_lost ") || !sent && ExitPattern().IsMatch(detail)))
            return new(FailureKind.Unreachable, sent, detail[(detail.IndexOf(' ') + 1)..]);
        return new(FailureKind.Other, sent, Reason(reply) + ".");
    }

    public static Failure Explain(ServiceFailure failure, bool sent) => failure switch
    {
        { State: ServiceState.NoAccess } => new(FailureKind.NoAccess, sent),
        { State: not null } => new(FailureKind.ServiceNotRunning, sent),
        { Code: { } code } => new(FailureKind.Other, sent, Reason(new Reply(code)) + "."),
        _ when sent => new(FailureKind.Other, sent, Texts.ReasonNoReply + "."),
        _ => new(FailureKind.ServiceNotRunning, sent)
    };

    /// In the app's words if it has any, with those of the service.
    private static string Reason(Reply reply)
    {
        var text = Texts.ResourceManager.GetString("Reason_" + reply.Code, Texts.Culture) ?? string.Format(Texts.ReasonUnknown, reply.Code);
        return Shown(reply.Detail) is { } detail ? string.Format(Texts.ReasonBecause, text, detail) : text;
    }

    private static string? Shown(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        detail = detail.Trim();
        // The first word can be fixed text, for a program.
        var text = Texts.ResourceManager.GetString("Detail_" + detail.Split(' ')[0], Texts.Culture);
        return text == null ? detail : string.Format(Texts.ReasonBecause, text, detail);
    }

    /// `line 17: cryptoapicert: the service must not …`, as `ConfigPolicy` writes it.
    [GeneratedRegex(@"\Aline ([1-9]\d{0,6}): (.+?): (.+)\z", RegexOptions.Singleline)]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"\Aopenvpn_exited (?!0x)\S")]
    private static partial Regex ExitPattern();
}
