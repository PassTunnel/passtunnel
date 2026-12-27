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

    internal sealed class FakeSession(string owner, int adapter = 1) : ISession
    {
        private readonly TaskCompletionSource<Reply> connected = new(), ended = new();
        private Action<Reply>? onEnd;

        public string Owner => owner;
        public int Adapter => adapter;
        public Reply Status => connected.Task.IsCompleted ? connected.Task.Result : new("connecting");
        public Task<Reply> Connected => connected.Task;
        public Task<Reply> Ended => ended.Task;
        public string? Stopped { get; private set; }
        public void Start(Action<Reply> end) => onEnd = end;

        /// As the real one: its own cleanup takes a moment.
        public bool IsSlow { get; init; }
        public void ComeUp(TunnelInfo? tunnel = null, string[]? leftOut = null) =>
            connected.TrySetResult(new("connected", LeftOut: leftOut, Tunnel: tunnel, Since: DateTimeOffset.UtcNow, ConnectMilliseconds: 125));

        public void RequestStop(string reason)
        {
            if (Stopped != null) return;
            Stopped = reason;
            if (!IsSlow) End(new Reply("disconnected", Reason: reason));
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

        /// The last one that was started.
        public FakeSession? Session { get; private set; }

        /// The adapters, those that nobody uses first.
        public int[] Adapters { get; set; } = [1, 2, 3, 4];
        public bool AreSlow { get; set; }
        public SessionManager Manager { get; }
        public Action? WhileChecking { get; set; }
        public Action? WhileListing { get; set; }

        /// An installer is at work.
        public bool IsBeingInstalled { get; set; }

        public World(PassTunnelCore core, bool isUp = true, Caller? by = null, Action<World>? before = null)
        {
            Manager = new(core, (owner, _, _, adapter, _) =>
            {
                WhileChecking?.Invoke();
                return Session = new FakeSession(owner, adapter) { IsSlow = AreSlow };
            }, () => { WhileListing?.Invoke(); return Adapters; }, place => SignedIn.GetValueOrDefault(place, ""), () => Members, () => IsBeingInstalled);
            before?.Invoke(this);
            _ = Connect(by ?? Alice);
            if (isUp) Session!.ComeUp();
        }

        public Task<Reply> Connect(Caller caller) => Connect(caller, caller == Alice ? "first" : "second");
        public Task<Reply> Connect(Caller caller, string? profile, string? session = null, string? after = null) =>
            Manager.Handle(caller, new Request("connect", Encoding.UTF8.GetBytes("client\ndev tun\nremote vpn.example.com 1194\n"), ProfileId: profile, SessionId: session, After: after));

        /// One more that is up.
        public FakeSession Up(Caller caller, string profile)
        {
            _ = Connect(caller, profile);
            Session!.ComeUp();
            return Session;
        }

        /// As an app from before the service knew profiles.
        public Task<Reply> ConnectUnnamed(Caller caller) => Manager.Handle(caller, new Request("connect", Encoding.UTF8.GetBytes("client\ndev tun\nremote vpn.example.com 1194\n")));
        public Reply End(Caller caller, string? session) => Manager.Handle(caller, new Request("disconnect", SessionId: session)).GetAwaiter().GetResult();
        public Reply All(Caller caller) => Manager.Handle(caller, new Request("status", All: true)).GetAwaiter().GetResult();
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

        var path = Path.GetTempFileName();
        Log.Path = path;
        try
        {
            // What a server says of a sign-in can repeat it.
            foreach (var end in new Reply[] { new("sign_in_refused", "no account alice with Tr0ub4dor", true), new("connect_failed", "Tr0ub4dor", Reason: Reasons.ServerLost) })
            {
                world = new World(core, isUp: false);
                world.Session!.End(end);
                world.Session.Ended.Wait();
                Check("the user hears the server's words", world.Ask(Alice, "status").Detail == end.Detail);
            }
            var log = File.ReadAllText(path);
            Check("the log says how a session ended, without the server's words", !log.Contains("Tr0ub4dor") && log.Contains(" session ended: sign_in_refused, the sign-in was sent\n")
                && log.Contains($" session ended: connect_failed, reason {Reasons.ServerLost}, the sign-in was not sent\n"));
        }
        finally
        {
            Log.Path = null;
            File.Delete(path);
        }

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
        new SessionManager(core, (_, _, _, _, _) => throw new InvalidOperationException(), () => [], _ => "", () => null, () => false).CheckOwner();

        SinceTheLastEnd(core);
        Several(core);
        OwnNames(core);
        LongStatus(core);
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

    /// The app names the session itself.
    /// What the app gets, not only what `SessionManager.Fit` makes.
    private static void LongStatus(PassTunnelCore core)
    {
        var world = new World(core);
        world.Ask(Alice, "disconnect");
        foreach (var profile in new[] { "a", "b", "c", "d" })
        {
            _ = world.Connect(Alice, profile);
            world.Session!.ComeUp(new("255.255.255.255", [.. Enumerable.Repeat("255.255.255.255/32", RoutePolicy.MaxRoutes + 1)], [], []), [.. Enumerable.Repeat(new string('<', 2000), 21)]);
        }
        var status = world.All(Alice);
        Check($"the status of four with all that a server can send fits into a message: {Frame.ToJson(status).Length}", Frame.Fits(status) && status.Sessions!.Length == 4);
    }

    private static void OwnNames(PassTunnelCore core)
    {
        static string Id(int number) => $"{number:x}".PadLeft(32, 'a');
        // A connect that has no answer yet would be waited for without end.
        static Reply Said(Task<Reply> connect) => connect.Wait(5000) ? connect.Result : new Reply("connecting");
        var world = new World(core);
        Check("a session's name is 32 small hexadecimal digits", new[] { "", Id(1)[1..], Id(1) + "a", Id(1).ToUpperInvariant(), Id(1)[1..] + "g", Id(1)[1..] + "\n", Id(1)[1..] + "\u0661", new string('é', 32) }
            .All(id => Said(world.Connect(Alice, "work", id)) == new Reply("bad_request")) && world.All(Alice).Sessions!.Length == 1);
        Check("a disconnect before the session is there ends nothing", world.End(Alice, Id(1)).Code == "not_connected");
        var connecting = world.Connect(Alice, "work", Id(1));
        var work = world.Session!;
        Check("its name is known as long as it connects", !connecting.IsCompleted && world.All(Alice).Sessions![1] is { Code: "connecting", SessionId: var named } && named == Id(1));
        Check("by which it can be ended then", world.End(Alice, Id(1)) is { Code: "disconnected", ProfileId: "work" } && work.Stopped == Reasons.Requested && Said(connecting) is { Code: "disconnected", ProfileId: "work", SessionId: var ended } && ended == Id(1));
        var all = world.All(Alice);
        Check("and is with its end, for the app that asks for all", all.Ends is [{ ProfileId: "work", SessionId: var last }] && last == Id(1) && all.LastEnd is { ProfileId: "work", SessionId: null });
        Check("no other one gets it as long as the service knows it", Said(world.Connect(Alice, "work", Id(1))).Code == "bad_request" && Said(world.Connect(Alice, "home", Id(1))).Code == "bad_request");
        connecting = world.Connect(Alice, "work", Id(2));
        Check("nor while it is there", Said(world.Connect(Alice, "home", Id(2))).Code == "bad_request" && Said(world.Connect(Alice, "work", Id(2))).Code == "bad_request" && Said(world.Connect(Alice, "work", Id(3))).Code == ConnectCodes.AlreadyConnected);
        world.Session!.ComeUp();
        Check("the reply to the connect has it", Said(connecting) is { Code: "connected", SessionId: var up } && up == Id(2) && world.All(Alice).Sessions![1].SessionId == Id(2));
        var other = world.Connect(Alice, "home");
        world.Session!.ComeUp();
        Check("also one that the service has made", Said(other).SessionId is { Length: 32 } made && made == world.All(Alice).Sessions![2].SessionId);

        // The same answers for a name of Alice's as for one that nobody has.
        Check("another user learns nothing of it", Said(world.Connect(Bob, "work", Id(2))) == Said(world.Connect(Bob, "work", Id(9))) && world.End(Bob, Id(2)) == world.End(Bob, Id(9)) && world.End(Bob, Id(2)).Code == "not_owner");
        world.Ask(Alice, "disconnect");
        var bobs = world.Connect(Bob, "work", Id(2));
        Check("nor of one that is over", !bobs.IsCompleted && world.All(Bob).Sessions is [{ SessionId: var same }] && same == Id(2) && world.End(Alice, Id(2)).Code == "not_owner");

        // Two requests with the same name, of which the second is as far as the first.
        world = new World(core);
        var isSecond = false;
        Task<Reply>? early = null;
        world.WhileListing = () =>
        {
            if (isSecond) return;
            isSecond = true;
            early = world.Connect(Alice, "work", Id(1));
        };
        Check("nor do two at the same moment get it", Said(world.Connect(Alice, "home", Id(1))).Code == "bad_request" && !early!.IsCompleted && world.All(Alice).Sessions!.Length == 2);
        var unnamed = new World(core, by: Bob);
        unnamed.Ask(Bob, "disconnect");
        var old = unnamed.Connect(Bob, null, Id(1));
        unnamed.Session!.ComeUp();
        Check("a reply without a profile has no name either", Said(old) is { Code: "connected", ProfileId: null, SessionId: null });
    }

    /// One that nobody has asked for: only if nothing has ended since the app has looked.
    private static void SinceTheLastEnd(PassTunnelCore core)
    {
        static void End(World world, FakeSession session, string code)
        {
            session.End(new Reply(code, SignInSent: true));
            session.Ended.Wait();
        }
        static string Last(World world, string profile) => world.All(Alice).Ends!.SingleOrDefault(end => end.ProfileId == profile)?.SessionId ?? "";
        var world = new World(core);
        Check("the service says that it knows the last end, but to nobody who does not ask for all", world.All(Alice).KnowsAfter == true && world.Ask(Alice, "status").KnowsAfter == null);
        var before = world.Session;
        Check("one that knows of an end that the service does not know begins nothing", world.Connect(Alice, "work", after: new string('a', 32)).Result == new Reply(ConnectCodes.EndedSince) && world.Session == before);
        var going = world.Connect(Alice, "work", after: "");
        Check("the first of a profile begins", !going.IsCompleted && world.Session != before);
        End(world, world.Session!, "sign_in_refused");
        var known = Last(world, "work");
        before = world.Session;
        Check("after a refusal that the app has not heard of, none begins", world.Connect(Alice, "work", after: "").Result.Code == ConnectCodes.EndedSince && world.Session == before);
        Check("the end of another profile does not matter", !world.Connect(Alice, "home", after: "").IsCompleted);
        going = world.Connect(Alice, "work", after: known);
        Check("one that has heard of it begins", !going.IsCompleted);
        Check("while there is one, that is the answer", world.Connect(Alice, "work", after: known).Result.Code == ConnectCodes.AlreadyConnected);
        End(world, world.Session!, "sign_in_refused");
        Check("a click does not say what it knows of, and begins", !world.Connect(Alice, "work").IsCompleted);
        End(world, world.Session!, "disconnected");

        // The other one comes and goes while the config of this one is being checked.
        known = Last(world, "work");
        var isDone = false;
        world.WhileListing = () =>
        {
            if (isDone) return;
            isDone = true;
            _ = world.Connect(Alice, "work");
            End(world, world.Session!, "sign_in_refused");
            before = world.Session;
        };
        Check("nor does one begin that was being checked when the other was refused", world.Connect(Alice, "work", after: known).Result.Code == ConnectCodes.EndedSince && isDone && world.Session == before);
    }

    /// Of one user, each with an adapter and an end of its own.
    private static void Several(PassTunnelCore core)
    {
        static string Names(Reply reply) => string.Join(' ', reply.Sessions!.Select(session => session.ProfileId));
        var world = new World(core) { Adapters = [2, 1, 4] };
        var first = world.Session!;
        var second = world.Up(Alice, "work");
        var third = world.Up(Alice, "home");
        Check($"each gets an adapter that no other one has, the idle ones first: {first.Adapter} {second.Adapter} {third.Adapter}", (first.Adapter, second.Adapter, third.Adapter) == (1, 2, 4));
        Check("no more than there are adapters", world.Connect(Alice, "other").Result.Code == ConnectCodes.TooMany && world.Session == third);
        Check("one with the same profile is there already, and an older app hears that about any", world.Connect(Alice, "work").Result.Code == "already_connected"
            && world.ConnectUnnamed(Alice).Result.Code == "already_connected");
        Check("another user hears only that the computer is in use", world.Connect(Bob).Result == new Reply("in_use") && world.All(Bob) is { Code: "disconnected", Sessions: [], Ends: [] });
        var all = world.All(Alice);
        Check("status names all, the oldest first", Names(all) == "first work home" && all.Ends is [] && all.Sessions!.Select(session => session.SessionId).Distinct().Count() == 3);
        Check("and besides says what it says without the word", all with { Sessions = null, Ends = null, KnowsAfter = null } == world.Ask(Alice, "status") && all is { ProfileId: "first", Code: "connected" });

        var id = all.Sessions![1].SessionId;
        Check("a disconnect for one ends that one", world.End(Alice, id) is { Code: "disconnected", ProfileId: "work", LastEnd.ProfileId: "work" } && first.Stopped == null && third.Stopped == null);
        Check("another user ends none", world.End(Bob, all.Sessions[0].SessionId).Code == "not_owner" && world.Ask(Bob, "disconnect").Code == "not_owner" && first.Stopped == null);
        third.End(new Reply("disconnected", "ping-restart", Reason: Reasons.ServerLost));
        third.Ended.Wait();
        all = world.All(Alice);
        Check("its detail is there for the app, and an older one does not get it", all.Ends![1].Detail == "ping-restart" && all.LastEnd is { ProfileId: "home", Detail: null } && all.Sessions!.All(session => session.LastEnd?.Detail == null));
        Check("each profile has an end of its own", Names(all) == "first" && all.Ends is [{ ProfileId: "work", Reason: Reasons.Requested }, { ProfileId: "home", Reason: Reasons.ServerLost }]);
        Check("and its adapter is free again", world.Up(Alice, "home").Adapter == 2 && world.Up(Alice, "work").Adapter == 4);
        world.Ask(Alice, "disconnect");
        Check("a disconnect without a name ends all, and waits for all", world.All(Alice) is { Sessions: [], Ends.Length: 3 } && first.Stopped == Reasons.Requested);
        Check("then the next user can connect", !world.Connect(Bob).IsCompleted);

        world = new World(core) { AreSlow = true };
        first = world.Session!;
        second = world.Up(Alice, "work");
        var ending = world.Manager.Handle(Alice, new Request("disconnect"));
        Check("a disconnect of all asks all at once", first.Stopped != null && second.Stopped != null && !ending.IsCompleted);
        Check("as long as one is ending nobody else connects", first.Ended.Wait(5000) && world.Connect(Bob).Result.Code == "in_use" && world.Manager.ObstacleToUpdate(Bob.User)?.Code == "in_use"
            && world.Manager.ObstacleToUpdate(Alice.User)?.Code == "already_connected");
        Check("nor does the same profile", world.Connect(Alice, "work").Result.Code == "already_connected");
        second.End(new Reply("disconnected", Reason: Reasons.Requested));
        ending.Wait();
        Check("no update begins before the last is over", world.Manager.ObstacleToUpdate(Alice.User) == null);

        foreach (var (what, end, reason) in new (string, Action<World>, string)[]
        {
            ("a sign-out", world => world.Manager.SignedOut(AlicePlace), Reasons.SignedOut), ("the end of the service", world => world.Manager.Shutdown(), Reasons.Requested),
            ("a sign-out that was missed", world => { world.SignedIn[AlicePlace] = ""; world.Manager.CheckOwner(); }, Reasons.SignedOut),
            ("a user who was removed", world => { world.Members!.Remove(Alice.User); world.Manager.CheckOwner(); }, Reasons.NotAMember)
        })
        {
            world = new World(core);
            first = world.Session!;
            second = world.Up(Alice, "work");
            end(world);
            Check($"{what} ends all", first.Stopped == reason && second.Stopped == reason);
        }
        world = new World(core, by: Alice with { WindowsSession = 7 });
        first = world.Session!;
        second = world.Up(Alice, "work");
        world.Manager.SignedOut(AlicePlace);
        Check("a sign-out from one of two places ends only what was started there", first.Stopped == null && second.Stopped == Reasons.SignedOut);

        world = new World(core, before: world => world.Adapters = []);
        Check("without any adapter the first session is there to say so", world.Session is { Adapter: 1 } && world.Connect(Alice, "work").Result.Code == ConnectCodes.TooMany);
        world = new World(core, before: world => world.Adapters = [1]);
        Check("with one adapter there is one", world.Connect(Alice, "work").Result.Code == ConnectCodes.TooMany);

        // The second one comes while the config of the first is being checked, and is as far as that one.
        world = new World(core);
        var isSecond = false;
        Task<Reply>? early = null;
        world.WhileListing = () =>
        {
            if (isSecond) return;
            isSecond = true;
            early = world.Connect(Alice, "work");
        };
        var late = world.Connect(Alice, "work");
        Check("one with the same profile that began a moment before is there already", !early!.IsCompleted && late.IsCompleted && late.Result.Code == ConnectCodes.AlreadyConnected && world.All(Alice).Sessions!.Length == 2);

        // Two at the same moment.
        world = new World(core);
        world.WhileChecking = () => Thread.Sleep(20);
        var both = Task.WhenAll(Enumerable.Range(0, 3).Select(i => Task.Run(() => { _ = world.Connect(Alice, $"p{i}"); })));
        both.Wait();
        Check("several at the same moment get one adapter each", world.All(Alice).Sessions!.Length == 4);

        world = new World(core);
        for (var i = 0; i < SessionManager.MaxEnds + 5; i++)
        {
            world.Up(Alice, $"p{i}").End(new Reply("disconnected", Reason: Reasons.ServerLost));
            world.Session!.Ended.Wait();
        }
        Check("a program that makes up profiles fills no memory", world.All(Alice).Ends is { Length: SessionManager.MaxEnds } last && last[^1].ProfileId == $"p{SessionManager.MaxEnds + 4}");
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
