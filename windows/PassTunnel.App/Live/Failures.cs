using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// What the service's replies mean for the user (docs/WINDOWS_PRIVILEGED_SERVICE.md, "Sign-in").
public static class Failures
{
    /// For what the app knows before it asks the service.
    /// <param name="other">The name of the profile that is in the way, if it is known.</param>
    public static Failure BothTakeAllTraffic(string? other, bool sent = false) => new(FailureKind.Conflict, sent, string.Format(Texts.ConflictAllTraffic, other ?? Texts.ConflictOther));
    public static Failure SameNetwork(string? other, bool sent = false) => new(FailureKind.Conflict, sent, string.Format(Texts.ConflictAddress, other ?? Texts.ConflictOther));

    public static Failure OneAnyConnect(string? other, bool sent = false) => new(FailureKind.Conflict, sent, string.Format(Texts.ConflictOnlyOne, other ?? Texts.ConflictOther));

    public static Failure TooMany(bool sent = false) => new(FailureKind.Conflict, sent, Texts.ConflictTooMany);

    /// The setup could not make the adapter for Cisco AnyConnect. It must not touch that of another program, so with `OtherDriver` it does not help to install
    /// again alone.
    /// <param name="reason">`Reasons.OtherDriver` or `Reasons.NotAdded`. Null from a service that does not say it.</param>
    public static Failure NoAdapter(string? reason, bool sent = false) =>
        reason == Reasons.OtherDriver ? new(FailureKind.OldDriver, sent, Texts.Reason_adapter_missing_other_driver + ".") : new(FailureKind.Other, sent, Texts.Reason_adapter_missing_anyconnect + ".");

    /// <param name="sent">Whether the sign-in went to the server, or may have.</param>
    /// <param name="wasUp">It was connected before.</param>
    /// <param name="hasMoved">This PC has got another network, or lost its own, shortly before.</param>
    /// <param name="other">The name of the profile whose connection is in the way, if the reply says which.</param>
    /// <param name="isAnyConnect">The service speaks of a Cisco AnyConnect server. What the server says in it no longer repeats the sign-in.</param>
    public static Failure Explain(Reply reply, bool sent, bool wasUp, int? secondsLeft = null, bool hasMoved = false, string? other = null, bool isAnyConnect = false) =>
        ((isAnyConnect ? ExplainAnyConnect(reply, sent, wasUp, hasMoved) : null) ?? ExplainKind(reply, sent, wasUp, secondsLeft, hasMoved, other)) with { IsTemporary = IsTemporary(reply, sent, wasUp) };

    /// For a sentence that goes on after it, or ends with a full stop of its own.
    public static string? WithoutStop(string? words) => words?.TrimEnd(' ', '.') is { Length: > 0 } rest ? rest : null;

    /// Null for what is said of an OpenVPN connection in the same words. The user is signed in already, so none of these is about the sign-in.
    private static Failure? ExplainAnyConnect(Reply reply, bool sent, bool wasUp, bool hasMoved)
    {
        if (reply.Code == ConnectCodes.AdapterMissing) return NoAdapter(reply.Reason, sent);
        if (reply.Code is not ("connect_failed" or "disconnected")) return null;
        // The next sign-in shows the key again, and asks the user about it then.
        if (reply.Reason == Reasons.KeyChanged) return new(FailureKind.NotTrusted, sent, Texts.KeyChangedMessage, Pin: reply.Server?.Pin, IsKeyChange: true);
        var why = reply.Reason switch
        {
            null => null,
            Reasons.ServerLost or Reasons.RouteLost when wasUp => WhyLost(reply.Reason, hasMoved),
            Reasons.ServerEnded when reply.Server?.Limit == "session" => Texts.LimitSession,
            Reasons.ServerEnded when reply.Server?.Limit == "idle" => Texts.LimitIdle,
            var reason => Texts.ResourceManager.GetString("Detail_" + reason, Texts.Culture) ?? reason
        };
        // The detail is for a log, and never the server's.
        var word = Words(reply.Detail);
        if (!wasUp && reply is { Code: "connect_failed", Reason: Reasons.NoConnection or Reasons.ServerLost or Reasons.Timeout }) return new(FailureKind.Unreachable, sent, why, Word: word);
        var says = WithoutStop(Words(reply.Server?.Message));
        if (wasUp) return new(FailureKind.Dropped, sent, why, Word: word, ServerSays: says);
        var text = why == null ? Texts.Reason_connect_failed_anyconnect : string.Format(Texts.ReasonBecause, Texts.Reason_connect_failed_anyconnect, why);
        return new(FailureKind.Other, sent, text + ".", Word: word, ServerSays: says);
    }

    /// The ones that are known to be harmless, so that whatever else the service says, now or later, is not tried again.
    private static bool IsTemporary(Reply reply, bool sent, bool wasUp) => wasUp
        ? reply is { Code: "service_stopping" } || reply.Code == "disconnected" && IsLoss(reply.Reason)
            // A service that has just started and knows of no connection: the one before it ended without a word, and OpenVPN with it.
            || reply is { Code: "disconnected", Reason: null, Detail: null, LastEnd: null }
        : !sent && reply is { SignInSent: false, Code: "connect_failed" or "service_stopping" or "busy" or "updating" or ConnectCodes.AlreadyConnected or "adapter_missing" or "adapter_in_use" or "adapter_not_usable" };

    private static bool IsLoss(string? reason) => reason is
        Reasons.ServerLost or Reasons.OpenVpnExited or Reasons.AddressChanged or Reasons.RouteLost or Reasons.DnsLost or Reasons.FilterLost
            // Of Cisco AnyConnect, where a new sign-in puts it right, as on the Mac. The server has refused no sign-in.
            or Reasons.SessionRefused or Reasons.SettingsChanged or Reasons.ProgramFailed;

    /// It was up, and nobody ended it.
    internal static bool IsLost(SessionEnd end) => end is { Code: "disconnected", ConnectMilliseconds: not null } && IsLoss(end.Reason);

    private static Failure ExplainKind(Reply reply, bool sent, bool wasUp, int? secondsLeft, bool hasMoved, string? other)
    {
        switch (reply.Code)
        {
            case "sign_in_refused": return new(FailureKind.SignInRejected, sent, Shown(reply), secondsLeft);
            case "sign_in_expired": return new(FailureKind.SignInExpired, sent);
            case "service_stopping": return new(FailureKind.ServiceNotRunning, sent);
            case "config_not_allowed" when reply.Line is { } line:
                return new(FailureKind.ProfileRefused, sent, line.Reason, Line: new ProfileLine(line.Number, line.Directive));
            case "config_not_allowed" or "config_too_large": return new(FailureKind.ProfileRefused, sent, Shown(reply));
            case ConnectCodes.FullTunnel when !wasUp: return BothTakeAllTraffic(other, sent);
            case ConnectCodes.SameNetwork when !wasUp: return SameNetwork(other, sent);
            case ConnectCodes.OneAnyConnect when !wasUp: return OneAnyConnect(other, sent);
            case ConnectCodes.TooMany when !wasUp: return TooMany(sent);
            // Somebody else's session can only be there when this one is over.
            case ConnectCodes.InUse when !wasUp: return new(FailureKind.InUse, sent);
        }
        if (wasUp && reply is { Code: "disconnected", Reason: Reasons.ServerLost or Reasons.RouteLost })
            return new(FailureKind.Dropped, sent, WhyLost(reply.Reason, hasMoved), Word: Words(reply.Detail));
        if (wasUp) return new(FailureKind.Dropped, sent, reply.Code == "disconnected" ? Shown(reply) : Reason(reply));
        if (reply is { Code: "connect_failed", Reason: Reasons.Timeout })
            return new(FailureKind.Unreachable, sent, string.Format(Texts.TimedOut, PipeClient.ConnectSeconds), Word: Words(reply.Detail));
        // OpenVPN ends without having sent anything when no server answers.
        if (IsNoAnswer(reply.Code, reply.Reason, sent))
            return new(FailureKind.Unreachable, sent, Words(reply.Detail));
        return new(FailureKind.Other, sent, Reason(reply) + ".");
    }

    /// <param name="noReply">Other words for a request without a reply.</param>
    public static Failure Explain(ServiceFailure failure, bool sent, string? noReply = null) =>
        ExplainKind(failure, sent, noReply) with { IsTemporary = !sent && failure is { State: ServiceState.NotRunning or null, Code: null } };

    private static Failure ExplainKind(ServiceFailure failure, bool sent, string? noReply) => failure switch
    {
        { State: ServiceState.NoAccess } => new(FailureKind.NoAccess, sent),
        { Code: { } code } => new(FailureKind.Other, sent, Reason(new Reply(code)) + "."),
        { State: not null } => new(FailureKind.ServiceNotRunning, sent),
        _ when sent => new(FailureKind.Other, sent, (noReply ?? Texts.ReasonNoReply) + "."),
        _ => new(FailureKind.ServiceNotRunning, sent)
    };

    /// Whether no server answered.
    internal static bool IsNoAnswer(string code, string? reason, bool sent) =>
        code == "connect_failed" && (reason is Reasons.Timeout or Reasons.ServerLost or Reasons.NoConnection || !sent && reason == Reasons.OpenVpnExited);

    /// After a change of network neither the server nor another program had anything to do with it.
    private static string WhyLost(string reason, bool hasMoved) =>
        hasMoved ? Texts.DetailNetworkChanged : Texts.ResourceManager.GetString("Detail_" + reason, Texts.Culture)!;

    /// How the last connection ended, for a page that has nothing newer to say. Null for a try that the user has given up.
    public static LastEnd? Explain(SessionEnd end, bool hasMoved = false)
    {
        var wasUp = end.ConnectMilliseconds != null;
        if (!wasUp && end.Code == "disconnected") return null;
        var why = end switch
        {
            { Code: "sign_in_refused" } => Texts.LastRefused,
            { Code: "sign_in_expired" } => Texts.LastExpired,
            _ when !wasUp => IsNoAnswer(end.Code, end.Reason, end.SignInSent) ? Texts.LastNoAnswer : null,
            { Reason: Reasons.Requested } => Texts.LastByYou,
            { Reason: Reasons.ServerEnded, Server.Limit: "session" } => Texts.LimitSession,
            { Reason: Reasons.ServerEnded, Server.Limit: "idle" } => Texts.LimitIdle,
            { Reason: Reasons.ServerLost or Reasons.RouteLost } => WhyLost(end.Reason, hasMoved),
            { Reason: { } reason } => Texts.ResourceManager.GetString("Detail_" + reason, Texts.Culture),
            _ => null
        };
        return new(end.At.ToLocalTime(), wasUp, why);
    }

    /// In the app's words if it has any, with those of the service.
    private static string Reason(Reply reply)
    {
        var text = Texts.ResourceManager.GetString("Reason_" + reply.Code, Texts.Culture) ?? string.Format(Texts.ReasonUnknown, reply.Code);
        return Shown(reply) is { } detail ? string.Format(Texts.ReasonBecause, text, detail) : text;
    }

    /// Why it ended, with what OpenVPN or Windows says about it.
    private static string? Shown(Reply reply)
    {
        var detail = Words(reply.Detail);
        if (Words(reply.Reason) is not { } reason) return detail;
        var text = Texts.ResourceManager.GetString("Detail_" + reason, Texts.Culture) ?? reason;
        return detail == null ? text : $"{text}: {detail}";
    }

    private static string? Words(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
