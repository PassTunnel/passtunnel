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
    private const string Staff = "S-1-5-21-9-513";
    internal static readonly Caller Alice = new("S-1-5-21-1", AlicePlace, []), Bob = new("S-1-5-21-2", BobPlace, []);

    internal sealed class FakeSession(string owner) : ISession
    {
        private readonly TaskCompletionSource<Reply> connected = new(), ended = new();
        private Action<Reply>? onEnd;

        public string Owner => owner;
        public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new("connecting");
        public Task<Reply> Connected => connected.Task;
        public Task<Reply> Ended => ended.Task;
        public string? Stopped { get; private set; }
        public void Start(Action<Reply> end) => onEnd = end;
        public void ComeUp() => connected.TrySetResult(new("connected", Since: DateTimeOffset.UtcNow, ConnectMilliseconds: 125));

        public void RequestStop(string reason)
        {
            if (Stopped != null) return;
            Stopped = reason;
            End(new Reply("disconnected", Reason: reason));
        }

        public void End(Reply end) =>
            // As the real one does: on a thread of its own.
            Task.Run(() =>
            {
                onEnd!(end);
                connected.TrySetResult(end);
                ended.SetResult(end);
            });
    }

    /// A service with the tunnel Alice started, and who is signed in where.
    internal sealed class World
    {
        public Dictionary<uint, string?> SignedIn { get; } = new() { [0] = "", [AlicePlace] = @"PC\alice", [BobPlace] = @"PC\bob" };
        public HashSet<string>? Members { get; set; } = [Alice.User, Bob.User];
        public FakeSession? Session { get; private set; }
        public SessionManager Manager { get; }
        public Action? WhileChecking { get; set; }

        /// An installer is at work.
        public bool IsBeingInstalled { get; set; }

        public World(PassTunnelCore core, bool isUp = true, Caller? by = null, Action<World>? before = null)
        {
            Manager = new(core, (owner, _, _) =>
            {
                WhileChecking?.Invoke();
                return Session = new FakeSession(owner);
            }, place => SignedIn.GetValueOrDefault(place, ""), () => Members, () => IsBeingInstalled);
            before?.Invoke(this);
            _ = Connect(by ?? Alice);
            if (isUp) Session!.ComeUp();
        }

        public Task<Reply> Connect(Caller caller) => Manager.Handle(caller, new Request("connect", Encoding.UTF8.GetBytes("client\ndev tun\nremote vpn.example.com 1194\n"), ProfileId: caller == Alice ? "first" : "second"));

        /// As an app from before the service knew profiles.
        public Task<Reply> ConnectUnnamed(Caller caller) => Manager.Handle(caller, new Request("connect", Encoding.UTF8.GetBytes("client\ndev tun\nremote vpn.example.com 1194\n")));
        public Reply End(Caller caller, string? session) => Manager.Handle(caller, new Request("disconnect", SessionId: session)).GetAwaiter().GetResult();
        public Reply Ask(Caller caller, string what) => Manager.Handle(caller, new Request(what)).GetAwaiter().GetResult();
    }

    public static void Run(PassTunnelCore core)
    {
        var world = new World(core);
        Check("only the owner sees the tunnel", world.Ask(Alice, "status") is { Code: "connected", ProfileId: "first", Since: not null, ConnectMilliseconds: 125 }
            && world.Ask(Bob, "status") == new Reply("disconnected"));
        Check("nobody else ends it", world.Ask(Bob, "disconnect").Code == "not_owner" && world.Session!.Stopped == null);
        Check("or connects next to it", world.Connect(Bob).Result.Code == "in_use" && world.Connect(Alice).Result.Code == "already_connected");
        world.Manager.CheckOwner();
        world.Manager.SignedOut(BobPlace);
        Check("it goes on while its user is signed in, also when another signs out", world.Session!.Stopped == null);
        world.Manager.SignedOut(AlicePlace);
        world.Session.Ended.Wait();
        Check("it ends when its user signs out", world.Ask(Alice, "status") is { Code: "disconnected", Reason: Reasons.SignedOut });
        Check("then the next user can connect", !world.Connect(Bob).IsCompleted && world.Session!.Owner == Bob.User);

        Check("each user sees only their own history", world.Ask(Alice, "status").LastEnd is
            { ProfileId: "first", Reason: Reasons.SignedOut, ConnectMilliseconds: 125 }
            && world.Ask(Bob, "status") is { ProfileId: "second", Code: "connecting", LastEnd: null });
        world.Ask(Bob, "disconnect");
        Check("ending another session does not overwrite it", world.Ask(Alice, "status").LastEnd?.ProfileId == "first"
            && world.Ask(Bob, "status").LastEnd is { ProfileId: "second", ConnectMilliseconds: null });

        var renewed = new World(core);
        var first = renewed.Ask(Alice, "status").SessionId;
        renewed.Ask(Alice, "disconnect");
        _ = renewed.Connect(Alice);
        var second = renewed.Ask(Alice, "status").SessionId;
        renewed.Session!.ComeUp();
        Check("each session has a name of its own, from its first moment to its end", first != null && second != null && first != second
            && renewed.Ask(Alice, "status").SessionId == second && renewed.Connect(Alice).Result.SessionId == null);
        Check("a disconnect for one that is over ends no later one", renewed.End(Alice, first).Code == "not_connected" && renewed.Session.Stopped == null
            && renewed.End(Bob, second).Code == "not_owner" && renewed.Session.Stopped == null && renewed.End(Alice, second).Code == "disconnected");

        Check("a profile's name is short and has nothing but letters, digits and dashes", new[] { "", new string('a', 65), "Work", "a/b", "a\n", "é" }
            .All(id => world.Manager.Handle(Alice, new Request("connect", ProfileId: id)).Result.Code == "bad_request"));

        world = new World(core);
        world.Ask(Alice, "disconnect");
        var old = world.ConnectUnnamed(Alice);
        world.Session!.ComeUp();
        Check("an older app gets only what it knows", new[] { old.Result, world.Ask(Alice, "status"), world.Ask(Alice, "disconnect"), world.Ask(Alice, "status") }
            .All(reply => reply is { ProfileId: null, Since: null, ConnectMilliseconds: null, LastEnd: null, SessionId: null }));

        world = new World(core, isUp: false);
        world.Manager.SignedOut(AlicePlace);
        Check("a connect ends, too", world.Session!.Ended.Result.Reason == Reasons.SignedOut);

        // Nobody told the service.
        world = new World(core);
        world.SignedIn[AlicePlace] = "";
        world.Manager.CheckOwner();
        Check("a sign-out that was missed is noticed", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core);
        world.SignedIn[AlicePlace] = @"PC\bob";
        world.Manager.CheckOwner();
        Check("also when somebody else has the session by now", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core, before: world => world.WhileChecking = () => { world.Manager.SignedOut(AlicePlace); world.SignedIn[AlicePlace] = ""; });
        world.Manager.CheckOwner();
        Check("also one while the profile was being checked", world.Session!.Stopped == Reasons.SignedOut);
        world = new World(core);
        world.SignedIn[AlicePlace] = null;
        world.Manager.CheckOwner();
        Check("a tunnel goes on when Windows does not say who is signed in", world.Session!.Stopped == null);
        world = new World(core, before: world => world.SignedIn[AlicePlace] = null);
        world.SignedIn[AlicePlace] = @"PC\alice";
        world.Manager.CheckOwner();
        Check("also when it only did not say so at the start", world.Session!.Stopped == null);
        world = new World(core, by: Alice with { WindowsSession = 0 });
        world.Manager.CheckOwner();
        Check("so does one of a scheduled task, where nobody signs in", world.Session!.Stopped == null);
        new SessionManager(core, (_, _, _) => throw new InvalidOperationException(), _ => "", () => null, () => false).CheckOwner();

        Admission(core);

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

    /// Who may ask for something, and what becomes of the tunnel of somebody who no longer may.
    private static void Admission(PassTunnelCore core)
    {
        var world = new World(core);
        string Answer(Caller caller) => Code(() => world.Manager.Admit(caller));

        Check("a member is admitted with a token from before", Answer(Alice) == "ok");
        world.Members = [Bob.User];
        Check("a user who was removed is refused at the next request", Answer(Alice) == "not_a_member");
        Check("also when the token still has the group", Answer(Alice with { Groups = ["S-1-5-21-3-1001", "S-1-5-4", "S-1-1-0"] }) == "not_a_member");
        world.Members = [];
        Check("nobody is in an empty group", Answer(Bob) == "not_a_member");
        Check("but SYSTEM still may", Answer(new("S-1-5-18", 0, [])) == "ok");
        world.Members = [Staff];
        Check("a member of a group that is in the group is admitted", Answer(Alice with { Groups = ["S-1-1-0", Staff] }) == "ok" && Answer(Bob) == "not_a_member");
        world.Members = [Alice.User[..^1], Alice.User + "1"];
        Check("a number that is only similar is somebody else's", Answer(Alice) == "not_a_member");
        world.Members = null;
        Check("nobody is admitted when Windows does not say who is a member", Answer(Alice) == "membership_unknown");
        world.Members = [Alice.User];
        Check("a program with fewer rights than its user is refused", Answer(Alice with { IsRestricted = true }) == "restricted_client");

        world = new World(core);
        world.Members!.Remove(Alice.User);
        world.Manager.CheckOwner();
        Check("the tunnel of a user who was removed ends", world.Session!.Stopped == Reasons.NotAMember);
        world = new World(core, isUp: false);
        world.Members!.Clear();
        world.Manager.CheckOwner();
        Check("a connect ends, too, and says why", world.Session!.Connected.Result.Reason == Reasons.NotAMember);
        world = new World(core);
        world.Members!.Remove(Bob.User);
        world.Manager.CheckOwner();
        world.Members = null;
        world.Manager.CheckOwner();
        Check("it goes on when another is removed, or Windows does not say who is a member", world.Session!.Stopped == null);
        world = new World(core, by: Alice with { Groups = [Staff] }, before: world => world.Members = [Staff]);
        world.Manager.CheckOwner();
        Check("it goes on while the user's group is a member", world.Session!.Stopped == null);
        world.Members = [Bob.User];
        world.Manager.CheckOwner();
        Check("and ends when that group is removed", world.Session!.Stopped == Reasons.NotAMember);
    }
}
