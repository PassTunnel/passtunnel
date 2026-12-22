using System.Runtime.InteropServices;
using System.Text;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using static PassTunnel.Service.Tests.PolicyChecks;

namespace PassTunnel.Service.Tests;

/// Who a tunnel belongs to and when it ends, with tunnels and sign-ins that are made up.
internal static class OwnerChecks
{
    private const uint AlicePlace = 2, BobPlace = 3;
    private static readonly Caller Alice = new("S-1-5-21-1", AlicePlace), Bob = new("S-1-5-21-2", BobPlace);

    private sealed class FakeSession(string owner) : ISession
    {
        private readonly TaskCompletionSource<Reply> connected = new(), ended = new();
        private Action<Reply>? onEnd;

        public string Owner => owner;
        public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new("connecting");
        public Task<Reply> Connected => connected.Task;
        public Task<Reply> Ended => ended.Task;
        public string? Stopped { get; private set; }
        public void Start(Action<Reply> end) => onEnd = end;
        public void ComeUp() => connected.TrySetResult(new("connected"));

        public void RequestStop(string reason)
        {
            if (Stopped != null) return;
            Stopped = reason;
            var end = new Reply("disconnected", Reason: reason);
            // As the real one does: on a thread of its own.
            Task.Run(() =>
            {
                onEnd!(end);
                connected.TrySetResult(end);
                ended.SetResult(end);
            });
        }
    }

    /// A service with the tunnel Alice started, and who is signed in where.
    private sealed class World
    {
        public Dictionary<uint, string?> SignedIn { get; } = new() { [0] = "", [AlicePlace] = @"PC\alice", [BobPlace] = @"PC\bob" };
        public FakeSession? Session { get; private set; }
        public SessionManager Manager { get; }
        public Action? WhileChecking { get; set; }

        public World(PassTunnelCore core, bool isUp = true, Caller? by = null, Action<World>? before = null)
        {
            Manager = new(core, (owner, _, _) =>
            {
                WhileChecking?.Invoke();
                return Session = new FakeSession(owner);
            }, place => SignedIn.GetValueOrDefault(place, ""));
            before?.Invoke(this);
            _ = Connect(by ?? Alice);
            if (isUp) Session!.ComeUp();
        }

        public Task<Reply> Connect(Caller caller) => Manager.Handle(caller, new Request("connect", Encoding.UTF8.GetBytes("client\ndev tun\nremote vpn.example.com 1194\n")));
        public Reply Ask(Caller caller, string what) => Manager.Handle(caller, new Request(what)).GetAwaiter().GetResult();
    }

    public static void Run(PassTunnelCore core)
    {
        var world = new World(core);
        Check("only the owner sees the tunnel", world.Ask(Alice, "status").Code == "connected" && world.Ask(Bob, "status").Code == "in_use");
        Check("nobody else ends it", world.Ask(Bob, "disconnect").Code == "not_owner" && world.Session!.Stopped == null);
        Check("or connects next to it", world.Connect(Bob).Result.Code == "in_use" && world.Connect(Alice).Result.Code == "already_connected");
        world.Manager.CheckSignedIn();
        world.Manager.SignedOut(BobPlace);
        Check("it goes on while its user is signed in, also when another signs out", world.Session!.Stopped == null);
        world.Manager.SignedOut(AlicePlace);
        world.Session.Ended.Wait();
        Check("it ends when its user signs out", world.Ask(Alice, "status") is { Code: "disconnected", Reason: Reasons.SignedOut });
        Check("then the next user can connect", !world.Connect(Bob).IsCompleted && world.Session!.Owner == Bob.User);

        world = new World(core, isUp: false);
        world.Manager.SignedOut(AlicePlace);
        Check("a connect ends, too", world.Session!.Ended.Result.Reason == Reasons.SignedOut);

        // Nobody told the service.
        world = new World(core);
        world.SignedIn[AlicePlace] = "";
        world.Manager.CheckSignedIn();
        Check("a sign-out that was missed is noticed", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core);
        world.SignedIn[AlicePlace] = @"PC\bob";
        world.Manager.CheckSignedIn();
        Check("also when somebody else has the session by now", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core, before: world => world.WhileChecking = () => { world.Manager.SignedOut(AlicePlace); world.SignedIn[AlicePlace] = ""; });
        world.Manager.CheckSignedIn();
        Check("also one while the profile was being checked", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core);
        world.SignedIn[AlicePlace] = null;
        world.Manager.CheckSignedIn();
        Check("a tunnel goes on when Windows does not say who is signed in", world.Session!.Stopped == null);
        world = new World(core, before: world => world.SignedIn[AlicePlace] = null);
        world.SignedIn[AlicePlace] = @"PC\alice";
        world.Manager.CheckSignedIn();
        Check("also when it only did not say so at the start", world.Session!.Stopped == null);
        world = new World(core, by: Alice with { WindowsSession = 0 });
        world.Manager.CheckSignedIn();
        Check("so does one of a scheduled task, where nobody signs in", world.Session!.Stopped == null);
        new SessionManager(core, (_, _, _) => throw new InvalidOperationException(), _ => "").CheckSignedIn();

        var notification = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.WriteInt32(notification, 0, 8);
            Marshal.WriteInt32(notification, 4, (int)AlicePlace);
            // Connected, disconnected, signed in, locked, unlocked and the rest: a screen that is locked or another user in front ends nothing.
            Check("only a sign-out counts as one", Enumerable.Range(1, 15).All(type =>
                WindowsSession.SignedOutOf((uint)type, notification) == (type == 6 ? AlicePlace : null)));
        }
        finally { Marshal.FreeHGlobal(notification); }
    }
}
