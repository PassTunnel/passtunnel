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

    /// So often the program may take so long to start that the code is no good any more.
    private const int MaxStarts = 3;

    /// So many codes go out in one sign-in because the server asks for them. If it still asks, it may be refusing them, and the user says whether another one goes.
    private const int MaxByItself = 2;

    /// The program for the sign-in waits 10 s for what it is told (docs/WINDOWS_CONNECT_PROGRAM.md, "Input"), and the service is asked in that time.
    private static readonly TimeSpan LookLimit = TimeSpan.FromSeconds(8);

    /// The program waits so long for a code (docs/WINDOWS_CONNECT_PROGRAM.md, "Limits of a sign-in"). The last look is in that time too.
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(300);

    /// This version has one of them at a time. The service would only say so after the sign-in.
    /// <returns>Why this one is over. Not for another one that only looks: that may give up, and ends this one itself if it does not. But one that nobody asked
    /// for, and that has sent nothing, is put off meanwhile (`IsPostponed`).</returns>
    private Failure? BesideAnyConnect(Attempt attempt, IReadOnlyCollection<(ProfileState Other, string? Held)>? ending = null)
    {
        var others = attempts.FindAll(other => other != attempt && other.Profile.IsAnyConnect && ending?.Any(one => one.Other == other.Profile) != true);
        if (others.Find(other => !other.IsLooking) is { } rival) return Failures.OneAnyConnect(rival.Profile.Name);
        attempt.IsPostponed = others.Count > 0 && attempt is { IsAutomatic: true, IsSent: false };
        return null;
    }

    /// Why nothing may go to the server, from what the service says now: no service, a connection already (the first value), or one that is in the way. It would
    /// only say so after the sign-in. Both null: nothing speaks against it.
    /// <param name="ending">Those that end for this one. They are not in the way, unless there is another connection of the same profile by now.</param>
    private async Task<(Reply? There, Failure? Reason)> LookAhead(Attempt attempt, StoredProfile stored, IReadOnlyCollection<(ProfileState Other, string? Held)> ending)
    {
        var asking = Status();
        await Task.WhenAny(asking, attempt.Stopped, Task.Delay(LookLimit, time));
        if (attempt.IsStopped) throw new OperationCanceledException();
        if (!asking.IsCompleted) return (null, Failures.Explain(new ServiceFailure(null, mayHaveSent: false), sent: false));
        var answer = await asking;
        if (answer.Reply is not { } reply) return (null, Failures.Explain(answer.Failure!, sent: false));
        // What this shows can be older than the answer, and the user is asked about what it shows.
        foreach (var (other, held) in ending)
            if (TunnelStatus.SessionOf(other.Id, reply) is { Code: "connected" } now && now.SessionId != held && Find(other) is { Up: not null, IsStopped: false } known && See(known, now)) ShowUp(known, now);
        if (TunnelStatus.SessionOf(stored.Id, reply) is { } there) return (there, null);
        if (BesideAnyConnect(attempt, ending) is { } rival) return (null, rival);
        return (null, (attempt.IsAutomatic ? Meanwhile(attempt.Profile, reply) : null) ?? conflict(attempt.Profile, reply, ending));
    }

    /// From the sign-in to the end of the connection. Everything that waits comes before, so that nothing is spent for a connection that cannot be: the code
    /// that goes with the password, the start of the program, and then the service's word (`LookAhead`). After that nothing waits until the password is
    /// written, and it is the same for each code that the server asks for.
    private async Task<Failure?> MakeAnyConnect(Attempt attempt, StoredProfile stored)
    {
        attempt.IsLooking = false;
        for (var count = 1; ; count++)
        {
            // Not with the program running: it does not wait for so long.
            if (WaitsBefore(attempt, stored)) await FreshCode(attempt, stored);
            if (attempt.IsStopped) throw new OperationCanceledException();
            attempt.Profile.Log(time.GetLocalNow(), string.Format(Texts.ActivityConnecting, stored.Server, stored.Transport));
            var (answer, there, failure) = await SignInAnyConnect(attempt, stored);
            if (attempt.IsLate && !attempt.IsAutomatic && count < MaxStarts)
            {
                // It goes on with the next code, so nothing has failed yet.
                Note(attempt.Profile, null);
                continue;
            }
            attempt.Forget();
            return answer != null ? await GoOn(attempt, stored, answer) : there != null ? await Follow(attempt, there) : failure;
        }
    }

    /// The app makes the code, and it goes in one field with the password.
    private static bool SendsCodeAtOnce(StoredProfile stored) => stored is { AnswersWithCode: false, AsksCode: false, CodeSecret: not null };

    /// Whether the wait for a code belongs before the start of the program: also when the server asks for it, but the next one comes too late for that.
    private bool WaitsBefore(Attempt attempt, StoredProfile stored) =>
        SendsCodeAtOnce(stored) || stored.AnswersWithCode && CodeNow(attempt, stored) is { IsUsed: true, Left: var left } && left > (AnswerLimit - LookLimit).TotalSeconds;

    /// As `SignIn`, but with the server itself. One of these comes out: what the service made of the session, a connection that is there already, or why it did
    /// not come to that.
    private async Task<(Answer?, Reply? There, Failure?)> SignInAnyConnect(Attempt attempt, StoredProfile stored)
    {
        var profile = attempt.Profile;
        attempt.IsLate = false;
        // What an earlier one left says nothing of this one, also if there is no password to begin with.
        Note(profile, null);
        using var talk = new AnyConnectTalk(this, attempt, stored, used, library, time, events)
        {
            Password = stored.AsksPassword ? SecretBytes.Copy(attempt.Password ?? throw new InvalidOperationException("no password was asked for"))
                : store.Password(stored) ?? throw new CryptographicException()
        };
        SignInResult result;
        try
        {
            profile.Connection = new Connection.Connecting();
            Note(profile, SignInRecord.New(profile.Id, time.GetUtcNow()));
            result = talk.WithoutEcho(await new SignInProgram(programs, time, talk, attempt.Stopped).Run(stored.Target));
            attempt.IsSent = result.IsSent;
            if (stored.AnswersWithCode ? !result.CodeSent : !result.PasswordSent) talk.TakeBack();
            if (result is { Session: null, Error: CryptographicException }) throw new CryptographicException();
        }
        catch
        {
            // Nobody signs in any more, and `Run` says why.
            Note(profile, null);
            throw;
        }
        if (attempt.IsStopped || result.Session == null)
        {
            SecretBytes.Wipe(result.Session?.Cookie);
            // There is nothing to say of one that the user gave up, that is only put off, or that there is a connection for.
            if (attempt.IsStopped || attempt.IsPostponed || talk.There != null) Note(profile, null);
            if (attempt.IsStopped) throw new OperationCanceledException();
            if (attempt.IsPostponed || talk.There != null) return (null, talk.There, null);
            var failure = attempt.IsLate ? new Failure(FailureKind.Other, Reason: Texts.ReasonSlowStart + ".", IsTemporary: true)
                // The app has ended it. If the program has something else to say, that came first.
                : talk.Reason is { } reason && result.Why is "requested" or SignInProgram.Broken ? reason with { SignInSent = result.IsSent, IsTemporary = reason.IsTemporary && !result.IsSent }
                : result.Error is { } e ? new Failure(FailureKind.Other, result.IsSent, string.Format(Texts.ReasonInternal, e.GetType().Name) + ".")
                : SignInFailures.Explain(result, stored, attempt.SecondsLeft);
            Note(profile, SignInRecord.New(profile.Id, time.GetUtcNow()) with { Failure = SignInFailures.KindOf(failure, result.Why), Sent = failure.SignInSent, ServerCert = failure.Pin });
            return (null, null, failure);
        }
        profile.Log(time.GetLocalNow(), Texts.ActivitySignedIn, Tone.Good);
        try
        {
            var answer = await HandOver(attempt, result.Session with { Udp = stored.TlsOnly ? false : null });
            return (answer.Reply is { } reply ? answer with { Reply = WithoutSaved(reply, profile) } : answer, null, null);
        }
        finally
        {
            SecretBytes.Wipe(result.Session.Cookie);
            // From here on the service has it all.
            Note(profile, null);
        }
    }

    /// What one sign-in tells the server, and what it has told it.
    private sealed class AnyConnectTalk(
        Connector of, Attempt attempt, StoredProfile stored, UsedCodes used, Library library, TimeProvider time, IConnectorEvents events) : ISignInAnswers, IDisposable
    {
        private readonly ProfileState profile = attempt.Profile;
        private readonly List<Fresh> codes = [];
        private readonly List<string> texts = [];
        private readonly List<ServerWords> words = [];
        private byte[]? secret;

        /// Wiped at the end.
        public required byte[] Password { get; init; }

        /// The question that was looked at last, and what the user typed for it.
        private SignInQuestion? asked;
        private string? typed;
        private int byItself;

        /// Why the app has ended the sign-in, if it was not the user. Or there is a connection of this profile already.
        public Failure? Reason { get; private set; }
        public Reply? There { get; private set; }

        public async Task<bool> Prepare(SignInQuestion? question, CancellationToken gone)
        {
            // `Take` has said why.
            if (Reason != null || attempt.IsLate || attempt.IsPostponed) return false;
            if (question != null && !await HasCode(question, gone)) return false;
            // The last thing that waits. Another connection can have come since the last look, also while the user typed or the program started.
            (There, Reason) = await of.LookAhead(attempt, stored, []);
            return There == null && Reason == null && !attempt.IsPostponed;
        }

        /// Waits until there is a code for this question, or the user has typed one.
        private async Task<bool> HasCode(SignInQuestion question, CancellationToken gone)
        {
            if (question != asked)
            {
                asked = question;
                var isClear = question.IsClear && (stored.AsksCode || byItself < MaxByItself);
                var said = question.Words is { } all && !Echo.Repeats(Password, texts, secret, all) ? all : null;
                // Also when it asks once more than for the code that went with the password. Without the user nobody can say what an unclear one is about.
                if (!stored.AnswersWithCode || !stored.AsksCode && stored.CodeSecret == null || !isClear && attempt.IsAutomatic)
                {
                    Reason = new Failure(FailureKind.CodeWanted, IsUnclear: !isClear, ServerSays: isClear ? null : Failures.WithoutStop(said));
                    return false;
                }
                profile.Log(time.GetLocalNow(), isClear ? Texts.ActivityAsked : Texts.ActivityAskedUnclear);
                if (stored.AsksCode || !isClear)
                {
                    typed = await events.AskCode(profile, new(stored.Target, said, isClear, MakesCode: !stored.AsksCode), gone);
                    gone.ThrowIfCancellationRequested();
                    if (typed == null)
                    {
                        // The user gave up, which is a disconnect like any other.
                        _ = of.Stop(profile);
                        return false;
                    }
                }
                else byItself++;
            }
            if (!stored.AsksCode) await of.FreshCode(attempt, stored, gone);
            return true;
        }

        public byte[]? Take(SignInQuestion? question)
        {
            if (attempt.MayBegin?.Invoke() == false)
            {
                // With the password out there is no other try, unless the program says that it was not sent.
                if (question == null) attempt.IsPostponed = true;
                else Reason = new Failure(FailureKind.Other, Reason: Texts.ReasonNetworkMeanwhile + ".", IsTemporary: true);
                return null;
            }
            Fresh? fresh = null;
            if (question == null ? SendsCodeAtOnce(stored) : !stored.AsksCode)
            {
                if ((fresh = Reserve()) == null)
                {
                    // For a question the next one is waited for. The program does not wait for the password, so that costs another start, and no code.
                    attempt.IsLate = question == null && Reason == null;
                    return null;
                }
            }
            var code = question != null && stored.AsksCode ? typed : question == null && stored is { AsksCode: true, AnswersWithCode: false } ? attempt.Code ?? throw new InvalidOperationException("no code was asked for")
                : fresh?.Code.Current;
            if (code != null) texts.Add(code);
            if (question == null) secret = library.Compose(Password, code, stored.Delivery, stored.Template, "anyconnect");
            else profile.Connection = new Connection.Connecting();
            var now = time.GetLocalNow();
            if (question == null || fresh != null) (attempt.SentAt, attempt.SecondsLeft) = (now, fresh == null ? null : (int)Math.Ceiling(fresh.Code.SecondsLeft(now)));
            // In doubt it was sent: whatever goes wrong from here on, only the program's word changes that.
            attempt.IsSent = true;
            profile.Log(now, question == null ? stored.AnswersWithCode ? string.Format(Texts.ActivitySending, stored.UserName, "••••••••") : Sending(stored, fresh?.Code.Current, attempt.SecondsLeft)
                : fresh == null ? Texts.ActivityTypedCode : string.Format(Texts.ActivityCode, CodeState.Half(fresh.Code.Current), attempt.SecondsLeft));
            return question == null ? SecretBytes.Copy(secret!) : SecretBytes.From(code!);
        }

        /// The code of this moment, written down as used. Null: there is none that is good now, and none was used up.
        private Fresh? Reserve()
        {
            if (of.CodeNow(attempt, stored) is not { IsUsed: false, IsEnding: false, Code: var fresh }) return null;
            try { used.Add(fresh.Secret, fresh.Code); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Reason = new Failure(FailureKind.Other, Reason: Texts.ReasonCannotRemember);
                return null;
            }
            // The disk can have taken its time.
            if (fresh.Code.SecondsLeft(time.GetUtcNow()) is > 0 and var left && !of.IsEnding(attempt, stored, left))
            {
                codes.Add(fresh);
                return fresh;
            }
            of.TakeBack(fresh);
            return null;
        }

        public void Lost()
        {
            if (stored.AsksCode) return;
            of.TakeBack(codes[^1]);
            codes.RemoveAt(codes.Count - 1);
        }

        /// The program says that none of them has gone out.
        public void TakeBack() => codes.ForEach(of.TakeBack);

        /// What the server says can repeat what it was sent.
        public SignInResult WithoutEcho(SignInResult result) =>
            Echo.Repeats(Password, texts, secret, [result.Message, result.Field, result.Subject, result.Issuer, .. result.Groups])
                ? result with { Message = null, Field = "•••", Subject = null, Issuer = null, Groups = [] } : result;

        public void Hear(ServerWords said)
        {
            if (Echo.Repeats(Password, texts, secret, said.Text)) return;
            words.Add(said);
            profile.ServerWords = [.. words];
        }

        public void Dispose()
        {
            SecretBytes.Wipe(Password);
            SecretBytes.Wipe(secret);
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
