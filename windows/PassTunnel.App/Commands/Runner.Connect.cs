using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// `connect`, `disconnect` and `toggle`. This process does it, whether the app is open or not (docs/WINDOWS_APP.md, "Command line"): the service takes one
/// connection for each profile, and both processes share what they have to know of each other through their files. An open app is told what happens.
internal sealed partial class Runner
{
    /// What is there now.
    private async Task<Reply> Ask()
    {
        try { return await TunnelStatus.Read(from.Service, from.Time).WaitAsync(from.Cancel); }
        catch (Exception e) when (!from.Cancel.IsCancellationRequested) { throw CommandLine.Explain(e); }
    }

    private static void RefuseAccount(StoredProfile profile)
    {
        if (profile.IsAccount) throw new CommandProblem("invalid_argument", $"Profile “{profile.Id}” has no VPN to connect.");
    }

    // MARK: connect

    private async Task<int> Connect()
    {
        var profile = Find(asked.Id);
        RefuseAccount(profile);
        var reply = await Ask();
        if (TunnelStatus.SessionOf(profile.Id, reply) is { Code: "connected" })
        {
            if (asked.Json) WriteJson(StatusOf(profile, TunnelStatus.For(profile, reply)));
            else WriteLine($"{NameOf(profile)} is already connected.");
            return 0;
        }
        return await Connect(profile, reply);
    }

    /// <param name="reply">What the service has, and it is no connection of this profile that is up.</param>
    private async Task<int> Connect(StoredProfile profile, Reply reply)
    {
        var networks = new Networks(from.Files);
        var comparison = new Comparison(store, from.Library.Value, networks, knowsLast: !asked.Force);
        var connecting = new Connecting(profile, from, store, networks, reply => comparison.Conflict(profile.Id, reply), log, Say, OpenOnce);
        IReadOnlyList<(Reply Other, TunnelOverlap Overlap)> overlaps = [];
        Task? limit = null;
        began = from.Time.GetUtcNow();
        if (TunnelStatus.SessionOf(profile.Id, reply) is { } there)
        {
            Say(Connecting.Elsewhere(NameOf(profile)));
            limit = Limit();
            connecting.Follow(there);
        }
        else
        {
            // Before anything is asked for.
            if (profile.IsUserNameMissing) throw new CommandProblem("credentials_missing", $"No user name is saved for “{profile.Id}”. Set it with: passtunnel set {profile.Id} username=alice");
            if (comparison.Conflict(profile.Id, reply) is { } conflict) throw await Explain(profile, conflict, networks, reply);
            overlaps = [.. comparison.With(profile.Id, reply).Where(other => HasAny(other.Overlap))];
            foreach (var (other, overlap) in overlaps) Warn(NameOf(profile), NameOf(other), overlap);
            if (profile.IsProtected) RefuseQuestion();
            var (password, code) = await AskForNeeds(profile);
            Say($"Connecting {NameOf(profile)}…");
            limit = Limit();
            connecting.Begin(password, code, limit);
        }

        var stopped = Stopped;
        await Task.WhenAny(connecting.Over, stopped, limit ?? stopped);
        if (!connecting.Over.IsCompleted) await GiveUp(profile, connecting);
        if (await connecting.Over is { } failure) throw connecting.Problem ?? await Explain(profile, failure, networks);

        var up = connecting.Up!;
        // A server can put anything into what it sends, and whoever only followed the connect of somebody else has it as it came.
        // Of a protected profile, this one does not know the password either, and could not see it in there.
        var isUnknown = profile.IsProtected && opened == null && connecting.NotSet.Count > 0;
        const string unknown = "Windows did not set all that the server has sent. PassTunnel shows what.";
        string[] notSet = isUnknown ? [unknown] : [];
        if (!isUnknown && connecting.NotSet.Count > 0)
        {
            var redactor = RedactorOf(profile);
            notSet = [.. connecting.NotSet.Select(line => redactor.Redact(line)).OfType<string>()];
        }
        if (asked.Json)
        {
            var status = StatusOf(profile, new("connected", up.Since, up.Address == Texts.NotReported ? null : up.Address, up.ConnectMilliseconds, TunnelStatus.EndOf(profile.Id, reply)));
            if (overlaps.Count > 0) status["warnings"] = JsonSerializer.SerializeToNode(overlaps.Select(other => Report(profile, other.Other, other.Overlap)), CommandLine.Json);
            if (notSet.Length > 0) status["not_set"] = JsonSerializer.SerializeToNode(notSet.Select(Shown), CommandLine.Json);
            WriteJson(status);
        }
        else WriteLine($"Connected: {NameOf(profile)} ({up.Address})");
        // Of the server, so in quotation marks.
        foreach (var line in notSet) Say(isUnknown ? $"Warning: {line}" : $"Warning: Windows did not set {Plain.Quote(line)}.");

        if (from.App.IsRunning) await from.App.Tell(new());
        else if (!asked.NoApp && from.App.Open() is { } reason) Say(reason);
        return 0;

        Task? Limit() => asked.Timeout is { } seconds ? Task.Delay(TimeSpan.FromSeconds(seconds), from.Time) : null;
    }

    /// Ctrl-C.
    private Task Stopped
    {
        get
        {
            var stopped = new TaskCompletionSource();
            from.Cancel.Register(() => stopped.TrySetResult());
            return stopped.Task;
        }
    }

    /// The time is over, or the user does not want it any more. What the app or another terminal has begun goes on.
    private async Task GiveUp(StoredProfile profile, Connecting connecting)
    {
        var (isCancelled, isOwn) = (from.Cancel.IsCancellationRequested, connecting.IsOwn);
        var stopping = connecting.Stop();
        if (isCancelled && isOwn) Say("Cancelling…");
        var isOver = await stopping;
        const string mayBeUp = "The PassTunnel service did not confirm the end. “passtunnel status” shows whether it is connected.";
        var signIn = !profile.SignsIn || connecting.MayHaveSent is not { } mayHave ? null
            : !mayHave ? "Your sign-in was not sent." : connecting.HasSent ? "Your sign-in had already been sent." : "Your sign-in may have been sent.";
        if (!isCancelled)
            throw new CommandProblem("timeout", $"{NameOf(profile)} did not connect within {asked.Timeout} seconds." + (signIn == null ? "" : $" {signIn}")) { Detail = isOver ? null : mayBeUp };
        if (!isOver) Say(mayBeUp);
        throw new Interrupted(signIn);
    }

    /// Ctrl-C while it connects.
    /// <param name="signIn">What became of the sign-in.</param>
    private sealed class Interrupted(string? signIn) : OperationCanceledException
    {
        public string? SignIn => signIn;
    }

    /// What the profile does not keep. It is only used for this connect, and written nowhere.
    private async Task<(string?, string?)> AskForNeeds(StoredProfile profile)
    {
        if (!profile.AsksPassword && !profile.AsksCode) return default;
        if (asked.NoInput || !from.Terminal.CanAsk)
        {
            var needs = string.Join(", ", new[] { profile.AsksPassword ? "password" : null, profile.AsksCode ? "one-time code" : null }.OfType<string>());
            throw new CommandProblem("input_required", $"This profile asks for: {needs}. Run the command in a terminal.");
        }
        var password = profile.AsksPassword ? await Ask("Password: ", "A password is required to connect.") : null;
        // Without the space that many apps show in the middle of it.
        var code = profile.AsksCode ? await Ask("One-time code: ", "A one-time code is required to connect.", typed => string.Concat(typed.Where(letter => !char.IsWhiteSpace(letter)))) : null;
        return (password, code);
    }

    private async Task<string> Ask(string question, string missing, Func<string, string>? clean = null)
    {
        var typed = await Typed(question);
        return (clean?.Invoke(typed) ?? typed) is { Length: > 0 } answer ? answer : throw new CommandProblem("credentials_missing", missing);
    }

    private async Task<string> Typed(string question, bool isShown = false)
    {
        var (asking, stopped) = (from.Terminal.Ask(question, isShown), Stopped);
        await Task.WhenAny(asking, stopped);
        from.Cancel.ThrowIfCancellationRequested();
        return await asking ?? "";
    }

    // MARK: overlaps

    private static bool HasAny(TunnelOverlap overlap) =>
        overlap.Routes.Length > 0 || overlap.Domains.Length > 0 || overlap.EveryName || overlap.TakesAllTraffic || overlap.OtherTakesAllTraffic;

    private string NameOf(Reply other) => other.ProfileId is not { } id ? "another connection" : store.Find(id) is { } profile ? NameOf(profile) : Shown(id);

    private void Warn(string name, string other, TunnelOverlap overlap)
    {
        Say($"Warning: {name} overlaps with {other}.");
        if (overlap is { TakesAllTraffic: true, OtherTakesAllTraffic: true }) Say("  Both send all traffic through their tunnel.");
        else if (overlap.TakesAllTraffic || overlap.OtherTakesAllTraffic) Say($"  {(overlap.TakesAllTraffic ? name : other)} sends all traffic through its tunnel.");
        if (overlap.Routes.Length > 0) Say($"  Both send these networks through their tunnel: {List(overlap.Routes)}");
        if (overlap.Domains.Length > 0) Say($"  Both look up these names through their tunnel: {List(overlap.Domains)}");
        if (overlap.EveryName) Say("  Both look up all other names through their tunnel.");
        Say("  That traffic can only go through one of the two tunnels.");

        static string List(string[] all)
        {
            const int most = 5;
            var shown = string.Join(", ", all.Take(most).Select(Shown));
            return all.Length > most ? $"{shown} +{all.Length - most} more" : shown;
        }
    }

    /// `ConnectWarning`
    private object Report(StoredProfile profile, Reply other, TunnelOverlap overlap) => new
    {
        all_names = overlap.EveryName ? true : (bool?)null,
        all_traffic = new[] { overlap.TakesAllTraffic ? profile.Id : null, overlap.OtherTakesAllTraffic ? other.ProfileId : null }.OfType<string>(),
        domains = overlap.Domains, kind = "overlap", name = NameOf(other), routes = overlap.Routes, with = other.ProfileId
    };

    // MARK: failures

    /// In our words alone. Those of the server, of OpenVPN and of the service stand apart from them, and in quotation marks.
    /// <param name="before">For a connect that has not begun: what is connected.</param>
    private async Task<CommandProblem> Explain(StoredProfile profile, Failure failure, Networks networks, Reply? before = null)
    {
        if (failure.Refused is { } why) return NotConfirmed(profile, why, failure.Word, "Your sign-in was not sent.");
        var isCancelled = before == null && failure is { Kind: FailureKind.Other or FailureKind.Dropped } && await WasEnded(profile);
        var kind = isCancelled ? "cancelled" : Failures.KindOf(failure);
        var seeLog = $"“passtunnel log {profile.Id}” shows what happened.";
        var notSent = failure.SignInSent ? "" : " Your sign-in was not sent.";
        // The line of the profile that the service does not take.
        var reason = Redact(profile, failure.Line is { } line ? $"{line.Label}: {line.Text}" + (failure.Reason == null ? "" : $" ({failure.Reason})") : failure.Reason);
        var (code, message, hint) = (failure.Kind, kind) switch
        {
            (_, "cancelled") => ("connect_failed", "The connection attempt was cancelled.", null),
            (FailureKind.SignInRejected, _) => ("credentials_rejected", "The server rejected the sign-in. Check the user name, password and one-time code.", null),
            (_, "unreachable") => ("server_unreachable", $"The server {Shown(profile.Server)} could not be reached. Your sign-in was not sent.", null),
            (_, "timeout") => ("timeout", $"The VPN did not connect within {PipeClient.ConnectSeconds} seconds.", seeLog),
            (FailureKind.Unreachable, _) => ("connect_failed", "The server stopped answering after the sign-in was sent.", seeLog),
            (FailureKind.SignInExpired, _) => ("connect_failed", "The server asked for another sign-in. A code is never sent twice, so the connection ended.", null),
            (FailureKind.ServiceNotRunning, _) => ("helper_unavailable", "The PassTunnel service has stopped or does not answer." + notSent, null),
            (FailureKind.NoAccess, _) => (CommandLine.Explain(new ServiceFailure(ServiceState.NoAccess, false)) is var refused ? refused.Code : "", refused.Message, null),
            (FailureKind.InUse, _) => ("connect_failed", "Another Windows user of this PC is connected with PassTunnel, and only one user can be at a time." + notSent, null),
            // The name of the other profile is in it, and otherwise only our words.
            (FailureKind.Conflict, _) => ("other_vpn_active", Plain.Reason(failure.Reason) + notSent, HintFor(profile, before, networks)),
            (FailureKind.ProfileRefused, _) => ("config_invalid", "The PassTunnel service does not allow a line of this profile." + notSent, null),
            (FailureKind.Unreadable, _) => (Unreadable(profile).Code, Unreadable(profile).Message, null),
            _ => ("connect_failed", "The VPN connection could not be established." + notSent, seeLog)
        };
        var isOurs = failure.Kind is FailureKind.Conflict || isCancelled;
        var isAnswer = failure.Kind == FailureKind.SignInRejected;
        if (isAnswer) reason = Plain.Line(reason);
        return new(code, message)
        {
            Detail = isOurs || Plain.Quote(reason) is not { } quoted ? null : (isAnswer ? "The server answered: " : "Reason: ") + quoted, Hint = hint,
            // Of one that has not begun there is nothing to say.
            Failure = before != null ? null : new
            {
                at = Plain.Utc(from.Time.GetUtcNow()), code_seconds_left = failure.SecondsLeft, code_sent = failure.SignInSent && (profile.HasCodes || profile.AsksCode),
                credentials_sent = failure.SignInSent, kind, reason = isAnswer ? null : Plain.Reason(reason), reply = isAnswer ? Plain.Line(reason) : null
            }
        };
    }

    /// When this command began to connect. An end before that is of another connect.
    private DateTimeOffset began;

    /// Whether somebody else has ended it: the app, or `passtunnel disconnect`.
    private async Task<bool> WasEnded(StoredProfile profile)
    {
        try
        {
            return TunnelStatus.EndOf(profile.Id, await Ask()) is { Code: "disconnected", Reason: Reasons.Requested, ConnectMilliseconds: null } end && end.At >= began
                && (from.Time.GetUtcNow() - end.At).Duration() < TimeSpan.FromMinutes(1);
        }
        catch (CommandProblem) { return false; }
    }

    /// Only if it would change something: what is certain from the file of the profile stays.
    private string? HintFor(StoredProfile profile, Reply? reply, Networks networks) =>
        reply == null || asked.Force || new Comparison(store, from.Library.Value, networks, knowsLast: false).Conflict(profile.Id, reply) != null ? null
            : $"That was so the last time. “passtunnel connect {profile.Id} --force” tries it anyway.";

    // MARK: disconnect

    private async Task<int> Disconnect()
    {
        if (asked.All)
        {
            var all = store.All.Where(profile => !profile.IsAccount).ToList();
            await End(all);
            if (asked.Json)
            {
                var after = await Ask();
                WriteJson(store.All.Select(profile => StatusOf(profile, TunnelStatus.For(profile, after))));
            }
            else WriteLine("All profiles are disconnected.");
            return 0;
        }
        return await Disconnect(Find(asked.Id));
    }

    private async Task<int> Disconnect(StoredProfile profile)
    {
        var hadAny = await End([profile]);
        if (asked.Json) WriteJson(StatusOf(profile, TunnelStatus.For(profile, await Ask())));
        else WriteLine(hadAny ? $"Disconnected: {NameOf(profile)}" : $"{NameOf(profile)} is not connected.");
        return 0;
    }

    /// Whoever has made them: the app, another terminal, or another program with one of these profiles.
    /// <returns>Whether there was anything to end.</returns>
    private async Task<bool> End(IReadOnlyList<StoredProfile> profiles)
    {
        var at = from.Time.GetUtcNow();
        var reply = await Ask();
        // Another profile can have got the id of one since. It was there before its connection, so this look is late enough.
        profiles = [.. profiles.Where(profile => !store.IsReplaced(profile))];
        if (profiles.Count == 0 && !asked.All) return false;
        var waiting = profiles.Where(profile => IsReconnecting(profile.Id)).ToList();
        // First the app. It would take the end for a loss, and it can be about to make the connection again. It can take a while to hear this, so it is also told
        // which connections are meant: what somebody begins there meanwhile is not.
        var meant = profiles.Select(profile => TunnelStatus.SessionOf(profile.Id, reply)?.SessionId).OfType<string>();
        var wasWaiting = waiting.Count > 0;
        await from.App.Tell(new(IsEnd: true, asked.All ? "" : profiles[0].Id, string.Join(' ', meant), at));

        var limit = Task.Delay(TimeSpan.FromSeconds(asked.Timeout ?? Invocation.DefaultTimeout), from.Time);
        var hadAny = await End(profiles, reply, limit);
        while (waiting.Find(profile => IsReconnecting(profile.Id)) is { } still)
        {
            if (limit.IsCompleted) throw NotInTime(NameOf(still));
            await Task.WhenAny(Task.Delay(TimeSpan.FromMilliseconds(100), from.Time), limit, Stopped);
            from.Cancel.ThrowIfCancellationRequested();
        }
        // The next try can have begun before the app heard of this. What somebody has begun since then with a click or a command goes on.
        if (waiting.Count > 0)
        {
            var now = await Ask();
            waiting.RemoveAll(store.IsReplaced);
            var there = waiting.ToLookup(profile => SessionRecord.Find(from.Files, profile.Id, TunnelStatus.SessionOf(profile.Id, now)?.SessionId) is { Drops: not null });
            await End([.. there[true]], now, limit);
            // Nobody knows who has begun one without a record. The app ends its own try by itself as soon as it hears of this, so that is hardly one.
            foreach (var profile in there[false].Where(profile => TunnelStatus.SessionOf(profile.Id, now) != null))
                Say($"Somebody has connected {NameOf(profile)} again meanwhile, and that connection stays. To end it too, run the command again.");
        }
        return hadAny || wasWaiting;
    }

    /// Those that are there in this reply, and no other.
    private async Task<bool> End(IReadOnlyList<StoredProfile> profiles, Reply reply, Task limit)
    {
        var sessions = profiles.Select(profile => TunnelStatus.SessionOf(profile.Id, reply)).OfType<Reply>().ToList();
        if (sessions.Count == 0) return false;
        var ending = new Ending(from, store).End(sessions);
        await Task.WhenAny(ending, limit, Stopped);
        from.Cancel.ThrowIfCancellationRequested();
        if (!ending.IsCompleted) throw NotInTime(string.Join(", ", sessions.Select(NameOf)));
        var stillUp = await ending;
        foreach (var session in sessions.Where(session => !stillUp.Contains(session.ProfileId!)))
            log.Add(session.ProfileId!, ActivityEvent.Ended(wasUp: session.Code == "connected"));
        return stillUp.Count == 0 ? true : throw new CommandProblem(
            "helper_unavailable", $"The PassTunnel service did not confirm the end of {string.Join(", ", sessions.Where(session => stillUp.Contains(session.ProfileId!)).Select(NameOf))}. It may still be connected.");
    }

    private CommandProblem NotInTime(string names) => new("timeout", $"{names} did not disconnect within {asked.Timeout ?? Invocation.DefaultTimeout} seconds.");

    /// The app waits for the next try, or is just at it.
    private bool IsReconnecting(string profile) =>
        ReconnectRecord.Load(from.Files).Any(record => record.Profile == profile && record.Phase != ReconnectRecord.GaveUp && record.IsAlive);

    // MARK: toggle

    private async Task<int> Toggle()
    {
        var profile = Find(asked.Id);
        RefuseAccount(profile);
        var reply = await Ask();
        return TunnelStatus.SessionOf(profile.Id, reply) != null || IsReconnecting(profile.Id) ? await Disconnect(profile) : await Connect(profile, reply);
    }

    // MARK: status

    private JsonObject StatusOf(StoredProfile profile, TunnelStatus status)
    {
        var reconnect = status.State == "connected" ? null : ReconnectRecord.Load(from.Files).FirstOrDefault(record => record.Profile == profile.Id && record.IsAlive);
        return JsonSerializer.SerializeToNode(CommandLine.Report(profile, status, reconnect, from.Time.GetUtcNow(), profile.Id == Standard), CommandLine.Json)!.AsObject();
    }
}
