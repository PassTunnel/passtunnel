using System.Security.Cryptography;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// Cisco AnyConnect. The app signs in with a program of its own, which has no more rights than the user, and gives the service the session that comes of it.
/// So there are two things that can go to the server: the sign-in, which `Attempt.IsSent` and the used codes are about, and the session, which the service
/// can be given again as long as it did not send it.
public sealed partial class Connector
{
    /// The service is only busy for a moment. The session stays good meanwhile, and another sign-in would cost another code.
    private const int MaxHandOvers = 5;
    private static readonly TimeSpan BetweenHandOvers = TimeSpan.FromSeconds(2);

    /// This version has one of them at a time. The service would only say so after the sign-in.
    private ProfileState? OtherAnyConnect(Attempt attempt) => attempts.Find(other => other != attempt && other.Profile.IsAnyConnect)?.Profile;

    /// Whether there is no point in a sign-in: no service, a connection already, or one that is in the way. Then the second value is how it ended.
    private async Task<(bool, Failure?)> LookBefore(Attempt attempt, StoredProfile stored)
    {
        if (OtherAnyConnect(attempt) is { } other) return (true, Failures.OneAnyConnect(other.Name));
        var asking = Status();
        await Task.WhenAny(asking, attempt.Stopped);
        if (attempt.IsStopped) throw new OperationCanceledException();
        var answer = await asking;
        if (answer.Reply is not { } reply) return (true, Failures.Explain(answer.Failure!, sent: false));
        if (TunnelStatus.SessionOf(stored.Id, reply) is { } there) return (true, await Follow(attempt, there));
        var reason = conflict(attempt.Profile, reply);
        return (reason != null, reason);
    }

    /// As `SignIn`, but with the server itself.
    private async Task<(Answer?, Failure?)> SignInAnyConnect(Attempt attempt, StoredProfile stored, Fresh? ready)
    {
        var profile = attempt.Profile;
        // In one field with the password it is needed at once.
        var first = stored.AnswersWithCode || stored.AsksCode ? null : attempt.IsAutomatic ? ready : await FreshCode(attempt, stored);
        while (!attempt.IsAutomatic && first != null && used.IsUsed(first.Secret, first.Code)) first = await FreshCode(attempt, stored);
        if (attempt.IsStopped) throw new OperationCanceledException();
        byte[]? password = null, secret = null;
        var codes = new List<Fresh>();
        var texts = new List<string>();
        var words = new List<ServerWords>();
        var isCodeWanted = false;
        SignInResult result;
        try
        {
            password = stored.AsksPassword ? SecretBytes.Copy(attempt.Password ?? throw new InvalidOperationException("no password was asked for"))
                : store.Password(stored) ?? throw new CryptographicException();
            var together = stored.AnswersWithCode ? null : stored.AsksCode ? attempt.Code ?? throw new InvalidOperationException("no code was asked for") : first?.Code.Current;
            if (together != null) texts.Add(together);
            secret = library.Compose(password, together, stored.Delivery, stored.Template, "anyconnect");
            if (first != null && !Use(first)) return (null, new Failure(FailureKind.Other, Reason: Texts.ReasonCannotRemember));
            attempt.SentAt = time.GetLocalNow();
            attempt.SecondsLeft = first == null ? null : (int)Math.Ceiling(first.Code.SecondsLeft(attempt.SentAt));
            // In doubt it was sent: whatever goes wrong from here on, only the program's word changes that.
            attempt.IsSent = true;
            profile.Connection = new Connection.Connecting();
            profile.Log(attempt.SentAt, stored.AnswersWithCode ? string.Format(Texts.ActivitySending, stored.UserName, "••••••••") : Sending(stored, first?.Code.Current, attempt.SecondsLeft));
            Note(profile, SignInRecord.New(profile.Id, time.GetUtcNow()));

            var program = new SignInProgram(programs, time, Answer, Hear, attempt.Stopped);
            result = await program.Run(new(stored.Host, stored.Port, stored.UserGroup, stored.Group, stored.UserName, secret, stored.Pin.Length == 0 ? null : stored.Pin));
            // What the server says can repeat what it was sent.
            if (Echo.Repeats(password, texts, secret, [result.Message, result.Field, result.Subject, result.Issuer, .. result.Groups]))
                result = result with { Message = null, Field = "•••", Subject = null, Issuer = null, Groups = [] };
        }
        finally
        {
            SecretBytes.Wipe(password);
            SecretBytes.Wipe(secret);
            attempt.Forget();
        }

        attempt.IsSent = result.PasswordSent;
        if (stored.AnswersWithCode ? !result.CodeSent : !result.PasswordSent) codes.ForEach(TakeBack);
        if (attempt.IsStopped || result.Session == null)
        {
            SecretBytes.Wipe(result.Session?.Cookie);
            if (attempt.IsStopped)
            {
                Note(profile, null);
                throw new OperationCanceledException();
            }
            if (result.Error is CryptographicException) throw new CryptographicException();
            var failure = isCodeWanted && result.Why is "requested" or null ? new Failure(FailureKind.CodeWanted, result.PasswordSent)
                : result.Error is IOException ? new Failure(FailureKind.Other, result.PasswordSent, Texts.ReasonCannotRemember)
                : result.Error is { } e ? new Failure(FailureKind.Other, result.PasswordSent, string.Format(Texts.ReasonInternal, e.GetType().Name) + ".")
                : SignInFailures.Explain(result, stored, attempt.SecondsLeft);
            Note(profile, SignInRecord.New(profile.Id, time.GetUtcNow()) with { Failure = SignInFailures.KindOf(failure, result.Why), Sent = failure.SignInSent, ServerCert = failure.Pin });
            return (null, failure);
        }
        profile.Log(time.GetLocalNow(), Texts.ActivitySignedIn, Tone.Good);
        try
        {
            var answer = await HandOver(attempt, result.Session with { Udp = stored.TlsOnly ? false : null });
            return (answer.Reply is { } reply ? answer with { Reply = WithoutSaved(reply, profile) } : answer, null);
        }
        finally
        {
            SecretBytes.Wipe(result.Session.Cookie);
            // From here on the service has it all.
            Note(profile, null);
        }

        bool Use(Fresh code)
        {
            try { used.Add(code.Secret, code.Code); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return false; }
            codes.Add(code);
            return true;
        }

        void Hear(ServerWords said)
        {
            if (Echo.Repeats(password, texts, secret, said.Text)) return;
            words.Add(said);
            profile.ServerWords = [.. words];
        }

        async Task<byte[]?> Answer(string? question, CancellationToken gone)
        {
            if (question != null && Echo.Repeats(password, texts, secret, question)) question = null;
            // Also when it asks once more than for the code that went with the password.
            if (!stored.AnswersWithCode || !stored.AsksCode && stored.CodeSecret == null)
            {
                isCodeWanted = true;
                return null;
            }
            profile.Log(time.GetLocalNow(), Texts.ActivityAsked);
            if (stored.AsksCode)
            {
                if (await events.AskCode(profile, question, gone) is { } typed)
                {
                    if (gone.IsCancellationRequested) return null;
                    texts.Add(typed);
                    profile.Log(time.GetLocalNow(), Texts.ActivityTypedCode);
                    return SecretBytes.From(typed);
                }
                // The user gave up, which is a disconnect like any other.
                if (!gone.IsCancellationRequested) _ = Stop(profile);
                return null;
            }
            var fresh = await FreshCode(attempt, stored, gone);
            while (fresh != null && used.IsUsed(fresh.Secret, fresh.Code)) fresh = await FreshCode(attempt, stored, gone);
            if (fresh == null || attempt.IsStopped || gone.IsCancellationRequested) return null;
            if (!Use(fresh)) throw new IOException();
            texts.Add(fresh.Code.Current);
            attempt.SentAt = time.GetLocalNow();
            attempt.SecondsLeft = (int)Math.Ceiling(fresh.Code.SecondsLeft(attempt.SentAt));
            profile.Connection = new Connection.Connecting();
            profile.Log(attempt.SentAt, string.Format(Texts.ActivityCode, CodeState.Half(fresh.Code.Current), attempt.SecondsLeft));
            return SecretBytes.From(fresh.Code.Current);
        }
    }

    private void TakeBack(Fresh code)
    {
        try { used.Remove(code.Secret, code.Code); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { /* Then it counts as sent. */ }
    }

    /// Gives the service the session, more than once while it says that it did not use it and could a moment later.
    private async Task<Answer> HandOver(Attempt attempt, AnyConnectSession session)
    {
        for (var count = 1; ; count++)
        {
            own.Add(attempt.Session);
            Save(attempt);
            // Whoever sends it wipes it.
            var request = new Request("connect", ProfileId: attempt.Profile.Id, SessionId: attempt.Session, AnyConnect: session with { Cookie = SecretBytes.Copy(session.Cookie) });
            Answer answer;
            try { answer = await Send(attempt, request); }
            finally { request.Wipe(); }
            if (count == MaxHandOvers || attempt.IsStopped || !CanTryAgain(answer)) return answer;
            await Task.WhenAny(attempt.Stopped, Task.Delay(BetweenHandOvers, time));
            if (attempt.IsStopped) return answer;
            // The service never takes the same name twice.
            attempt.Session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        }
    }

    private static bool CanTryAgain(Answer answer) => answer switch
    {
        { Reply: { SignInSent: false } reply } => reply.Code is "busy" or "updating" or "adapter_in_use" || reply is { Code: "connect_failed", Reason: Reasons.NoConnection },
        // It was not reached at all.
        { Failure: { MayHaveSent: false, State: ServiceState.NotRunning or null, Code: null } } => true,
        _ => false
    };

    /// The service still has the tunnel, and the server does not answer. Or it does again.
    private void ShowBreak(Attempt attempt, bool isBroken)
    {
        if (attempt.Up is not { } up || up.IsBroken == isBroken) return;
        attempt.Up = up with { IsBroken = isBroken };
        attempt.Profile.Connection = attempt.Up;
        attempt.Profile.Log(time.GetLocalNow(), isBroken ? Texts.ActivityBroken : Texts.ActivityBack, isBroken ? Tone.Waiting : Tone.Good);
    }

    /// What the server says at the end can repeat the password of the profile. One that was typed is not known any more, so then nothing of it is shown.
    private Reply WithoutSaved(Reply end, ProfileState profile)
    {
        if (end.Server?.Message is not { } message) return end;
        byte[]? password = null;
        try
        {
            if (store.Find(profile.Id) is { AsksPassword: false } stored && (password = store.Password(stored)) != null && !Echo.Repeats(password, [], null, message)) return end;
        }
        catch (CryptographicException) { /* Then nobody can tell. */ }
        finally { SecretBytes.Wipe(password); }
        return end with { Server = end.Server with { Message = null } };
    }

    private void Note(ProfileState profile, SignInRecord? record) => SignInRecord.Put(files, profile.Id, record);
}
