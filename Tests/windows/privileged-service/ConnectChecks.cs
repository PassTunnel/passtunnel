using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;
using static PassTunnel.Service.Tests.PolicyChecks;

namespace PassTunnel.Service.Tests;

/// AnyConnect: what the app may ask for, and a session with a program that is made up, on the computer of `SeveralChecks`. It speaks the contract, or what a hostile one would.
internal static class ConnectChecks
{
    private const string Cookie = "webvpn=S3cr3tC00kie/With+Signs==", Secret = "S3cr3tC00kie/With+Signs==", Text = "192.0.2.90";
    private static readonly string Pin = "pin-sha256:" + Convert.ToBase64String(new byte[32]), OtherPin = "pin-sha256:" + Convert.ToBase64String([.. Enumerable.Repeat((byte)7, 32)]);

    private static AnyConnectSession Wanted => new("vpn.example.com", 443, Text, Pin, Encoding.ASCII.GetBytes(Cookie));
    internal static Request Ask(string profile = "acme", string? session = null) => new("connect", ProfileId: profile, SessionId: session, AnyConnect: Wanted);

    public static void Run()
    {
        Requests();
        Mask();
        Events();
        Setups();
        Uplinks();
        Filters();
        Adapters();
        Sessions();
        Ends();
        Hostile();
        Logged();
        Together();
        Sizes();
    }

    private static string Refusal(Request request)
    {
        try { ConnectTarget.From(request).Dispose(); }
        catch (RefusedException e) { return $"{e.Reply.Code} {e.Reply.Detail}"; }
        return "ok";
    }

    private static void Requests()
    {
        string With(Func<AnyConnectSession, AnyConnectSession> change) => Refusal(Ask() with { AnyConnect = change(Wanted) });
        byte[] some = [65];
        Check("the session of a sign-in is accepted", Refusal(Ask()) == "ok");
        foreach (var (what, request) in new[]
        {
            ("a profile", Ask() with { Config = some }), ("a user name", Ask() with { Username = some }), ("a password", Ask() with { Secret = some }), ("a word about a code", Ask() with { OneTime = false }),
            ("a statement", Ask() with { Statement = some }), ("background", Ask() with { Background = true }), ("all", Ask() with { All = true })
        })
            Check($"{what} beside it is refused", Refusal(request) == "bad_request anyConnect goes alone");
        Check("without a profile's name it is refused", Refusal(Ask() with { ProfileId = null }) == "bad_request profileId");
        foreach (var host in new[] { "192.0.2.10", "2001:db8::9", "a_b.example", "VPN.example.com", "localhost", "7.example", "0x7g", "vpn.x7" }) Check($"host {host}", With(wanted => wanted with { Host = host }) == "ok");
        foreach (var host in new[] { "", "vpn.example.com\nadapter=x", "a b", "[2001:db8::9]", "fe80::1%4", "-a.example", "a..b", "vpn.example.com/x", "a=b:c", new string('a', 64), "127.1", "0x7f.1", "1.0X7f", "vpn.123", "vpn.0x", "192.0.2.300", "192.0.2.010", string.Join('.', Enumerable.Repeat("abcdefg", 32)), "ex\u00E4mple" })
            Check($"no host {host.ReplaceLineEndings(" ")}", With(wanted => wanted with { Host = host }) == "bad_request host");
        foreach (var port in new[] { 0, -1, 65536 }) Check($"no port {port}", With(wanted => wanted with { Port = port }) == "bad_request port");
        Check("a server with an IPv6 address", With(wanted => wanted with { Address = "2001:db8::9" }) == "ok");
        foreach (var address in new[] { "", "vpn.example.com", "10", "0x7f.1", "192.0.2.010", "192.0.2.10:443", "::ffff:192.0.2.10", "[2001:db8::9]", "fe80::1%4", "192.0.2.10\n" })
            Check($"no address {address.TrimEnd()}", With(wanted => wanted with { Address = address }) == "bad_request address");
        foreach (var pin in new[] { "", Pin[..^1], Pin + "\n", "pin-sha1:" + Pin[11..], "sha256:" + Pin[11..], Pin + "=" }) Check($"no pin {pin.TrimEnd()}", With(wanted => wanted with { Pin = pin }) == "bad_request pin");
        foreach (var cookie in new[] { "", "1234567", "12345678\n", "1234 5678", "12345678\"", "12345678;", "12345678,", "12345678\\", "12345678'", "12345678\0", "1234567\u007f", new string('a', 4097) })
            Check($"no cookie of {cookie.Length}", With(wanted => wanted with { Cookie = Encoding.Latin1.GetBytes(cookie) }) == "bad_request cookie");
        Check("the longest and the shortest cookie", With(wanted => wanted with { Cookie = Encoding.ASCII.GetBytes(new string('a', 4096)) }) == "ok" && With(wanted => wanted with { Cookie = "12345678"u8.ToArray() }) == "ok");

        var json = Frame.ToJson(Ask());
        static string Read(string json) => Code(() => Frame.Parse<Request>(Encoding.UTF8.GetBytes(json)));
        Check("it comes through the pipe", Read(json) == "ok" && Encoding.ASCII.GetString(Frame.Parse<Request>(Encoding.UTF8.GetBytes(json)).AnyConnect!.Cookie) == Cookie);
        foreach (var name in new[] { "password", "username", "code", "secret", "group" })
            Check($"no field {name}, neither in it nor beside it", Read(json.Replace("\"port\":443", $"\"port\":443,\"{name}\":\"x\"")) == "bad_request" && Read(json.Replace("\"op\":\"connect\"", $"\"op\":\"connect\",\"{(name is "username" or "secret" ? name + "s" : name)}\":\"eA==\"")) == "bad_request");
        foreach (var name in new[] { "host", "port", "address", "pin", "cookie" })
        {
            var less = JsonNode.Parse(json)!;
            less["anyConnect"]!.AsObject().Remove(name);
            Check($"not without {name}", Read(less.ToJsonString()) == "bad_request");
            less["anyConnect"]![name] = null;
            Check($"nor with null for it", Read(less.ToJsonString()) == "bad_request");
        }
        var wiped = Ask();
        wiped.Wipe();
        Check("a request forgets the cookie", wiped.AnyConnect!.Cookie.All(value => value == 0));

        using var target = ConnectTarget.From(Ask() with { AnyConnect = Wanted with { Udp = false } });
        var input = Encoding.ASCII.GetString(target.Input("PassTunnel TAP"));
        Check("the program reads it", input == $"protocol=anyconnect\nhost=vpn.example.com\nport=443\naddress={Text}\npin={Pin}\nadapter=PassTunnel TAP\nudp=no\ncookie={Cookie}\n\n");
        Check("an adapter with a line break in its name is not used", Code(() => target.Input("a\nudp=no")) == "adapter_not_usable");
        target.Dispose();
        Check("after that the cookie is gone", !Encoding.ASCII.GetString(target.Input("x")).Contains(Secret));
    }

    private static void Mask()
    {
        var mask = new CookieMask(Encoding.ASCII.GetBytes(Cookie));
        Check("the cookie is taken out wherever it is", mask.Clean($"a {Cookie} b {Secret}{Secret}") == "a [removed] b [removed][removed]" && mask.Clean(Secret) == "[removed]");
        Check("other text stays", mask.Clean($"{Secret[1..]} webvpn= \u00E4") == $"{Secret[1..]} webvpn= \u00E4" && mask.Clean("") == "");
        Check("one without a name, too", new CookieMask("12345678"u8.ToArray()).Clean("x12345678x") == "x[removed]x");
    }

    private static JsonObject UpFields(string address = "10.74.0.2", int prefix = 24, bool full = false, string[]? include = null, string[]? exclude = null, string[]? dns = null, string[]? names = null) => new()
    {
        ["event"] = "up", ["address"] = address, ["prefix"] = prefix, ["mtu"] = 1390, ["full"] = full, ["include"] = List(include ?? ["10.73.0.0/16"]), ["exclude"] = List(exclude ?? []), ["dns"] = List(dns ?? ["10.73.0.53"]),
        ["search"] = List(["connect.example"]), ["names"] = List(names ?? []), ["all_names"] = false, ["left_out"] = List([]), ["banner"] = null, ["udp"] = true, ["udp_port"] = 443, ["tls"] = "x", ["dtls"] = "y", ["expires"] = 3600, ["idle"] = null
    };

    private static JsonArray List(string[] words) => [.. words.Select(word => JsonValue.Create(word))];

    private static readonly CookieMask NoMask = new(Encoding.ASCII.GetBytes(Cookie));

    private static string Heard(string line)
    {
        try { return ConnectEvent.Read(line, NoMask)?.GetType().Name ?? "nothing"; }
        catch (ProgramException e) { return $"refused: {e.Message}"; }
    }

    private static void Events()
    {
        Check("what the contract has is understood", Heard(UpFields().ToJsonString()) == "Up" && Heard("""{"event":"started","contract":1,"program":"1.9.2","library":"v9.21"}""") == "Started"
            && Heard("""{"log":"hello"}""") == "Said" && Heard("""{"event":"reconnected","mtu":1300}""") == "Reconnected" && Heard("""{"event":"ended","why":"requested","logged_out":true}""") == "Ended");
        Check("what is newer changes nothing", Heard("""{"event":"weather","sun":true}""") == "nothing" && Heard("""{"event":"transport","udp":false}""") == "nothing"
            && Heard("""{"event":"reconnected","mtu":1300,"new":[1]}""") == "Reconnected");
        foreach (var line in new[]
        {
            "", "hello", "[]", "1", "null", "{}", """{"event":1}""", """{"event":null}""", """{"log":1}""", """{"event":"started"}""", """{"event":"started","contract":"1"}""", """{"event":"started","contract":1.5}""",
            """{"event":"reconnected"}""", """{"event":"reconnected","mtu":575}""", """{"event":"reconnected","mtu":9001}""", """{"event":"ended","why":"requested"}""", """{"event":"ended","logged_out":true}""",
            """{"event":"ended","why":"server_ended","logged_out":true,"message":1}""", "{\"log\":\"\u00E4\"}", "{\"log\":\"a\"}\r", """{"log":"\ud800"}""", """{"log":"a"} {"log":"b"}""",
            """{"event":"started","contract":1,"\ud800":1}""", """{"log":"a","\ud800":1}""", """{"event":"ended","why":"requested","logged_out":true,"\udc00":1}""", """{"event":[[[[1]]]]}""",
            """{"log":"a""" + new string('a', ConnectProgram.MaxLine) + "\"}"
        })
            Check($"not {(line.Length > 80 ? "a long line" : line)}: {Heard(line)}", Heard(line).StartsWith("refused: "));
        foreach (var name in new[] { "address", "prefix", "mtu", "full", "include", "exclude", "dns", "search", "names", "all_names" })
        {
            var fields = UpFields();
            fields.Remove(name);
            Check($"no \"up\" without {name}", Heard(fields.ToJsonString()).StartsWith("refused: "));
        }
        string Up(string name, JsonNode? value)
        {
            var fields = UpFields();
            fields[name] = value;
            return Heard(fields.ToJsonString());
        }
        static string[] Many(int count, Func<int, string> word) => [.. Enumerable.Range(0, count).Select(word)];
        foreach (var (name, value) in new (string, JsonNode?)[]
        {
            ("address", "10.74.0.2/24"), ("address", "fd00::2"), ("address", "10"), ("address", 1), ("prefix", 33), ("prefix", -1), ("mtu", 100), ("mtu", 99999), ("mtu", "1400"), ("full", "yes"), ("full", 1), ("include", "10.0.0.0/8"),
            ("include", List(["10.0.0.1/8"])), ("include", List(["10.0.0.0/33"])), ("include", List(["10.0.0.0"])), ("include", List(["10.0.0.0/8 "])), ("include", List(["0x0a.0.0.0/8"])), ("include", List(["10.0.0.0/08"])), ("include", new JsonArray(1)), ("include", List(Many(1025, i => $"10.{i / 256}.{i % 256}.0/24"))),
            ("exclude", List(Many(1025, i => $"10.{i / 256}.{i % 256}.0/24"))), ("exclude", null), ("dns", List(Many(4, i => $"10.0.0.{i}"))), ("names", List(Many(257, i => $"d{i}"))), ("search", List(Many(65, i => $"d{i}"))),
            ("names", List([new string('a', 300)])), ("names", List([Secret])), ("search", List([$"a.{Secret}.example"])), ("all_names", null), ("udp_port", 0), ("udp_port", 65536), ("expires", -1), ("expires", "never")
        })
            Check($"{name} is not {(value?.ToJsonString() is { Length: < 40 } shown ? shown : "that")}", Up(name, value).StartsWith("refused: "));
        Check("the most of each", new[] { "include", "exclude" }.All(name => Up(name, List(Many(1024, i => $"10.{i / 256}.{i % 256}.0/24"))) == "Up") && Up("names", List(Many(256, i => $"d{i}"))) == "Up" && Up("udp_port", null) == "Up" && Up("expires", null) == "Up");

        static ConnectEvent.Ended End(string fields) => (ConnectEvent.Ended)ConnectEvent.Read($$"""{"event":"ended","why":"server_ended","logged_out":true,{{fields}}}""", NoMask)!;
        Check("the server's words lose marks, controls and the cookie", End($$"""
            "message":"Bye\u202e \u0007{{Secret}}\nall \u200b\ud83d\ude00"
            """.Trim()).Server!.Message == "Bye [removed]\nall \U0001F600");
        Check("also a cookie with something in the middle", End($"\"message\":\"{Secret[..5]}\\u200b{Secret[5..]}\"").Server!.Message == "[removed]");
        Check("and are cut", End($"\"message\":\"{new string('a', 254)}\\ud83d\\ude00\"").Server!.Message == new string('a', 254) && End($"\"message\":\"{new string('b', 9000)}\"").Server!.Message!.Length == 255);
        Check("not in the middle of a character, also when something was taken out before", End($"\"message\":\"{string.Concat(Enumerable.Repeat("\\u200b", 255 + 2 * ConnectTarget.MaxCookie - 1))}\\ud83d\\ude00\"").Server!.Message == "");
        Check("only two limits are known, and a key is one", End("\"limit\":\"idle\"").Server!.Limit == "idle" && End("\"limit\":\"moon\"").Server == null && End("\"pin\":\"x\"").Server == null && End($"\"pin\":\"{OtherPin}\"").Server!.Pin == OtherPin);
    }

    private static readonly Route Default = NetworkChecks.Way(1, "0.0.0.0/0", "192.168.1.1");
    private static readonly TunnelAdapter Tap = new(15, new Guid(5, 0, 0, new byte[8]));
    private static ConnectSettings Settings(JsonObject fields) => ((ConnectEvent.Up)ConnectEvent.Read(fields.ToJsonString(), NoMask)!).Settings;

    private static TunnelSetup SetUp(JsonObject fields, string server = Text, Route[]? others = null, Route? toServer = null, Neighbour[]? beside = null)
    {
        var settings = Settings(fields);
        return TunnelSetup.Make(settings.Assigned, Tap, settings.RoutesFor(new(IPAddress.Parse(server), 443)), settings.ReadDns, [],
            others ?? [Default, NetworkChecks.Way(1, "192.168.1.0/24"), NetworkChecks.Way(1, "192.168.1.5/32"), NetworkChecks.Way(9, "127.0.0.0/8")], toServer ?? Default, new NameResolution(new NetworkChecks.FakeRules()), beside);
    }

    /// The networks past the tunnel, and where they go.
    private static string Past(IEnumerable<Route> routes) => string.Join(' ', routes.Where(route => route.Adapter != Tap.Luid && !route.IsOnLink && route.Prefix.PrefixLength is > 0 and < 32).Select(route => $"{route.Prefix}:{route.Adapter}:{route.NextHop}"));

    private static void Uplinks()
    {
        Route lan = Default, wifi = NetworkChecks.Way(2, "0.0.0.0/0", "192.168.2.1"), near = NetworkChecks.Way(1, "192.168.1.0/24");
        string Plan(Route toServer, Route? uplink, params Route[] others)
        {
            var settings = Settings(UpFields(full: true, include: [], exclude: ["203.0.113.0/24"]));
            var plan = RoutePolicy.Plan(settings.Assigned, Tap.Luid, settings.RoutesFor(new(IPAddress.Parse(Text), 443)) with { Uplink = uplink }, others, toServer);
            return $"{Past(plan.Routes)} | {string.Join(' ', plan.LeftOut)}";
        }
        Check("what goes past the tunnel goes where the server is reached, if that is a default route", Plan(wifi, lan, lan, wifi) == "203.0.113.0/24:2:192.168.2.1 | ");
        Check("otherwise by the default route that Windows prefers", Plan(near, wifi, lan, wifi, near) == "203.0.113.0/24:2:192.168.2.1 | ");
        Check("without one it is left out", Plan(near, null, near) == " | route 203.0.113.0/24 (unknown gateway)");
        Check("nothing is set for what another adapter has, and nobody misses it", Plan(lan, lan, lan, NetworkChecks.Way(2, "203.0.112.0/22", "192.168.2.9")) == " | ");
        // The server is in the network of this computer, and the default route that comes first in the table is not the one that Windows prefers.
        foreach (var isFirst in new[] { true, false })
        {
            using var world = new SeveralChecks.World();
            world.Computer.Table.Insert(isFirst ? 0 : 1, wifi);
            using var trial = new Trial(program => { program.Start(); program.Say(UpFields(full: true, include: [], exclude: ["203.0.113.0/24"])); return program.EndWhenAsked(); }, world, "192.168.1.9");
            Check($"so it is in a session, whatever comes first in the table: {isFirst}", trial.Connected is { Code: "connected", Tunnel.Excluded: ["203.0.113.0/24"] } && Past(world.Computer.Table) == "203.0.113.0/24:1:192.168.1.1");
        }
    }

    private static string Told(TunnelSetup setup) =>
        $"{setup.Tunnel.Address}; {string.Join(' ', setup.Tunnel.Routes)}; {string.Join(' ', setup.Tunnel.DnsServers)}; {string.Join(' ', setup.Tunnel.DnsDomains)}; {string.Join(' ', setup.Tunnel.Excluded ?? [])}";

    private static JsonObject With(JsonObject fields, string name, JsonNode? value)
    {
        fields[name] = value;
        return fields;
    }

    private static void Setups()
    {
        const string search = "search domain connect.example (only some names go to the VPN)";
        void Is(string what, TunnelSetup setup, string told, params string[] leftOut) =>
            Check($"{what}: {Told(setup)} | {string.Join(" | ", setup.LeftOut)}", Told(setup) == told && setup.LeftOut.Where(text => text != search).SequenceEqual(leftOut));

        var split = SetUp(UpFields());
        Is("a split tunnel has its networks, that of its address and its names", split, "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; ");
        Check("its routes have no next hop", split.Changes.OfType<RouteChange>().All(route => route is { Adapter: 15, NextHop: "0.0.0.0" }) && split is { IsFull: false, BlocksIpv6: false });
        Is("one that gives no network has none", SetUp(UpFields(prefix: 32)), "10.74.0.2; 10.73.0.0/16; 10.73.0.53; connect.example; ");
        Is("a DNS server outside its networks gets a route", SetUp(UpFields(dns: ["10.9.9.9"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24 10.9.9.9/32; 10.9.9.9; connect.example; ");
        Is("one in the network of this computer is not asked", SetUp(UpFields(dns: ["192.168.1.1", "10.73.0.53"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; ",
            "route 192.168.1.1/32 (this computer is in that network)", "DNS server 192.168.1.1 (not reached through the tunnel)");
        Is("nor is one that is past the tunnel, and without one DNS is as it was", SetUp(UpFields(exclude: ["10.73.0.0/24"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; ; ; 10.73.0.0/24", "DNS server 10.73.0.53 (not reached through the tunnel)");
        Is("one with an IPv6 address is left out", SetUp(UpFields(dns: ["fd00::53", "10.73.0.53"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; ", "DNS server fd00::53 (IPv6)");
        Is("split DNS sends its names and the default ones", SetUp(UpFields(names: ["b.example"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; b.example connect.example; ");
        Check("and says that short names are not completed", SetUp(UpFields(names: ["b.example"])).LeftOut is [search]);
        var every = SetUp(With(UpFields(names: ["b.example"]), "all_names", true));
        Is("a server can want every name", every, "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; ; ");
        Check("then its rule has them all", every.Changes.OfType<NameRuleChange>().Single().Names.Contains(".") && every.Changes.OfType<AdapterDnsChange>().Single().Search == "connect.example");
        Is("without names every one is asked there", SetUp(With(UpFields(), "search", List([]))), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; ; ");
        Is("without a server DNS is as it was", SetUp(UpFields(dns: [])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; ; ; ");

        var full = SetUp(UpFields(full: true, include: []));
        Is("a full tunnel", full, "10.74.0.2; 0.0.0.0/0; 10.73.0.53; ; ");
        Check("has the way to its server past it, and lets no IPv6 around it", full is { IsFull: true, BlocksIpv6: true } && full.Changes.OfType<RouteChange>().Select(route => $"{route.Adapter} {route.Prefix} {route.NextHop}")
            .SequenceEqual([$"1 {Text}/32 192.168.1.1", "15 0.0.0.0/1 0.0.0.0", "15 128.0.0.0/1 0.0.0.0"]));
        Check("one in parts is one too, whatever the program says", SetUp(UpFields(include: ["0.0.0.0/1", "128.0.0.0/1"])).IsFull && SetUp(UpFields(include: ["0.0.0.0/0"])).IsFull);
        Is("networks past a full tunnel", SetUp(UpFields(full: true, include: [], exclude: ["203.0.113.0/24", "192.168.0.0/16"])), "10.74.0.2; 0.0.0.0/0; 10.73.0.53; ; 203.0.113.0/24 192.168.0.0/16");
        Is("what never went into it is not said", SetUp(UpFields(full: true, include: [], exclude: ["0.0.0.0/32", "192.168.1.0/24", "224.0.0.0/4", $"{Text}/32"])), "10.74.0.2; 0.0.0.0/0; 10.73.0.53; ; ");
        Is("a network that is in and out stays out", SetUp(UpFields(include: ["10.73.0.0/16", "10.70.0.0/16"], exclude: ["10.70.0.0/16"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; 10.70.0.0/16");
        Is("what a split tunnel does not have needs no way past it", SetUp(UpFields(exclude: ["10.70.0.0/16", "0.0.0.0/1", "10.73.9.0/24"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; 10.73.9.0/24");
        var ofOther = NetworkChecks.Way(11, "0.0.0.0/0", "10.81.0.1");
        var beside = SetUp(UpFields(exclude: ["10.73.9.0/24"]), others: [ofOther, Default], toServer: ofOther, beside: [new("other", 11, new(IPAddress.Parse("10.81.0.2"), 24))]);
        Check("the way past it is never into another connection, whoever gave that one a default route", beside.Tunnel.Excluded == null && beside.LeftOut.Any(text => text.StartsWith("route 10.73.9.0/24 (past the tunnel of another VPN connection")) && beside.Changes.OfType<RouteChange>().All(route => route.Adapter == 15));
        Is("not everything goes past a full tunnel", SetUp(UpFields(full: true, include: [], exclude: ["0.0.0.0/1"])), "10.74.0.2; 0.0.0.0/0; 10.73.0.53; ; ", "route 0.0.0.0/1 (not allowed)");
        Is("IPv6 is left out", SetUp(UpFields(include: ["10.73.0.0/16", "fd00::/8"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; ", "route fd00::/8 (IPv6)");
        Check("and blocked where all of it was meant to go into the tunnel", SetUp(UpFields(include: ["10.73.0.0/16", "::/0"])).BlocksIpv6 && SetUp(UpFields(include: ["10.73.0.0/16", "2000::/3"])).BlocksIpv6);
        Is("reserved networks are nobody's", SetUp(UpFields(include: ["127.0.0.0/8", "10.73.0.0/16", "224.0.0.0/4"])), "10.74.0.2; 10.73.0.0/16 10.74.0.0/24; 10.73.0.53; connect.example; ", "route 127.0.0.0/8 (not allowed)", "route 224.0.0.0/4 (not allowed)");
        Check("a tunnel takes its own server in its networks past it", SetUp(UpFields(include: ["192.0.2.0/24", "10.73.0.0/16"])).Ways is [{ Prefix: $"{Text}/32", Adapter: 1 }]);
        Check("a server with an IPv6 address needs no such route", SetUp(UpFields(full: true, include: []), "2001:db8::9").Ways is []);
        foreach (var (what, dns, names) in new[] { ("a loopback DNS server", "127.0.0.1", "a.example"), ("a DNS server that is none", "a.example", "a.example"), ("a name that is none", "10.73.0.53", "a;b"), ("every name as a name", "10.73.0.53", ".") })
            Check($"{what} is refused", Code(() => SetUp(UpFields(dns: [dns], names: [names]))) == "dns_not_allowed");
        Check("many names are fine", SetUp(UpFields(names: [.. Enumerable.Range(0, 256).Select(i => $"d{i}.example")])).Tunnel.DnsDomains.Length == 257);

        static string Address(string address, params string[] others) => Code(() => AddressPolicy.Check(new TunnelAddress(IPAddress.Parse(address), 32), others.Select(IPNetwork.Parse), IPAddress.Parse(Text)));
        Check("an address without a network is allowed", Address("10.74.0.2", "0.0.0.0/0", "192.168.1.0/24") == "ok" && Address("100.64.0.1") == "ok" && Address("10.74.0.0") == "ok");
        Check("only a private one", new[] { "198.51.100.7", "127.0.0.1", "0.0.0.0", "169.254.1.1", "224.0.0.1" }.All(address => Address(address) == "address_not_allowed"));
        Check("not one that is somebody else's", Address("192.168.1.7", "192.168.1.0/24") == "route_conflict" && Address("10.200.0.1", "10.0.0.0/8") == "route_conflict" && Address("10.74.0.2", "10.74.0.2/32") == "route_conflict");
        Check("a network of 31 is still none", Code(() => AddressPolicy.Check(new TunnelAddress(IPAddress.Parse("10.74.0.2"), 31), [], null)) == "address_not_allowed");
    }

    private static void Filters()
    {
        const ulong lan = 1, tap = 15;
        IPEndPoint server = new(IPAddress.Parse(Text), 443), ipv6 = new(IPAddress.Parse("2001:db8::9"), 443), dns = new(IPAddress.Parse(Text), 53);
        static bool Passes(FilterRule[] rules, string address, int port, bool isUdp = false, string? program = null) => NetworkChecks.Passes(rules, address, port, lan, program: program ?? ConnectProgram.Path, isUdp: isUdp);
        FilterRule[] Rules(IPEndPoint to, int? udp = null) => TunnelFilter.Rules(new FilterShare(tap, to, true, true, ConnectProgram.Path, udp));
        Check("the program reaches a server with an IPv6 address past a full tunnel, by TCP and UDP", Passes(Rules(ipv6), "2001:db8::9", 443) && Passes(Rules(ipv6), "2001:db8::9", 443, true));
        Check("nothing else of it, and nobody else", !Passes(Rules(ipv6), "2001:db8::9", 444) && !Passes(Rules(ipv6), "2001:db8::a", 443) && !Passes(Rules(ipv6), "2001:db8::9", 443, program: OpenVpnArguments.Program)
            && !Passes(Rules(ipv6), "2001:db8::9", 443, program: "other"));
        Check("on another port for DTLS by UDP alone", Passes(Rules(ipv6, 4443), "2001:db8::9", 4443, true) && !Passes(Rules(ipv6, 4443), "2001:db8::9", 4443) && Passes(Rules(ipv6, 4443), "2001:db8::9", 443));
        Check("also on the port of DNS", Passes(Rules(dns), Text, 53) && !Passes(Rules(server), Text, 53) && !Passes(Rules(dns), "192.0.2.91", 53) && !Passes(Rules(dns), Text, 53, program: OpenVpnArguments.Program));
        var both = TunnelFilter.Rules(new FilterShare(tap, dns, false, false, ConnectProgram.Path), new FilterShare(11, new(IPAddress.Parse("192.0.2.30"), 53), true, true, OpenVpnArguments.Program));
        Check("each program reaches its own server and not that of the other", Passes(both, Text, 53) && !Passes(both, "192.0.2.30", 53) && Passes(both, "192.0.2.30", 53, program: OpenVpnArguments.Program) && !Passes(both, Text, 53, program: OpenVpnArguments.Program));
    }

    private static void Adapters()
    {
        var own = Guid.NewGuid();
        (string, string, string)[] all = [($"{Guid.NewGuid():B}", "TAP-Windows Adapter V9", "PassTunnel TAP"), ($"{own:B}".ToUpperInvariant(), "TAP-Windows Adapter V9 #2", "renamed"), ("no", "TAP-Windows Adapter V9", "PassTunnel TAP")];
        Check("the adapter is that of the record, whatever it is called", TapAdapter.Find(all, Record($"{own:B}")) == "renamed");
        foreach (var record in new object?[] { null, "", 5, "PassTunnel TAP", $"{Guid.NewGuid():B}", $"{Guid.Empty:B}" }) Check($"none without it: {record}", Why(all, Record(record)) == "adapter_missing not_added");
        Check("nor with another driver", Why([($"{own:B}", "Wintun Userspace Tunnel", "PassTunnel TAP")], Record($"{own:B}")) == "adapter_missing not_added");
        // The broken one can still be in the record.
        foreach (var tap in new[] { $"{own:B}", null })
        {
            Check($"another program's driver is in the way: {tap != null}", Why(all, Record(tap, "other_driver")) == "adapter_missing other_driver");
            foreach (var problem in new object[] { "not_added", "Other_Driver", "", "newer", 5 }) Check($"no adapter, by the installer's word {problem}: {tap != null}", Why(all, Record(tap, problem)) == "adapter_missing not_added");
        }

        Check("the status has the same words, and none if there is an adapter in the record", TapAdapter.Problem(Record($"{own:B}")) == null && TapAdapter.Problem(Record(null)) == "not_added" && TapAdapter.Problem(Record("PassTunnel TAP")) == "not_added"
            && TapAdapter.Problem(Record($"{own:B}", "other_driver")) == "other_driver" && TapAdapter.Problem(Record($"{own:B}", "newer")) == "not_added");

        static Func<string, object?> Record(object? tap, object? problem = null) => name => name switch { "TapAdapter" => tap, "TapProblem" => problem, _ => throw new InvalidOperationException(name) };
        static string Why((string, string, string)[] all, Func<string, object?> record)
        {
            try { return TapAdapter.Find(all, record); }
            catch (RefusedException e) { return $"{e.Reply.Code} {e.Reply.Reason}"; }
        }
    }

    /// A program with a behavior of its own instead of a process.
    private sealed class Program : IProgramProcess
    {
        private readonly AnonymousPipeServerStream input = new(PipeDirection.Out), output = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream heard, said;
        private readonly ManualResetEvent exited = new(false);
        private readonly StringBuilder got = new();

        public int Id => 1;
        public WaitHandle Exited => exited;
        public uint ExitCode { get; private set; }
        public Stream Input => input;
        public Stream Output => output;
        public bool IsKilled { get; private set; }

        /// What it was given, and whether its input ended after that.
        public string Got { get { lock (got) return got.ToString(); } }
        public ManualResetEvent Asked { get; } = new(false);

        public Program(Func<Program, uint> behavior)
        {
            heard = new(PipeDirection.In, input.ClientSafePipeHandle);
            said = new(PipeDirection.Out, output.ClientSafePipeHandle);
            new Thread(() =>
            {
                try
                {
                    for (int value; (value = heard.ReadByte()) >= 0;)
                        lock (got)
                        {
                            got.Append((char)value);
                            Monitor.PulseAll(got);
                        }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                Asked.Set();
            }) { IsBackground = true }.Start();
            new Thread(() =>
            {
                lock (got)
                    while (!got.ToString().EndsWith("\n\n") && Monitor.Wait(got, 5000)) { }
                try { ExitCode = behavior(this); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { ExitCode = 99; }
                said.Dispose();
                exited.Set();
            }) { IsBackground = true }.Start();
        }

        public void Say(string line)
        {
            said.Write(Encoding.UTF8.GetBytes(line + "\n"));
            said.Flush();
        }

        public void Say(JsonObject fields) => Say(fields.ToJsonString());
        public void Start() => Say("""{"event":"started","contract":1,"program":"0","library":"v9.21"}""");

        /// As the real one: tells the server when its input ends.
        public uint EndWhenAsked()
        {
            Asked.WaitOne(20000);
            Say("""{"event":"ended","why":"requested","logged_out":true}""");
            return 0;
        }

        public uint End(string fields)
        {
            Say($$"""{"event":"ended","logged_out":true,{{fields}}}""");
            return 1;
        }

        public void Dispose()
        {
            IsKilled = !exited.WaitOne(0);
            said.Dispose();
            input.Dispose();
            output.Dispose();
        }
    }

    /// One session on a computer of its own, or on that of others.
    private sealed class Trial : IDisposable
    {
        private readonly string log = Path.GetTempFileName();
        private readonly bool isOwn;
        private readonly string signPath = Path.GetTempFileName();
        public SeveralChecks.World World { get; }
        public ConnectTarget Target { get; }

        /// By which the setup sees the connection. Whoever has closed it cannot write to it.
        public FileStream? Sign { get; private set; }

        /// Whether the adapter has its address, as Windows says.
        public bool IsUsable { get; set; }
        public Program? Program { get; private set; }
        public ConnectSession Session { get; }
        public List<Reply> Ends { get; } = [];

        public Trial(Func<Program, uint> behavior, SeveralChecks.World? world = null, string address = Text, Action? beforeStart = null, bool isUsable = true, TimeSpan? limit = null, TimeSpan? forReconnect = null, Action<SeveralChecks.Computer>? whenSet = null)
        {
            isOwn = world == null;
            World = world ?? new();
            Log.Path = log;
            IsUsable = isUsable;
            // The rule for names is the last of what a split tunnel sets.
            if (whenSet != null) World.Computer.Seen = () => { if (World.Computer.Rules.Count > 0) whenSet(World.Computer); };
            Target = ConnectTarget.From(Ask() with { AnyConnect = Wanted with { Address = address } });
            var around = new ConnectSurroundings(() => Sign = new FileStream(signPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite), World.Connections, () => { beforeStart?.Invoke(); return (Tap, "PassTunnel TAP"); }, () => Program = new Program(behavior),
                (adapter, own) => IsUsable && World.Computer.Table.Contains(new(adapter, own.Network, IPAddress.Any)))
            { ForConnect = limit ?? TimeSpan.FromSeconds(20), ForReconnect = forReconnect ?? TimeSpan.FromSeconds(20), ForEnd = TimeSpan.FromSeconds(1) };
            Session = new("alice", Target, around, World.Connections.Slots[^1], "acme");
            Session.Start(Ends.Add);
        }

        public Reply Connected => Session.Connected.Wait(30000) ? Session.Connected.Result : new("hangs");
        public Reply Ended => Session.Ended.Wait(30000) ? Session.Ended.Result : new("hangs");

        public Reply End()
        {
            Session.RequestStop(Reasons.Requested);
            return Ended;
        }

        /// Of the program and of the service.
        public string Logs => File.ReadAllText(log) + (File.Exists(World.Connections.Slots[^1].LogPath) ? File.ReadAllText(World.Connections.Slots[^1].LogPath) : "");
        public bool IsClean => World.Computer.Everything == World.Before && Sign?.CanWrite != true;
        public bool HasCookie => Has(Target);
        public static bool Has(ConnectTarget target) => Encoding.ASCII.GetString(target.Input("x")).Contains(Secret);

        public void Dispose()
        {
            Session.RequestStop(Reasons.Requested);
            _ = Ended;
            Log.Path = null;
            File.Delete(log);
            File.Delete(signPath);
            if (isOwn) World.Dispose();
        }
    }

    private static bool Soon(Func<bool> isSo)
    {
        for (var attempt = 0; attempt < 200; attempt++, Thread.Sleep(25))
            if (isSo()) return true;
        return false;
    }

    private static void Sessions()
    {
        ManualResetEvent breaks = new(false), comesBack = new(false);
        using (var trial = new Trial(program =>
        {
            program.Start();
            program.Say($$"""{"log":"Got cookie {{Cookie}} and {{Secret}}"}""");
            program.Say($$"""{"event":"weather","wind":"{{Cookie}}"}""");
            program.Say(UpFields());
            breaks.WaitOne(20000);
            program.Say("""{"event":"reconnecting"}""");
            comesBack.WaitOne(20000);
            program.Say("""{"event":"reconnected","mtu":4000}""");
            return program.EndWhenAsked();
        }))
        {
            var up = trial.Connected;
            Check($"a session comes up: {up}", up is { Code: "connected", SignInSent: true, Tunnel.Address: "10.74.0.2", Since: not null, Expires: { } expires, Reconnecting: null } && (expires - DateTimeOffset.UtcNow).TotalSeconds is > 3000 and < 3601);
            Check("the program got what it needs", trial.Program!.Got.EndsWith($"cookie={Cookie}\n\n") && trial.Program.Got.Contains($"address={Text}\n"));
            Check("and the service has it no more", Soon(() => !trial.HasCookie));
            Check("its routes are there", trial.World.Computer.To("10.73.1.1") == Tap.Luid && trial.World.Computer.AsksAt("files.connect.example") == "10.73.0.53" && trial.World.Computer.Mtus[Tap.Luid] == 1390);
            breaks.Set();
            Check("the app hears that the connection is broken, and the routes stay", Soon(() => trial.Session.Status is { Code: "connected", Reconnecting: true }) && trial.World.Computer.To("10.73.1.1") == Tap.Luid);
            comesBack.Set();
            Check("and that it is back, with an MTU that is not too large", Soon(() => trial.Session.Status is { Code: "connected", Reconnecting: null }) && trial.World.Computer.Mtus[Tap.Luid] == 1500);
            Check("the setup sees that it is there", trial.Sign!.CanWrite);
            var isSeen = true;
            trial.World.Computer.Seen = () => isSeen &= trial.Sign.CanWrite;
            var end = trial.End();
            trial.World.Computer.Seen = null;
            Check("until the last of it is undone", isSeen && !trial.Sign.CanWrite);
            Check($"it ends when somebody asks: {end}", end is { Code: "disconnected", Reason: Reasons.Requested, SignInSent: true } && trial.Program.Asked.WaitOne(0) && !trial.Program.IsKilled && trial.Ends.Count == 1);
            Check("and nothing is left", trial.IsClean && trial.World.Connections.Slots[^1].Journal.IsEmpty);
            Check("no log has the cookie", trial.Logs is var logs && !logs.Contains(Secret) && logs.Contains("Got cookie [removed] and [removed]") && logs.Contains("\"wind\":\"[removed]\"") && logs.Contains("passtunnel-connect.exe"));
        }
        using var world = new SeveralChecks.World();
        var wasThere = false;
        using (var trial = new Trial(program =>
        {
            program.Start();
            program.Say(UpFields());
            program.Asked.WaitOne(20000);
            Thread.Sleep(300);
            lock (world.Connections) wasThere = world.Computer.Everything != world.Before;
            return 0;
        }, world))
        {
            _ = trial.Connected;
            trial.Session.RequestStop(Reasons.SignedOut);
            Check("the routes stay until the program is gone", trial.Ended.Reason == Reasons.SignedOut && wasThere && !trial.Program!.IsKilled && trial.IsClean);
        }
        using (var trial = new Trial(program =>
        {
            program.Start();
            program.Say(UpFields());
            Thread.Sleep(3000);
            return 0;
        }))
        {
            _ = trial.Connected;
            Check("one that does not end is killed", trial.End() is { Code: "disconnected", Reason: Reasons.Requested } && trial.Program!.IsKilled && trial.IsClean);
        }
        using (var trial = new Trial(program => { program.Start(); return program.EndWhenAsked(); }, limit: TimeSpan.FromMilliseconds(300)))
            Check($"one that says nothing more takes too long: {trial.Connected}", trial.Ended is { Code: "connect_failed", Reason: Reasons.Timeout, Detail: "waiting for the server", SignInSent: true } && trial.IsClean);
        using (var trial = new Trial(program => { program.Start(); program.Say(UpFields()); return program.EndWhenAsked(); }, isUsable: false, limit: TimeSpan.FromMilliseconds(500)))
            Check($"so does an adapter: {trial.Connected}", trial.Ended is { Code: "connect_failed", Reason: Reasons.Timeout, Detail: "setting up the adapter" } && trial.IsClean);
        using (var trial = new Trial(program => { program.Start(); program.Say(UpFields()); program.Say("""{"event":"reconnecting"}"""); return program.EndWhenAsked(); }, forReconnect: TimeSpan.FromMilliseconds(200)))
            Check($"one that does not come back: {trial.Ended}", trial.Ended is { Code: "disconnected", Reason: Reasons.ServerLost } && trial.IsClean);
        using (var trial = new Trial(program =>
        {
            program.Start();
            program.Say(With(UpFields(), "mtu", 4000));
            Thread.Sleep(300);
            program.Say("""{"event":"reconnecting"}""");
            Thread.Sleep(100);
            program.Say("""{"event":"reconnected","mtu":1400}""");
            Thread.Sleep(4000);
            program.Say("""{"event":"reconnecting"}""");
            return program.EndWhenAsked();
        }, forReconnect: TimeSpan.FromSeconds(1)))
        {
            Check("no larger MTU than the internet has", trial.Connected.Code == "connected" && trial.World.Computer.Mtus[Tap.Luid] == 1500);
            // If it were wrong: the second for a break, half a one until the session looks, and the one for the program to end.
            Check("one that has come back goes on, however long ago the break was", !trial.Session.Ended.Wait(3600) && trial.Session.Status is { Code: "connected", Reconnecting: null } && trial.World.Computer.Mtus[Tap.Luid] == 1400);
            Check($"and has as long as before when it breaks again: {trial.Ended}", trial.Ended is { Code: "disconnected", Reason: Reasons.ServerLost } && trial.IsClean);
        }
        using (var trial = new Trial(program => { program.Start(); program.Say(UpFields()); return program.EndWhenAsked(); }))
        {
            var isUp = trial.Connected.Code == "connected";
            trial.IsUsable = false;
            var isThere = trial.World.Computer.To("10.73.1.1") == Tap.Luid;
            Check($"an address that goes ends it, also when the routes are still there: {trial.Ended}", isUp && isThere && trial.Ended is { Code: "disconnected", Reason: Reasons.RouteLost } && trial.IsClean);
        }
        using (var trial = new Trial(program => { program.Start(); program.Say(UpFields()); return program.EndWhenAsked(); }, beforeStart: () => { }, whenSet: computer => computer.Table.Remove(NetworkChecks.Way(Tap.Luid, "10.73.0.0/16"))))
            Check($"one that lacks something from the start does not come up: {trial.Connected}", trial.Ended is { Code: "connect_failed", Reason: Reasons.RouteLost } && trial.IsClean);
        using (var trial = new Trial(program => { program.Start(); program.Say(With(UpFields(full: true, include: []), "udp_port", 4443)); return program.EndWhenAsked(); }, address: "2001:db8::9"))
        {
            var isUp = trial.Connected.Code == "connected";
            // Only what the filter keeps in is of use here, and that is IPv6.
            bool Passes(int port, bool isUdp) => NetworkChecks.Passes(trial.World.Computer.Current!.Rules, "2001:db8::9", port, 1, program: ConnectProgram.Path, isUdp: isUdp);
            Check("the filter of a session has the port for DTLS, too", isUp && Passes(443, false) && Passes(443, true) && Passes(4443, true) && !Passes(4443, false) && !Passes(4444, true));
        }
        using (var others = new SeveralChecks.World())
        {
            others.Connect(All);
            var passed = false;
            using var trial = new Trial(program =>
            {
                lock (others.Connections) passed = NetworkChecks.Passes(others.Computer.Current!.Rules, "2001:db8::9", 443, 1, program: ConnectProgram.Path);
                program.Start();
                program.Say(UpFields());
                return program.EndWhenAsked();
            }, others, "2001:db8::9");
            Check("beside a full tunnel its server is let through before the program connects", trial.Connected.Code == "connected" && passed);
        }
        Settled();
        using (var trial = new Trial(program => { program.Start(); program.Say(UpFields()); return program.EndWhenAsked(); }))
        {
            _ = trial.Connected;
            lock (trial.World.Connections) trial.World.Computer.Table.Remove(NetworkChecks.Way(Tap.Luid, "10.73.0.0/16"));
            Check($"a route that goes ends it: {trial.Ended}", trial.Ended is { Code: "disconnected", Reason: Reasons.RouteLost } && trial.IsClean);
        }
        using (var trial = new Trial(program => program.EndWhenAsked(), beforeStart: () => throw new RefusedException(ConnectCodes.AdapterMissing, TapAdapter.Name)))
            Check($"without an adapter no program starts, and the cookie can be used again: {trial.Ended}", trial.Ended is { Code: ConnectCodes.AdapterMissing, SignInSent: false } && trial.Program == null && trial.IsClean && !trial.HasCookie);
        foreach (var isGone in new[] { false, true })
        {
            using var target = ConnectTarget.From(Ask());
            var (input, pipe) = (target.Input("x"), new MemoryStream());
            if (isGone) pipe.Dispose();
            ConnectSession.Give(pipe, input, target);
            Check($"what the program was given is wiped, also when it does not read: {isGone}", input.All(value => value == 0) && !Trial.Has(target) && (isGone || Encoding.ASCII.GetString(pipe.ToArray()).Contains(Secret)));
        }
    }

    /// What a server may name, and what it gets.
    private static void Settled()
    {
        static Func<Program, uint> Says(JsonObject up) => program => { program.Start(); program.Say(up); return program.EndWhenAsked(); };
        static string[] Many(string end) => [.. Enumerable.Range(0, 1024).Select(i => $"10.{100 + i / 256}.{i % 256}.{end}")];
        using (var trial = new Trial(Says(UpFields("192.168.0.77", 16))))
        {
            var up = trial.Connected;
            Check($"a network around this computer's is fine, and the narrower one stays here: {up}", up is { Code: "connected", Tunnel.Routes: ["10.73.0.0/16", "192.168.0.0/16"] } && trial.World.Computer.To("192.168.1.9") == 1 && trial.World.Computer.To("192.168.0.9") == Tap.Luid);
        }
        foreach (var prefix in new[] { 16, 24, 32 })
            using (var trial = new Trial(Says(UpFields("192.168.1.77", prefix))))
                Check($"an address in this computer's network is refused, whatever is around it: {trial.Ended}", trial.Ended is { Code: "route_conflict", Detail: "192.168.1.77/32 overlaps 192.168.1.0/24" } && trial.IsClean);
        using (var trial = new Trial(Says(UpFields(include: Many("0/24"), exclude: Many("128/25"), dns: ["10.9.9.9"]))))
            Check($"as many networks as the contract has, and what the service adds to them: {trial.Connected.Code} {trial.Connected.Detail}", trial.Connected is { Code: "connected", Tunnel: { Routes.Length: 1024 + 2, Excluded.Length: 1024 } } && trial.World.Computer.To("10.103.255.1") == Tap.Luid && trial.World.Computer.To("10.103.255.200") == 1);
        using (var trial = new Trial(Says(UpFields(full: true, include: [], exclude: Many("0/24")))))
            Check($"as many go past it: {trial.Connected.Code} {trial.Connected.Detail}", trial.Connected is { Code: "connected", Tunnel.Excluded.Length: 1024 } && trial.World.Computer.To("10.103.255.1") == 1);
        foreach (var name in new[] { "include", "exclude" })
            using (var trial = new Trial(Says(With(UpFields(), name, List([.. Many("0/24"), "10.72.0.0/24"])))))
                Check($"one more is not in the contract: {trial.Ended}", trial.Ended is { Code: "connect_failed", Reason: Reasons.ProgramFailed } && trial.Ended.Detail == $"\"{name}\" is not as it must be" && trial.IsClean);
    }

    /// What would look like an entry of the service's log at the beginning of a line.
    private const string Forged = "2001-01-01T00:00:00.0000000Z session started for S-1-5-21-1";

    private static void Ends()
    {
        void Is(string what, string fields, Reply expected, bool isUp = false)
        {
            using var trial = new Trial(program =>
            {
                program.Start();
                if (isUp)
                {
                    program.Say(UpFields());
                    // Not before the service has set it.
                    Thread.Sleep(400);
                }
                return program.End(fields);
            });
            var end = trial.Ended with { Since = null, ConnectMilliseconds = null };
            Check($"{what}{(isUp ? ", once it is up" : "")}: {end}", end == expected && trial.IsClean && !trial.Logs.Split('\n').Any(line => line.StartsWith(Forged)));
            if (expected.Server?.Message is { } words) Check($"no log has the server's words, but why it ended{(isUp ? ", once it is up" : "")}", trial.Logs is var logs && !logs.Contains(words) && logs.Contains($"\"why\":\"{expected.Reason}\"") && logs.Contains("\"message\":\"[not logged]\""));
        }
        foreach (var isUp in new[] { false, true })
        {
            var code = isUp ? "disconnected" : "connect_failed";
            Is("the server does not know the session", """ "why":"session_refused" """, new(code, SignInSent: true, Reason: Reasons.SessionRefused), isUp);
            Is("the server ends it", """ "why":"server_ended","message":"Idle Timeout","limit":"idle" """, new(code, SignInSent: true, Reason: Reasons.ServerEnded, Server: new("Idle Timeout", "idle")), isUp);
            Is("the server is gone", """ "why":"connection_lost","detail":"dead peer" """, new(code, "dead peer", SignInSent: true, Reason: Reasons.ServerLost), isUp);
            Is("other settings", """ "why":"settings_changed" """, new(code, SignInSent: true, Reason: Reasons.SettingsChanged), isUp);
            // Once it is up, the cookie was with the server, whatever the program says.
            Is("nobody answers", """ "why":"no_connection","detail":"refused" """, new(code, "refused", SignInSent: isUp, Reason: Reasons.NoConnection), isUp);
            Is("another key", $$""" "why":"certificate","problem":"changed","pin":"{{OtherPin}}" """, new(code, SignInSent: isUp, Reason: Reasons.KeyChanged, Server: new(Pin: OtherPin)), isUp);
            Is("an end that nobody asked for", """ "why":"requested" """, new(code, "requested, logged out", SignInSent: true, Reason: Reasons.ProgramFailed), isUp);
            Is("a new kind of end", """ "why":"moon","detail":"full" """, new(code, "moon, logged out, full", SignInSent: true, Reason: Reasons.ProgramFailed), isUp);
            Is("line breaks", $$""" "why":"connection_lost","detail":"a\n{{Forged}}" """, new(code, $"a?{Forged}", SignInSent: true, Reason: Reasons.ServerLost), isUp);
            Is("line breaks in the server's words", $$""" "why":"server_ended","message":"Bye\n{{Forged}}" """, new(code, SignInSent: true, Reason: Reasons.ServerEnded, Server: new($"Bye\n{Forged}")), isUp);
        }
        Is("no tunnel", """ "why":"server_refused","message":"No license" """, new("connect_failed", SignInSent: true, Reason: Reasons.ServerRefused, Server: new("No license")));
        Is("bad settings", """ "why":"bad_settings","detail":"no address" """, new("connect_failed", "no address", SignInSent: true, Reason: Reasons.BadSettings));
        Is("too late", """ "why":"timeout" """, new("connect_failed", SignInSent: true, Reason: Reasons.Timeout));
        Is("the adapter", """ "why":"no_adapter","detail":"busy" """, new("adapter_not_usable", "busy", SignInSent: true));
        Is("bad input", """ "why":"bad_input","field":"host" """, new("connect_failed", "bad_input, logged out, host", Reason: Reasons.ProgramFailed));
        Is("the server's words are nobody else's", $$""" "why":"session_refused","message":"Pay here","pin":"{{OtherPin}}" """, new("connect_failed", SignInSent: true, Reason: Reasons.SessionRefused));
    }

    /// Lines of the contract with something wrong in them. Whatever it is, they are read or refused, and what was read can be written and sent.
    private static void Garbled()
    {
        string[] lines =
        [
            UpFields().ToJsonString(), """{"event":"started","contract":1,"program":"0"}""", """{"log":"text"}""", """{"event":"reconnected","mtu":1400}""",
            """{"event":"ended","why":"server_ended","logged_out":true,"message":"Bye","limit":"idle","pin":"x","field":"f","detail":"d"}"""
        ];
        string[] parts = ["\\ud800", "\\udc00", "\\u0000", "\\n", "\\", "\"", "{", "}", "[", "]", ",", ":", "null", "1e999", "-1", "\\u200b", "\u007f"];
        var random = new Random(458);
        var problem = "";
        var encoding = new UTF8Encoding(false, true);
        for (var i = 0; i < 50_000 && problem == ""; i++)
        {
            var line = lines[random.Next(lines.Length)];
            for (var change = random.Next(1, 4); change > 0; change--)
            {
                var at = random.Next(line.Length);
                line = line[..at] + parts[random.Next(parts.Length)] + line[Math.Min(line.Length, at + random.Next(3))..];
            }
            try
            {
                _ = encoding.GetBytes(ConnectEvent.ForLog(line));
                if (ConnectEvent.Read(line, NoMask) is ConnectEvent.Ended ended) _ = Frame.ToJson(new Reply("x", ended.Detail, Server: ended.Server));
            }
            catch (ProgramException) { }
            catch (Exception e) { problem = $"{line} {e}"; }
        }
        Check($"garbled lines are read or refused{problem}", problem == "");
    }

    /// What goes into the log of a line that the program says.
    private static void Logged()
    {
        void Is(string what, string line, string expected) => Check($"logged, {what}", ConnectEvent.ForLog(line) == expected);
        Is("an end", """{"event":"ended","why":"server_ended","message":"No, 12\"34","limit":null}""", """{"event":"ended","why":"server_ended","message":"[not logged]","limit":null}""");
        Is("a banner", """{"event":"up", "banner" : "Hi", "dns":["10.73.0.53"],"mtu":1390}""", """{"event":"up","banner":"[not logged]","dns":["10.73.0.53"],"mtu":1390}""");
        Is("the same one twice, and in other letters", """{"message":"a","m\u0065ssage":"b","text":"c","groups":["d"]}""", """{"message":"[not logged]","message":"[not logged]","text":"[not logged]","groups":"[not logged]"}""");
        foreach (var line in new[] { """{"event":"ended","why":"requested","message":null}""", """{"event":"up","search":["corp.example"]}""", "hello", "[1]" }) Is($"as it is: {line}", line, line);
        foreach (var line in new[] { """{"message":"a","\ud800":1}""", """{"event":"ended","message":"a""", """{"message":"a"} {"x":1}""" }) Is($"one that nobody can read: {line}", line, "an event that cannot be read");
        Is("one that was cut", $$"""{"event":"up","banner":"{{new string('a', ConnectProgram.MaxLine)}}""", "a line that is too long");
    }

    private static void Hostile()
    {
        void Is(string what, string detail, Func<Program, uint> behavior, string code = "connect_failed", string? reason = Reasons.ProgramFailed)
        {
            using var trial = new Trial(behavior);
            var end = trial.Ended;
            Check($"{what}: {end}", end.Code == code && end.Reason == reason && end.Detail?.StartsWith(detail) == true && end.SignInSent && trial.IsClean && !trial.Logs.Contains(Secret));
        }
        static Func<Program, uint> Says(params string[] lines) => program =>
        {
            foreach (var line in lines) program.Say(line);
            return program.EndWhenAsked();
        };
        var (started, up) = ("""{"event":"started","contract":1,"program":"0"}""", UpFields().ToJsonString());
        Is("a crash", "passtunnel-connect.exe ended with 0xC0000005", program => { program.Start(); return 0xC0000005; });
        Is("no word at all", "passtunnel-connect.exe ended with 0x00000007", _ => 7);
        Is("a start in the middle", "it does not begin", Says(up));
        Is("another contract", "contract 2, not 1", Says("""{"event":"started","contract":2}"""));
        Is("two starts", "a second \"started\"", Says(started, started));
        Is("no JSON", "a line that is no JSON", Says(started, "Segmentation fault"));
        // Each of these was once the end of the service.
        Is("half a character in a name", "a line that is no JSON", Says(started, """{"event":"weather","\ud800":1}"""));
        Is("half a character in a name, for the log", "a line that is no JSON", Says("""{"log":"x","\ud800":1}"""));
        Is("half a character in a text", "\"log\" is not", Says("""{"log":"\ud800"}"""));
        using (var half = new Trial(program =>
        {
            program.Say($$"""{"log":"{{string.Concat(Enumerable.Repeat("\\u200b", 1024 + 2 * ConnectTarget.MaxCookie - 1))}}\ud83d\ude00"}""");
            program.Start();
            program.Say(UpFields());
            return program.EndWhenAsked();
        }))
            Check($"a text for the log that is cut in the middle of a character: {half.Connected.Code}", half.Connected.Code == "connected" && half.End().Code == "disconnected");
        Garbled();
        // Whether the first one is in place by then is a matter of chance.
        using (var twice = new Trial(Says(started, up, up)))
            Check($"two settings: {twice.Ended}", twice.Ended is { Code: "connect_failed" or "disconnected", Reason: Reasons.ProgramFailed, Detail: "a second \"up\"" } && twice.IsClean);
        Is("back before it was there", "it reconnects before", Says(started, """{"event":"reconnected","mtu":1400}"""));
        Is("a break before it was there", "it reconnects before", Says(started, """{"event":"reconnecting"}"""));
        Is("a line without an end", "a line that is too long", Says(started, new string('a', 1 << 20)));
        Is("a cookie in its words", "\"include\" is not", Says(started, $$"""{"log":"{{Secret}}"}""", UpFields(include: [Cookie]).ToJsonString()));
        Is("a public address", "198.51.100.7/32", Says(started, UpFields("198.51.100.7").ToJsonString()), "address_not_allowed", null);
        Is("a loopback DNS server", "DNS server 127.0.0.1", Says(started, UpFields(dns: ["127.0.0.1"]).ToJsonString()), "dns_not_allowed", null);
        using (var flood = new Trial(program =>
        {
            program.Start();
            var line = """{"event":"weather","text":""" + $"\"{new string('x', 60000)}\"}}";
            for (var i = 0; i < 2000; i++) program.Say(line);
            return program.EndWhenAsked();
        }))
        {
            Thread.Sleep(200);
            Check($"one that never stops talking can be ended: {flood.End()}", flood.Ended.Code is "disconnected" or "internal_error" && flood.IsClean);
        }
        // The session does not get to look at its lines before all are there.
        using (ManualResetEvent isSaid = new(false), isWaiting = new(false))
        using (var world = new SeveralChecks.World())
        {
            world.Computer.Seen = () => { isWaiting.Set(); isSaid.WaitOne(10000); };
            using var flood = new Trial(program =>
            {
                program.Start();
                program.Say(UpFields());
                isWaiting.WaitOne(10000);
                for (var i = 0; i < 30; i++) program.Say("""{"event":"weather","text":""" + $"\"{new string('x', 60000)}\"}}");
                Thread.Sleep(300);
                isSaid.Set();
                return program.EndWhenAsked();
            }, world);
            Check($"more than the service keeps ends the session: {flood.Ended}", flood.Ended is { Reason: Reasons.ProgramFailed, Detail: "it said too much at once" } && flood.IsClean);
        }
        using var trap = new Trial(program => { program.Start(); program.Say(UpFields(full: true, include: [])); return program.EndWhenAsked(); }, address: "2001:db8::9");
        Check("beside a full tunnel nothing goes around it, but the program to its server", trap.Connected.Code == "connected" && NetworkChecks.Passes(trap.World.Computer.Current!.Rules, "2001:db8::9", 443, 1, program: ConnectProgram.Path)
            && !NetworkChecks.Passes(trap.World.Computer.Current.Rules, "2001:db8::9", 443, 1) && !NetworkChecks.Passes(trap.World.Computer.Current.Rules, "2001:db8::7", 443, 1, program: ConnectProgram.Path) && !trap.World.Computer.Passes("192.168.1.1", 53));
    }

    private static readonly SeveralChecks.Vpn
        Work = new("work", 1, "10.81.0.2", "192.0.2.10", ["10.99.0.0/24"], "10.81.0.1", ["corp.example"]),
        All = new("all", 3, "10.83.0.2", "192.0.2.30", [], "10.83.0.1", ["all.example"], IsFull: true),
        Split = new("split", 5, "10.74.0.2", Text, ["10.73.0.0/16"], "10.73.0.53", ["connect.example"], IsConnect: true),
        Full = Split with { Name = "full", Routes = [], IsFull = true, Dns = "10.73.0.53" };

    private static void Together()
    {
        foreach (var (one, other) in new[] { (Work, Split), (Work, Full), (All, Split) })
            foreach (var order in new[] { new[] { one, other }, [other, one] })
                foreach (var first in order)
                {
                    using var world = new SeveralChecks.World();
                    foreach (var vpn in order) world.Connect(vpn);
                    var both = world.Problem();
                    world.End(first.Name);
                    var left = world.Problem();
                    world.End(order.Single(vpn => vpn != first).Name);
                    Check($"beside OpenVPN: {order[0].Name}, {order[1].Name}, and {first.Name} ends first: {both} {left}", both == null && left == null && world.Computer.Everything == world.Before);
                }
        // Its networks have no next hop, as those that a computer is in.
        foreach (var isFirst in new[] { true, false })
        {
            using var inside = new SeveralChecks.World();
            var (wide, narrow) = (Split with { Routes = ["10.98.0.0/15"], Dns = null, Domains = null }, Work with { Routes = ["10.98.7.0/24"] });
            if (!isFirst) inside.Connect(narrow);
            var setups = new[] { inside.Connect(wide), isFirst ? inside.Connect(narrow) : null };
            Check($"a network inside one of its networks goes where it should: {isFirst}", setups.All(setup => setup is null or { LeftOut: [] }) && inside.Computer.To("10.98.7.1") == narrow.Adapter && inside.Computer.To("10.98.8.1") == wide.Adapter && inside.Problem() == null);
            Check("the very same one stays with the first", (isFirst ? inside.Connect(All with { Name = "x", Slot = 4, Address = "10.75.0.2", IsFull = false, Dns = null, Domains = null, Server = "192.0.2.44", Routes = ["10.98.0.0/15"] }) : null) is null or { LeftOut: ["route 10.98.0.0/15 (another VPN connection has the route 10.98.0.0/15)"] });
        }
        using var two = new SeveralChecks.World();
        two.Connect(All);
        Check("two with all traffic do not go together", two.Try(Full) == "full_tunnel_conflict all" && two.Problem() == null);
        Check("nor does one with networks past its tunnel, which beside a full one it does without", two.Connect(Split with { Past = ["10.73.9.0/24"] }).Tunnel.Excluded == null && two.Problem() == null);
        two.End("all");
        two.End("split");
        two.Connect(Split with { Past = ["10.73.9.0/24"] });
        Check("the other way round either", two.Try(All) == "full_tunnel_conflict split" && two.Problem() == null);
        two.Restart();
        Check("after a crash nothing of it is left", two.Computer.Everything == two.Before);
        Check("an address in the network of another one", two.Try(Work) == "ok" && two.Try(Split with { Address = "10.81.0.7" }) == "address_conflict work" && two.Problem() == null);
    }

    private static void Sizes()
    {
        var routes = Enumerable.Repeat("255.255.255.255/32", RoutePolicy.MaxRoutes + 5).ToArray();
        string[] Names(int count) => [.. Enumerable.Repeat(new string('d', 253), count)];
        var words = Enumerable.Repeat(new string('<', 250), 21).ToArray();
        Reply One(int names, string[]? excluded, int servers) => new("connected", new string('<', 8192), true, words, new("255.255.255.255", routes, [.. Enumerable.Repeat("255.255.255.255", servers)], Names(names), excluded),
            ProfileId: new string('a', 64), Since: DateTimeOffset.UtcNow, ConnectMilliseconds: long.MaxValue, SessionId: new string('a', 32), Reconnecting: true, Expires: DateTimeOffset.UtcNow);
        var ends = Enumerable.Range(0, SessionManager.MaxEnds).Select(i => new SessionEnd($"{i}".PadLeft(64, 'a'), DateTimeOffset.UtcNow, "sign_in_unavailable", Reasons.OpenVpnNotStarted, long.MaxValue, true, new string('<', 8192), new string('a', 32),
            new(new string('<', 255), "session", Pin))).ToArray();
        var connect = One(DnsPolicy.MaxNames + DnsPolicy.MaxSearch, routes, 3);
        var cut = SessionManager.Fit(connect with { LastEnd = ends[0] with { Detail = null, Server = null }, Sessions = [connect, One(16, null, 8), One(16, null, 8), One(16, null, 8)], Ends = ends, AnyConnectProblem = Reasons.OtherDriver });
        Check($"the longest status with one of AnyConnect fits into a message: {Frame.ToJson(cut).Length}", Frame.Fits(cut) && cut.Sessions!.All(session => session.Tunnel!.Routes.Length == routes.Length) && cut.Ends!.All(end => end.Server!.Pin == Pin) && cut.AnyConnectProblem != null);
    }

    /// Whom it belongs to, and how many there are.
    public static void Run(PassTunnelCore core)
    {
        var (alice, bob) = (OwnerChecks.Alice, OwnerChecks.Bob);
        var world = new OwnerChecks.World(core);
        Task<Reply> Connect(Caller caller, string profile, string? session = null) => world.Manager.Handle(caller, Ask(profile, session));
        // One that is let in by mistake would wait for its tunnel.
        static Reply Soon(Task<Reply> reply) => reply.Wait(5000) ? reply.Result : new Reply("let in");
        var first = world.Session!;
        var id = new string('c', 32);
        Check("the status says nothing of an adapter that is there", world.All(alice).AnyConnectProblem == null);
        world.ConnectProblem = Reasons.OtherDriver;
        Check("why there is none is in the full status, for everybody who may ask, and in no other reply",
            world.All(alice).AnyConnectProblem == Reasons.OtherDriver && world.All(bob).AnyConnectProblem == Reasons.OtherDriver && Soon(world.Manager.Handle(alice, new Request("status"))).AnyConnectProblem == null);
        world.ConnectProblem = null;
        var connecting = Connect(alice, "acme", id);
        var tunnel = world.Session!;
        Check("it goes beside one of OpenVPN", tunnel != first && !connecting.IsCompleted && world.Target is { Host: "vpn.example.com", Server.Port: 443 });
        tunnel.ComeUp();
        Check("the reply names it", connecting.Wait(5000) && connecting.Result is { Code: "connected", ProfileId: "acme" } && connecting.Result.SessionId == id);
        Check("there is one at a time", Soon(Connect(alice, "globex")) == new Reply(ConnectCodes.OneAnyConnect, "acme") && world.Session == tunnel);
        Check("of a profile, too", Soon(Connect(alice, "acme")).Code == ConnectCodes.AlreadyConnected && Soon(Connect(alice, "globex", id)).Code == "bad_request" && Soon(Connect(alice, "Globex")).Code == "bad_request");
        Check("another user hears only that the computer is in use", Soon(Connect(bob, "acme")) == new Reply(ConnectCodes.InUse) && world.All(bob).Sessions is []);
        world.Up(alice, "work");
        world.Up(alice, "home");
        Check("four of all kinds are the most", Soon(world.Connect(alice, "other")).Code == ConnectCodes.TooMany && world.All(alice).Sessions!.Length == 4);
        Check("an update waits for it", world.End(alice, "x") is { Code: "not_connected" } && world.Manager.ObstacleToUpdate(alice.User)?.Code == ConnectCodes.AlreadyConnected && world.Manager.ObstacleToUpdate(bob.User)?.Code == ConnectCodes.InUse);
        Check("its name ends it alone", world.End(alice, id) is { Code: "disconnected", ProfileId: "acme" } && tunnel.Stopped == Reasons.Requested && first.Stopped == null);
        world.Up(alice, "other");
        Check("nor does it come as the fifth", Soon(Connect(alice, "acme")).Code == ConnectCodes.TooMany);
        world.End(alice, world.All(alice).Sessions![0].SessionId);
        _ = Connect(alice, "acme");
        var log = Path.GetTempFileName();
        Log.Path = log;
        world.Session!.End(new Reply("disconnected", $"a\n{Forged}", Reason: Reasons.ServerEnded, Server: new($"Bye\n{Forged}", "idle")));
        world.Session.Ended.Wait(5000);
        Log.Path = null;
        Check("and nothing in it looks like an entry of its own", !File.ReadAllLines(log).Any(line => line.StartsWith(Forged)));
        Check("the service's log has the reason and the limit, and not the server's words", File.ReadAllText(log) is var said && !said.Contains("Bye") && said.Contains(Reasons.ServerEnded) && said.Contains("idle"));
        File.Delete(log);
        Check("its end is there with the server's words", world.All(alice).Ends!.Last() is { ProfileId: "acme", Reason: Reasons.ServerEnded, Server: { Message: $"Bye\n{Forged}", Limit: "idle" } });
        _ = Connect(alice, "acme");
        tunnel = world.Session!;
        world.Manager.SignedOut(alice.WindowsSession);
        Check("it ends when its user signs out", tunnel.Stopped == Reasons.SignedOut);
        world = new OwnerChecks.World(core, before: world => world.IsBeingInstalled = true, isUp: false);
        Check("not while an installer is at work", Soon(Connect(alice, "acme")).Code == UpdateCodes.Updating);
        var request = Ask();
        _ = world.Manager.Handle(alice, request).Result;
        Check("the request is wiped, also when it is refused", request.AnyConnect!.Cookie.All(value => value == 0));
        Check("and so is what came out of it", world.Targets.Count == 2 && !world.Targets.Any(Trial.Has));
        world = new OwnerChecks.World(core, before: world => world.Adapters = []);
        world.Session!.End(new Reply("connect_failed"));
        world.Session.Ended.Wait(5000);
        _ = Connect(alice, "acme");
        Check("without an adapter of OpenVPN it is tried all the same, and OpenVPN beside it says what is missing", world.All(alice).Sessions!.Length == 1 && !world.Connect(alice, "work").IsCompleted && world.Session is { Adapter: 1 });
    }
}
