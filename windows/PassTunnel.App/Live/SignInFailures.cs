using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// What the end of a sign-in to a Cisco AnyConnect server means for the user (docs/WINDOWS_CONNECT_PROGRAM.md, "How it ends").
public static class SignInFailures
{
    /// <param name="result">Not one that is signed in. What the server says in it no longer repeats the sign-in.</param>
    /// <param name="secondsLeft">Of the code, when it was sent.</param>
    public static Failure Explain(SignInResult result, StoredProfile profile, int? secondsLeft)
    {
        var sent = result.IsSent;
        Failure Other(string text) => new(FailureKind.Other, sent, text + ".");
        Failure NoAnswer(string text) => new(FailureKind.Unreachable, sent, text, IsTemporary: !sent);
        return result.Why switch
        {
            "refused" => new(FailureKind.SignInRejected, sent, Failures.WithoutStop(result.Message), result.CodeSent || !profile.SendsCodeSeparately ? secondsLeft : null),
            "certificate" => NotTrusted(result, profile),
            "group_needed" => new(FailureKind.GroupNeeded, sent, Texts.GroupNeededMessage, Groups: new(profile.Target, result.Groups)),
            "group_unknown" => new(FailureKind.GroupNeeded, sent, string.Format(Texts.GroupUnknownMessage, profile.Group), Groups: new(profile.Target, result.Groups)),
            "single_sign_on" => new(FailureKind.SingleSignOn, sent),
            "client_certificate" => new(FailureKind.ClientCertificate, sent),
            "host_scan" => new(FailureKind.HostScan, sent),
            "host_not_found" => NoAnswer(Texts.NoSuchHost),
            "no_connection" => NoAnswer(sent ? Texts.NoServerSent : Texts.NoServer) with { Word = result.Detail },
            // It had answered, and it was the user who did not.
            "timeout" when result.IsUnanswered => new(FailureKind.CodeTooLate, sent),
            "timeout" => NoAnswer(string.Format(Texts.TimedOut, 60)),
            "redirected" => Other(string.Format(Texts.ReasonRedirected, Name(result))),
            "more_answers_needed" => Other(string.Format(Texts.ReasonMoreAnswers, result.Field)),
            "unexpected_answer" => Other(Texts.ReasonNotAnyConnect) with { Word = result.Detail },
            "bad_input" => Other(string.Format(Texts.ReasonBadInput, FieldName(result.Field))) with { Word = result.Detail },
            "requested" => Other(Texts.ReasonSignInStopped),
            SignInProgram.NotStarted => Other(Texts.ReasonStillStarting),
            SignInProgram.WrongVersion => Other(Texts.ReasonProgramVersion),
            _ => Other(Texts.ReasonProgramBroken) with { Word = result.Detail }
        };
    }

    private static string Name(SignInResult result) => result.Port is null or 443 ? result.Host ?? "" : $"{result.Host}:{result.Port}";

    private static string FieldName(string? field) => field switch
    {
        "host" or "port" or "user_group" => Texts.Server,
        "group" => Texts.GroupLabel,
        "username" => Texts.UserName,
        "password" => Texts.Password,
        "pin" => Texts.ServerKey,
        "code" => Texts.CodeSecret,
        _ => Texts.SignIn
    };

    private static Failure NotTrusted(SignInResult result, StoredProfile profile)
    {
        var isChange = result.Problem == "changed";
        var reason = result.Problem switch
        {
            "changed" => Texts.KeyChangedMessage,
            "unknown_issuer" => Texts.UntrustedIssuer,
            "wrong_name" => Texts.UntrustedName,
            "expired" => Texts.UntrustedExpired,
            "revoked" => Texts.UntrustedRevoked,
            _ => Texts.UntrustedOther
        };
        // Anybody can write anything into a certificate, so it is only ever said to be its own words.
        var says = result switch
        {
            { Subject: { Length: > 0 } subject, Issuer: { Length: > 0 } issuer } => string.Format(Texts.CertificateIssuedBy, subject, issuer),
            { Subject: { Length: > 0 } subject } => string.Format(Texts.CertificateFor, subject),
            _ => null
        };
        var offer = result is { Pin: { } pin, Problem: not "revoked" } ? new TrustOffer(profile.Target, pin) : null;
        return new(FailureKind.NotTrusted, result.IsSent, reason, Word: says, Trust: offer, Pin: result.Pin, IsKeyChange: isChange);
    }

    /// `failure.kind` in docs/CLI-JSON.md.
    /// <param name="why">`SignInResult.Why`, if it came to that.</param>
    public static string KindOf(Failure failure, string? why) => failure.Kind switch
    {
        FailureKind.SignInRejected => "auth_rejected",
        FailureKind.NotTrusted or FailureKind.GroupNeeded or FailureKind.CodeWanted or FailureKind.ClientCertificate or FailureKind.WrongServerName => "configuration",
        FailureKind.SingleSignOn => "sso_required",
        FailureKind.HostScan => "host_scan_required",
        FailureKind.CodeTooLate => "timeout",
        FailureKind.Unreachable => why is "host_not_found" or "timeout" ? why : "unreachable",
        _ => "failed"
    };
}
