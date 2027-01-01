using System.ComponentModel;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Commands;

/// One connect of the command line, with the same `Connector` as in the app: whatever holds for a click on "Connect" holds here. It is over when the
/// connection is up, or when it is certain that there will be none.
internal sealed class Connecting : IConnectorEvents
{
    /// The app shows "Connecting" when it hears of it. Before this moment the service would not know of it yet.
    private static readonly TimeSpan UntilItIsKnown = TimeSpan.FromSeconds(1);

    /// For the end of it, and for an app that has to hear of that after the end is there.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10), ForTheApp = TimeSpan.FromSeconds(1);

    private readonly Around from;
    private readonly Action<string> say;
    private readonly string name;
    private readonly StoredProfile profile;
    private readonly ProfileStore store;
    private readonly Networks networks;
    private readonly Connector connector;
    private readonly ProfileState state;
    private readonly TaskCompletionSource<Failure?> over = new();
    private Task? limit;
    private string? mine;
    private bool hasBegun, isReplaced, isRefused;
    private Connection? last;

    /// <param name="conflict">As in `Connector`.</param>
    /// <param name="say">Tells the user what is going on.</param>
    public Connecting(StoredProfile profile, Around from, ProfileStore store, Networks networks, Func<Reply, Failure?> conflict, ActivityLog log, Action<string> say,
        Func<StoredProfile, CancellationToken, Task<OpenedSecrets>> open)
    {
        (this.from, this.profile, this.store, this.networks, this.say, name) = (from, profile, store, networks, say, Plain.Line(profile.Name) ?? "");
        var preferences = Preferences.Load(from.Files);
        state = ProfileState.WithoutWindow(profile.Id);
        state.PropertyChanged += Changed;
        connector = new(
            from.Service, store, from.Library.Value, new UsedCodes(from.Files, from.Protector, from.Time), from.Files, from.Time, () => preferences.WaitForFreshCode, this,
            () => false, (_, reply) => Changed() ?? conflict(reply), log, open, () => from.Cancel.IsCancellationRequested || limit is { IsCompleted: true });
    }

    /// The app, another terminal or another program has begun it, and may be the one to end it.
    public static string Elsewhere(string name) => $"Already connecting {name}; waiting for it…";

    /// Null when the connection is up.
    public Task<Failure?> Over => over.Task;
    public Connection.Up? Up => state.Up;

    /// What the service could not set. With its reasons, for people.
    public IReadOnlyList<string> NotSet => state.NotSet;

    /// Whether the connection that there is, or will be, is the one that this command has asked for. Only such a one may it end.
    public bool IsOwn => mine != null && !isReplaced && connector.HeldBy(state) == mine;

    /// Whether the server has the sign-in of this command, or may have it. Null if it only waits for what somebody else has begun.
    public bool? MayHaveSent => hasBegun ? mine != null && connector.MayHaveSent(mine) : null;

    /// The service has said so.
    public bool HasSent => mine != null && connector.HasSent(mine);

    /// Why it came to nothing, if that is the profile itself.
    public CommandProblem? Problem { get; private set; }

    /// <param name="limit">Over when nothing may be sent any more.</param>
    public void Begin(string? password, string? code, Task? limit)
    {
        this.limit = limit;
        hasBegun = true;
        connector.Connect(state, password, code, looks: true);
        // Null if it is over already.
        mine = connector.HeldBy(state);
    }

    /// Waits for one that is being made already.
    public void Follow(Reply session) => connector.Adopt(state, session);

    /// <returns>Whether nothing is left of it. False when the service does not say so in time.</returns>
    public async Task<bool> Stop()
    {
        if (!IsOwn) return true;
        var patience = Task.Delay(Patience, from.Time);
        // Before anything else, so that nothing is sent from here on.
        var stopping = IsOver(connector.Stop(state, mine));
        // The app may show it by now, and must not take its end for a loss. One that hangs keeps nobody from the end.
        var telling = from.App.Tell(new(IsEnd: true, state.Id, mine!));
        await Task.WhenAny(stopping, patience);
        await Task.WhenAny(telling, Task.Delay(ForTheApp, from.Time));
        return stopping.IsCompleted && await stopping && !isRefused;

        // `WhenAny` would hear of the end on another thread first.
        static async Task<bool> IsOver(Task<bool> stopping) => await stopping;
    }

    /// The app can have changed the profile, or deleted it, while somebody typed a password here or while this waited for a code. Asked right before each sign-in.
    private Failure? Changed()
    {
        var isSame = store.IsAsRead(profile);
        if (isSame == true) return null;
        Problem = isSame == null ? Gone : new("destination_changed", $"Profile “{state.Id}” was changed meanwhile. {NotSent} Run the command again.");
        return new(FailureKind.Other);
    }

    private const string NotSent = "Your sign-in was not sent.";
    private CommandProblem Gone => Runner.Gone(profile, store.IsReplaced(profile), NotSent);

    private void Changed(object? sender, PropertyChangedEventArgs change)
    {
        if (state.Connection == last) return;
        last = state.Connection;
        if (last is Connection.WaitingForCode waiting) say($"Waiting for a fresh code ({waiting.Seconds} s)…");
        else if (last is Connection.Confirming confirming) say($"Confirm with Windows Hello to send your sign-in to {Plain.Line(confirming.Server)}…");
        else if (last is Connection.Connecting) _ = TellSoon();
    }

    private async Task TellSoon()
    {
        await Task.Delay(UntilItIsKnown, from.Time);
        if (!over.Task.IsCompleted) await from.App.Tell(new());
    }

    void IConnectorEvents.CameUp(ProfileState profile, TunnelInfo? tunnel)
    {
        if (tunnel != null) networks.Remember(profile.Id, tunnel, isWhole: profile.NotSet.Count == 0);
        over.TrySetResult(null);
    }

    void IConnectorEvents.Failed(ProfileState state, Failure failure, bool wasUp)
    {
        // In the last moment, after `Changed`.
        if (failure.Reason == Texts.ProfileGoneEnded) Problem ??= Runner.Gone(profile, store.IsReplaced(profile), "The new connection was ended.");
        else if (MayHaveSent == false && store.IsGone(profile)) Problem ??= Gone;
        over.TrySetResult(failure);
    }

    /// Somebody else was faster by a moment. The sign-in of this command was not sent then.
    void IConnectorEvents.Replaced(ProfileState profile)
    {
        isReplaced = true;
        say(Elsewhere(name));
    }
    void IConnectorEvents.Postponed(ProfileState profile) { }

    /// The service no longer answers a user who is not in the group any more. It ends the connections then, but nobody has said so.
    void IConnectorEvents.ServiceSeen(ServiceState service) => isRefused = service == ServiceState.NoAccess;
    void IConnectorEvents.Ended(IReadOnlyCollection<SessionEnd> last) { }
    void IConnectorEvents.Seen(Reply reply) { }
}

/// Ends connections, whoever has made them, and does nothing else.
internal sealed class Ending : IConnectorEvents
{
    private readonly Connector connector;
    private bool isRefused;

    public Ending(Around from, ProfileStore store) => connector = new(
        from.Service, store, from.Library.Value, new UsedCodes(from.Files, from.Protector, from.Time), from.Files, from.Time, () => false, this, () => false, (_, _) => null, log: null, open: null);

    /// All at once, and only these: one that comes meanwhile stays.
    /// <returns>The profiles of those whose end the service did not confirm.</returns>
    public async Task<IReadOnlyList<string>> End(IEnumerable<Reply> sessions)
    {
        var meant = new Dictionary<ProfileState, string>();
        foreach (var session in sessions)
        {
            var state = ProfileState.WithoutWindow(session.ProfileId!);
            connector.Adopt(state, session);
            meant[state] = session.SessionId ?? "";
        }
        var stillUp = await connector.StopAll(meant.Keys, meant);
        return [.. (isRefused ? [.. meant.Keys] : stillUp).Select(state => state.Id)];
    }

    void IConnectorEvents.CameUp(ProfileState profile, TunnelInfo? tunnel) { }
    void IConnectorEvents.Failed(ProfileState profile, Failure failure, bool wasUp) { }
    void IConnectorEvents.Replaced(ProfileState profile) { }
    void IConnectorEvents.Postponed(ProfileState profile) { }

    /// As in `Connecting`.
    void IConnectorEvents.ServiceSeen(ServiceState service) => isRefused |= service == ServiceState.NoAccess;
    void IConnectorEvents.Ended(IReadOnlyCollection<SessionEnd> last) { }
    void IConnectorEvents.Seen(Reply reply) { }
}
