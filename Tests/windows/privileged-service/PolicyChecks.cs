using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// Hostile inputs for the parts of the service that need no Windows. With the sanitizer's library, also whole configs. Every
/// one of those is one change to a profile that passes, so the change is the only possible reason for the refusal.
internal static class PolicyChecks
{
    private static readonly string Pem = PemEncoding.WriteString("CERTIFICATE", new byte[90]);
    private static readonly string Key = PemEncoding.WriteString("PRIVATE KEY", new byte[90]);

    private static readonly string Valid =
        $"client\ndev tun\nproto udp4\nremote vpn.example.com 1194\nverb 9 # comment\n"
        + $"<ca>\nsome text openssl prints\n{Pem}\n</ca>\n<cert>\n{Pem}\n</cert>\n<key>\n{Key}\n</key>\n";

    private static int failures;
    private static int count;

    public static int Run(string? library)
    {
        if (library != null)
        {
            var core = new PassTunnelCore(Path.GetFullPath(library));
            WindowsOptions(core);
            Sanitizer(core);
            NetworkChecks.Profile(core);
            OwnerChecks.Run(core);
            ConnectChecks.Run(core);
            UpdateDeskChecks.Run(core);
        }
        Arguments();
        SignIn();
        Management();
        Listener();
        Endings();
        Addresses();
        Adapter();
        NetworkChecks.Run();
        SeveralChecks.Run();
        ConnectChecks.Run();
        Pipe();
        UpdateDeskChecks.Run();
        Files();

        // Sizes on 64-bit Windows, from the SDK headers.
        Check("native layouts",
            Marshal.SizeOf<Native.StartupInfoEx>() == 112 && Marshal.SizeOf<Native.JobExtendedLimits>() == 144
            && Marshal.SizeOf<Native.UnicastAddressRow>() == 80 && Marshal.SizeOf<Native.ForwardRow>() == 104
            && Marshal.SizeOf<Native.InterfaceRow>() == 168 && Marshal.SizeOf<Native.TcpRow>() == 24
            && Marshal.SizeOf<Native.MandatoryLabel>() == 16
            && Marshal.SizeOf<Native.DeviceInfo>() == 32 && Marshal.SizeOf<Native.PropertyChange>() == 20
            && Marshal.SizeOf<Native.ServiceStatus>() == 28 && Marshal.SizeOf<Native.ServiceTableEntry>() == 16);

        var scope = library == null ? ", without the sanitizer" : "";
        Console.WriteLine($"{count - failures} of {count} policy checks passed{scope}");
        return failures == 0 ? 0 : 1;
    }

    /// Who may open the adapter, and with which driver.
    private static void Adapter()
    {
        const int denied = 5;
        // One letter for each try: o is open, d denied, and the last one goes on for ever. First openvpn.exe's, then SYSTEM's.
        (AdapterAccess.Finding, int) Judge(string openVpn, string system, int stopsAt = 1000, string name = "o")
        {
            var (asOpenVpn, asName, asSystem, waits) = (0, 0, 0, 0);
            int Next(string tries, ref int at) => tries[Math.Min(at++, tries.Length - 1)] switch { 'o' => 0, 'd' => denied, _ => 2 };
            return (AdapterAccess.Judge(() => Next(openVpn, ref asOpenVpn), () => Next(name, ref asName), () => Next(system, ref asSystem), () => ++waits == stopsAt), waits);
        }
        Check("an adapter openvpn.exe may open is left as it is", Judge("o", "o") == (AdapterAccess.Finding.Fine, 0));
        Check("so is one that is not there yet", Judge("x", "o", name: "x") == (AdapterAccess.Finding.NotThere, 0));
        Check("one without the name OpenVPN looks for has to start again", Judge("o", "o", name: "x") == (AdapterAccess.Finding.NoName, 0) && Judge("ddo", "d", name: "x") == (AdapterAccess.Finding.NoName, 2));
        Check("not when another adapter that is in use has the name", Judge("o", "o", name: "d") == (AdapterAccess.Finding.Fine, 0));
        Check("one that lets SYSTEM in only is found after several tries", Judge("d", "o") == (AdapterAccess.Finding.NotAllowed, 3));
        Check("one that another program holds is in use", Judge("d", "d") == (AdapterAccess.Finding.InUse, 20));
        Check("one that our last session still held is waited for", Judge("ddddo", "d") == (AdapterAccess.Finding.Fine, 4));
        Check("a program that takes it between two tries is not a question of rights", Judge("dddo", "ooo") == (AdapterAccess.Finding.Fine, 3));
        Check("nor is one that comes and goes", Judge("d", string.Concat(Enumerable.Repeat("oood", 20))) is (AdapterAccess.Finding.InUse, _));
        Check("a stop ends the wait", Judge("d", "d", 2) == (AdapterAccess.Finding.Stopped, 2) && Judge("d", "o", 1) == (AdapterAccess.Finding.Stopped, 1));

        static string Driver(string? written, string? loaded)
        {
            try { AdapterAccess.CheckDriver(written == null ? null : Version.Parse(written), loaded == null ? null : Version.Parse(loaded)); }
            catch (RefusedException e) { return $"{e.Reply.Code} {e.Reply.Detail}"; }
            return "";
        }
        Check("a good driver passes", Driver("1.3.3.0", "1.3.3") == "" && Driver("2.8.15.0", "2.8.15") == "" && Driver("2.8.15.0", null) == "" && Driver(null, "2.8.2") == "");
        Check("a bad one that was put there later does not",
            new[] { "1.2.1", "1.3.0", "2.5.8", "2.8.0", "2.8.1" }.All(version => Driver(version + ".0", version) == $"driver_not_supported ovpn-dco {version}.0"));
        Check("nor one that only runs, or is only written down", Driver("2.8.15.0", "2.8.0") == "driver_not_supported ovpn-dco 2.8.0" && Driver("2.8.0.0", "2.8.15") != "");
        Check("nor one nobody knows the version of", Driver(null, null) != "");
    }

    private static void WindowsOptions(PassTunnelCore core)
    {
        const string server = "remote vpn.example.com 1194\n";
        string Windows(string text) => Encoding.UTF8.GetString(ConfigPolicy.Check(core, Encoding.UTF8.GetBytes(text)).Text);
        string[] Active(string text) => [.. Windows(text).Split('\n').Where(line => !line.StartsWith('#'))];
        static string Shown(string line) => string.Concat(line.Trim(' ').Select(c => char.IsControl(c) || c > 126 ? $"\\u{(int)c:X4}" : $"{c}"));

        foreach (var line in new[]
        {
            "block-outside-dns", "setenv opt block-outside-dns", "\"block-outside-dns\"", "--block-outside-dns", " \tregister-dns\r",
            "'ip-win32' netsh", "ip-win32 dynamic", "route-method exe", "dhcp-renew", "pause-exit", "windows-driver wintun", "route-delay", "route-delay 5 30",
            "disable-dco", "register-dns # comment", "\\ register-dns",
            // OpenVPN splits at everything C's isspace() knows.
            "setenv\vopt block-outside-dns", "\fregister-dns", "ip-win32\fnetsh", "route-method\rexe"
        })
        {
            Check($"{Shown(line)} has no effect", Active($"{server}{line}\ndev tun").SequenceEqual([server.Trim(), "dev tun"]));
            Check($"{Shown(line)} at the end", Active(server + line).SequenceEqual([server.Trim()]));
            Check($"{Shown(line)} in a connection block",
                Active($"<connection>\n{server}{line}\n</connection>\n").SequenceEqual(["<connection>", server.Trim(), "</connection>", ""]));
        }
        Check("a byte order mark hides nothing", Active($"\uFEFFregister-dns\n{server}").SequenceEqual([server.Trim(), ""]));
        Check("the right line is left out after one the sanitizer removes",
            Windows($"static-challenge x 1\n{server}register-dns\ndev tun\n") == $"{server}#{new string(' ', 11)}\ndev tun\n");
        foreach (var line in new[] { "# block-outside-dns", "remote register-dns", "setenv UV_x block-outside-dns", "register-dns-x" })
            Check($"{line} stays", Windows($"{server}{line}\ndev tun\n") == $"{server}{line}\ndev tun\n");
        foreach (var line in new[]
        {
            "cryptoapicert SUBJ:x", "\"cryptoapicert\" SUBJ:x", "setenv opt cryptoapicert SUBJ:x", "--cryptoapicert SUBJ:x",
            "redirect-gateway def1 block-local", "redirect-private \"block-local\"",
            "\vcryptoapicert SUBJ:x", "cryptoapicert\fSUBJ:x", "cryptoapicert\rSUBJ:x", "redirect-gateway def1\vblock-local",
            "<cryptoapicert>\nSUBJ:x\n</cryptoapicert>", "<redirect-gateway>\nblock-local\n</redirect-gateway>"
        })
            Check($"{Shown(line)} is refused", Code(() => Windows($"{server}{line}\n")) == "config_not_allowed");
        Check("a byte order mark and cryptoapicert", Code(() => Windows($"\uFEFFcryptoapicert SUBJ:x\n{server}")) == "config_not_allowed");
        Check("redirect-gateway stays", Windows($"{server}redirect-gateway def1\n") == $"{server}redirect-gateway def1\n");
        Check("a library without the rules for Windows",
            Throws<InvalidDataException>(() => ConfigPolicy.Read("{\"output\":\"client\",\"tls_version_min\":[\"1.2\"]}"u8))
            && Throws<System.Text.Json.JsonException>(() => ConfigPolicy.Read(
                "{\"output\":\"client\",\"tls_version_min\":[\"1.2\"],\"windows\":{\"without_effect\":[],\"refused\":[]}}"u8)));
    }

    private static void Sanitizer(PassTunnelCore core)
    {
        CheckedConfig Checked(string text) => ConfigPolicy.Check(core, Encoding.UTF8.GetBytes(text));
        void Refused(string name, string config, string detail = "")
        {
            Reply? reply = null;
            try { Checked(config); }
            catch (RefusedException e) { reply = e.Reply; }
            Check($"{name}: {reply?.ToString() ?? "accepted"}", reply?.Code == "config_not_allowed" && reply.Detail!.Contains(detail));
        }

        var valid = Checked(Valid);
        Check("a valid profile passes unchanged", Encoding.UTF8.GetString(valid.Text) == Valid);
        Check("its TLS version is found", valid.TlsVersionMin is ["1.2", ..]);
        Check("line ends of Windows pass", Encoding.UTF8.GetString(Checked(Valid.Replace("\n", "\r\n")).Text).Contains("dev tun\r\n"));
        Reply? line = null;
        try { Checked(Valid + "plugin x\nup y\n"); }
        catch (RefusedException e) { line = e.Reply; }
        Check($"the first line that is refused has a field of its own: {line?.Line}", line?.Line is { Number: 25, Directive: "plugin", Reason: "not allowed" });
        try { Checked("client\ndev tun\n"); }
        catch (RefusedException e) { line = e.Reply; }
        Check($"a profile that is refused as a whole has no line: {line}", line is { Code: "config_not_allowed", Line: null });
        Check("the static challenge is taken out",
            !Encoding.UTF8.GetString(Checked(Valid + "static-challenge \"Code\" 1\n").Text).Contains("static-challenge"));
        Check("block-outside-dns has no effect",
            !Encoding.UTF8.GetString(Checked(Valid + "setenv opt block-outside-dns\n").Text).Contains("block-outside-dns"));

        // The rules themselves have their tests in Swift. These show that the service obeys them.
        foreach (var name in new[]
        {
            "up", "down", "route-up", "tls-verify", "auth-user-pass-verify", "dns-updown", "script-security", "plugin", "engine",
            "providers", "pkcs11-providers", "management", "log", "log-append", "status", "writepid", "replay-persist",
            "tmp-dir", "tls-export-cert", "config", "cd", "dev-node", "win-sys", "service", "msg-channel"
        })
            Refused(name, Valid + $"{name} x\n", $"line 25: {name}: ");
        Refused("quotes", Valid + "\"plugin\" x\n", "plugin");
        Refused("dashes", Valid + "--plugin x\n", "plugin");
        Refused("setenv opt", Valid + "setenv opt plugin x\n", "plugin");
        Refused("connection block", Valid + "<connection>\nplugin x\n</connection>\n", "plugin");
        Refused("after a block", Valid.Replace("</ca>\n", "</ca>\nplugin x\n"), "plugin");
        Refused("escaped", Valid + "\\plugin x\n");
        Refused("plugin block", Valid + "<plugin>\nx\n</plugin>\n", "plugin");
        Refused("file instead of a block", Valid + "ca C:/x\n");
        Refused("cryptoapicert", Valid + "cryptoapicert SUBJ:x\n", "cryptoapicert");
        Refused("a line OpenVPN would split", Valid + "#" + new string(' ', 254) + "plugin x\n");
        Check("text that is not UTF-8", Code(() => ConfigPolicy.Check(core, [0xFF, 0xFE])) == "config_not_allowed");
        Check("an oversized config", Code(() => ConfigPolicy.Check(core, new byte[ConfigPolicy.MaxBytes + 1])) == "config_too_large");

        var many = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("up\n", ConfigPolicy.MaxBytes / 3)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Check("the slowest config is refused", Code(() => ConfigPolicy.Check(core, many)) == "config_not_allowed");
        Console.WriteLine($"the slowest config of {ConfigPolicy.MaxBytes / 1024} KiB took {clock.ElapsedMilliseconds} ms");
    }

    private static void Arguments()
    {
        var config = new CheckedConfig([], ["1.2"]);
        var arguments = OpenVpnArguments.For(config, "PassTunnel", 5000, signsIn: true);
        var configAt = Array.IndexOf(arguments, "--config");
        Check("the config comes on standard input", arguments[configAt + 1] == "stdin");
        Check("the last filter drops what no other accepts, and all are before the config",
            Array.LastIndexOf(arguments, "--pull-filter") is var last && last < configAt && arguments[last + 1] == "ignore" && arguments[last + 2] == "");
        // OpenVPN would wait for an address that the service does not know yet (issue #437).
        foreach (var text in new[] { null, "", "route", "route-delay" })
            Check($"a pushed route-delay is dropped, whatever the profile accepts ({text ?? "nothing"})",
                PullFilters.Merge(text == null ? [] : [new PullFilter("accept", text)], OpenVpnArguments.AcceptedPushes)
                    .First(filter => "route-delay 0".StartsWith(filter.Text, StringComparison.Ordinal)).Action == "ignore");
        foreach (var name in new[] { "--script-security", "--ifconfig-noexec", "--route-noexec", "--auth-retry", "--verb", "--mute", "--dev-node" })
            Check($"{name} wins over the config", Array.IndexOf(arguments, name) > configAt);
        // Level 3 has the server's DNS settings, level 4 the session token.
        Check("the log level is fixed, and no line is left out", arguments[Array.IndexOf(arguments, "--mute") + 1] == "0" && arguments[Array.IndexOf(arguments, "--verb") + 1] == "3");
        Check("each server is tried once", arguments[Array.IndexOf(arguments, "--connect-retry-max") + 1] == "1");
        Check("the server's first answer counts", arguments.Contains("--single-session"));
        Check("no argument can end its quotes", !arguments.Any(argument => argument.Contains('"') || argument.EndsWith('\\')));
        Check("without a sign-in, OpenVPN is not told to ask",
            !OpenVpnArguments.For(config, "PassTunnel", 5000, signsIn: false).Contains("--auth-user-pass"));

        var variables = ChildProcess.Variables(@"C:\Program Files\PassTunnel\openvpn\openvpn.exe", @"C:\Windows").Select(variable => variable.Split('=', 2)).ToArray();
        foreach (var (name, place) in new[] { ("OPENSSL_CONF", "openssl.cnf"), ("OPENSSL_ENGINES", "engines"), ("OPENSSL_MODULES", "modules") })
            Check($"{name} is in our own folder", variables.Single(variable => variable[0] == name)[1] == $@"C:\Program Files\PassTunnel\openvpn\ssl\{place}");
        // Windows wants them sorted. An empty one would count as missing.
        Check("the environment is sorted and has nothing empty", variables.All(variable => variable[1].Length > 0)
            && variables.Select(variable => variable[0]).SequenceEqual(variables.Select(variable => variable[0]).Order(StringComparer.OrdinalIgnoreCase)));
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static Credentials Given(string user, string secret, bool oneTime = true) =>
        Credentials.From(new Request("connect", [], Bytes(user), Bytes(secret), oneTime))!;

    private static void SignIn()
    {
        static string Answer(Credentials credentials)
        {
            var stream = new MemoryStream();
            credentials.GiveUsername(stream);
            credentials.GiveSecret(stream);
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        Check("no sign-in", Credentials.From(new Request("connect", [])) == null);
        Check("a secret without its kind", Code(() => Credentials.From(new Request("connect", [], [1], [1]))) == "bad_request");
        Check("a user without a secret", Code(() => Credentials.From(new Request("connect", [], [1], null, true))) == "bad_request");
        Check("an empty secret", Code(() => Credentials.From(new Request("connect", [], [1], [], true))) == "bad_request");
        foreach (var bad in new[] { "a\nsignal SIGHUP", "a\rb", "a\0b" })
        {
            Check("a line break in the user name", Code(() => Given(bad, "x")) == "credentials_not_allowed");
            Check("a line break in the secret", Code(() => Given("x", bad)) == "credentials_not_allowed");
        }
        Check("a tab in the user name", Code(() => Given("a\tb", "x")) == "credentials_not_allowed");
        Check("a long secret", Code(() => Given("x", new string('a', 4096))) == "credentials_not_allowed");
        Check("a long user name", Code(() => Given(new string('a', 513), "x")) == "credentials_not_allowed");
        Check("a user name too long for OpenVPN once quoted", Code(() => Given(new string('"', 371), "x")) == "credentials_not_allowed");

        Check("the answer", Answer(Given("al\"i\\ce", "secret 1")) ==
            $"username \"Auth\" \"al\\\"i\\\\ce\"\npassword \"Auth\"\n{Convert.ToBase64String(Bytes("secret 1"))}\nEND\n");
        foreach (var size in new[] { 569, 570, 571, 1140, 4095 })
        {
            var secret = string.Concat(Enumerable.Range(0, size).Select(i => (char)('!' + i % 90)));
            var lines = Answer(Given(new string('\\', 370), secret)).Split('\n');
            Check($"no line of a {size}-byte secret is too long for OpenVPN", lines.All(line => line.Length < 768));
            Check($"a {size}-byte secret arrives", Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(lines[2..^2]))) == secret);
        }

        var once = Given("alice", "password123456");
        Answer(once);
        var second = new MemoryStream();
        Check("a one-time code is not given twice", Code(() => once.GiveUsername(second)) == "sign_in_expired"
            && Code(() => once.GiveSecret(second)) == "sign_in_expired" && second.Length == 0);
        var kept = Given("alice", "password", oneTime: false);
        Check("a password is", Answer(kept) == Answer(kept));

        var request = new Request("connect", Bytes("config"), Bytes("alice"), Bytes("secret"), true);
        request.Wipe();
        Check("a request can be wiped", request.Config!.Concat(request.Username!).Concat(request.Secret!).All(value => value == 0));

        CheckedConfig Config() => new(Bytes("private key"), ["1.2"]);
        static bool IsWiped(Request request, CheckedConfig config) =>
            request.Config!.Concat(request.Username!).Concat(request.Secret ?? []).All(value => value == 0) && config.Text.All(value => value == 0);
        Request Asks(byte[]? secret) => new("connect", Bytes("config"), Bytes("alice"), secret, true);
        var (config, wrong, good) = (Config(), Asks(null), Asks(Bytes("secret")));
        Check("a refused sign-in leaves nothing behind", Code(() => SessionManager.Prepare(wrong, () => config)) == "bad_request" && IsWiped(wrong, config));
        Check("nor does a refused config", Code(() => SessionManager.Prepare(good, () => throw new RefusedException("no"))) == "no"
            && good.Secret!.All(value => value == 0));
        good = Asks(Bytes("secret"));
        var (ready, taken) = SessionManager.Prepare(good, Config);
        Check("a session has what it needs, and the request nothing any more",
            good.Secret!.All(value => value == 0) && ready.Text.SequenceEqual(Bytes("private key")) && Answer(taken!).Contains(Convert.ToBase64String(Bytes("secret"))));
    }

    /// Pinned arrays count as the oldest generation from the start, others as the youngest.
    private static bool IsPinned(byte[] array) => GC.GetGeneration(array) == GC.MaxGeneration;

    private const string Greeting = ">INFO:OpenVPN Management Interface Version 6 -- type 'help' for more info";

    private static void Management()
    {
        static (OpenVpnControl Control, MemoryStream Sent) New(Credentials? credentials = null, bool greeted = true)
        {
            var sent = new MemoryStream();
            var control = new OpenVpnControl(sent, credentials);
            if (greeted)
            {
                control.Handle(Greeting);
                control.Handle(Hold);
            }
            return (control, sent);
        }

        static string After(params string[] lines) => Code(() =>
        {
            var control = New(Given("alice", "secret")).Control;
            foreach (var line in lines) control.Handle(line);
        });

        static string Detail(string line)
        {
            try { New().Control.Handle(line); }
            catch (RefusedException e) { return e.Reply.Detail ?? ""; }
            return "accepted";
        }

        var (greeted, early) = New(greeted: false);
        greeted.Handle(Greeting);
        Check("nothing is sent before OpenVPN waits", early.Length == 0);
        Check("then OpenVPN is set up and released",
            Encoding.ASCII.GetString(New().Sent.ToArray()) == "version 6\nstate on\n" + Release);
        Check("an old OpenVPN", Code(() => New(greeted: false).Control.Handle(Greeting.Replace("6", "5"))) == "openvpn_not_supported");
        Check("something else", Code(() => New(greeted: false).Control.Handle("SSH-2.0")) == "openvpn_not_supported");

        const string need = ">PASSWORD:Need 'Auth' username/password",
            entered = "SUCCESS: 'Auth' username entered, but not yet verified";
        Check("the first question is answered", After(need, entered) == "ok");
        Check("the second is not", After(need, entered, need) == "sign_in_expired");
        Check("a question without credentials", Code(() => New().Control.Handle(need)) == "credentials_missing");
        Check("a question for the key's password", After(">PASSWORD:Need 'Private Key' password") == "credentials_not_supported");
        Check("a proxy's question", After(">PASSWORD:Need 'HTTP Proxy' username/password") == "credentials_not_supported");
        Check("a refused sign-in", After(need, entered, ">PASSWORD:Verification Failed: 'Auth'") == "sign_in_refused");
        Check("the server's reason", Detail(">PASSWORD:Verification Failed: 'Auth' ['wrong \u001B[2J code']") == "wrong ?[2J code");
        Check("a challenge is not shown", !Detail(">PASSWORD:Verification Failed: 'Auth' ['CRV1:R,E:SECRET:YWxpY2U=:Code']").Contains("SECRET"));
        Check("a session token is ignored", After(need, entered, ">PASSWORD:Auth-Token:SESS_ID_x") == "ok");
        Check("a server that cannot check a sign-in now",
            After(need, entered, ">PASSWORD:Verification Failed: 'Auth' ['TEMP[backoff 42,advance no]:try later']") == "sign_in_unavailable");
        Check("its reason", Detail(">PASSWORD:Verification Failed: 'Auth' ['TEMP[backoff 42,advance no]:try later']") == "try later"
            && Detail(">PASSWORD:Verification Failed: 'Auth' ['TEMP:try later']") == "try later" && Detail(">PASSWORD:Verification Failed: 'Auth' ['TEMP']") == "");
        Check("a session that the server has ended", After(need, entered, ">PASSWORD:Verification Failed: 'Auth' ['SESSION:token expired']") == "sign_in_expired");
        Check("a refused session token", After(need, entered, ">PASSWORD:Auth-Token:SESS_ID_x", ">PASSWORD:Verification Failed: 'Auth'") == "sign_in_expired");
        Check("a refused command is not repeated", Detail("ERROR: unknown command [c2VjcmV0]") == "OpenVPN refused a command");

        // What OpenVPN sends from its question on, and whether the sign-in may be with the server then.
        const string wait = ">STATE:1,WAIT,,,,,,", auth = ">STATE:1,AUTH,,,,,,", exiting = ">STATE:1,EXITING,server_poll,,,,,";
        static bool Sent(bool isAsked, params string[] lines)
        {
            var control = New(Given("alice", "secret")).Control;
            if (isAsked)
            {
                control.Handle(need);
                control.Handle(entered);
            }
            foreach (var line in lines) control.Observe(line);
            return control.MayHaveSentSignIn;
        }
        Check("not sent: no server answered", !Sent(true, wait, exiting) && !Sent(true, wait, ">FATAL:no route"));
        Check("not sent: OpenVPN never got it", !Sent(false, wait));
        Check("sent: the server has answered, and nothing more", Sent(true, wait, auth) && Sent(true, wait, auth, exiting));
        Check("sent, when in doubt: OpenVPN is gone without a word", Sent(true, wait));

        static (string Sent, string? Lost) Next(bool oneTime, params string[] lines)
        {
            var (control, sent) = New(Given("alice", "secret", oneTime));
            sent.SetLength(0);
            foreach (var line in lines)
            {
                control.Observe(line);
                control.Handle(line);
            }
            var text = Encoding.ASCII.GetString(sent.ToArray());
            return (text.Contains("password") ? text[(text.IndexOf("END\n") + 4)..] : text, control.LostReason);
        }
        const string reconnecting = ">STATE:1,RECONNECTING,server_poll,,,,,";
        Check("the next server is tried after one that did not answer", Next(true, need, entered, wait, reconnecting, Hold) == (Release, null));
        Check("not with a code that a server may have", Next(true, need, entered, wait, auth, reconnecting, Hold) == ("", "server_poll"));
        Check("but with a password", Next(false, need, entered, wait, auth, reconnecting, Hold) == (Release, null));
        Check("a connection that was up is not made again",
            Next(false, ">UPDOWN:UP", ">UPDOWN:ENV,ifconfig_local=10.77.0.2", ">UPDOWN:ENV,ifconfig_netmask=255.255.255.0",
                ">UPDOWN:ENV,tun_mtu=1500", ">UPDOWN:ENV,END", reconnecting, Hold) == ("", "server_poll"));
        var none = New().Control;
        foreach (var line in new[] { reconnecting, ">FATAL:All connections have been connect-retry-max (1) times unsuccessful, exiting" }) none.Handle(line);
        Check("the reason is that of the last server", none.ExitReason == "server_poll");

        foreach (var size in new[] { 6, 100, 1500, 4095 })
        {
            var secret = new string('x', size - 1) + "1";
            Check($"a slow service signs in on Windows, with a secret of {size} bytes", WindowsOpenVpn.SignIn(secret, isFast: false) == secret);
            Check($"a fast one, too, with a secret of {size} bytes", WindowsOpenVpn.SignIn(secret, isFast: true) == secret);
        }

        var (up, _) = New();
        up.Handle(">UPDOWN:UP");
        var before = GC.GetTotalMemory(true);
        for (var i = 0; i < 2000; i++) up.Handle($">UPDOWN:ENV,flood_{i}={new string('x', 8000)}");
        Check("a flood of variables is not kept", GC.GetTotalMemory(true) - before < 1024 * 1024);
        foreach (var line in new[]
        {
            ">UPDOWN:ENV,ifconfig_local=10.0.0.1", ">UPDOWN:UP", ">UPDOWN:ENV,tun_mtu=1400", ">UPDOWN:ENV,ifconfig_local=10.77.0.2",
            ">UPDOWN:ENV,X509_0_CN=a=b", ">UPDOWN:ENV,ifconfig_netmask=255.255.255.0"
        })
            up.Handle(line);
        Check("the address counts once it is complete", up.Address == null);
        up.Handle(">UPDOWN:ENV,END");
        Check("the address and MTU are read", up.Address == new TunnelAddress(IPAddress.Parse("10.77.0.2"), 24) && up.Mtu == 1400);
        foreach (var error in new[] { "ERROR", "ROUTE_ERROR" })
            Check($"connected with {error} is not connected, and ends the session at once",
                Code(() => up.Handle($">STATE:1,CONNECTED,{error},10.77.0.2,,,,")) == "internal_error" && !up.IsCompleted);
        var (steps, _) = New();
        string StepAfter(string state) { steps.Handle($">STATE:1,{state},,,,,,"); return steps.Step; }
        Check("how far it got", steps.Step == "waiting for the server" && StepAfter("TCP_CONNECT") == "waiting for the server" && StepAfter("AUTH") == "signing in"
            && StepAfter("GET_CONFIG") == "waiting for the server's settings" && StepAfter("ASSIGN_IP") == "setting up the adapter"
            && StepAfter("SOMETHING_NEW") == "setting up the adapter" && StepAfter("RECONNECTING") == "waiting for the server");
        up.Handle(">STATE:1,CONNECTED,SUCCESS,10.77.0.2,192.0.2.1,1194,,");
        Check("connected", up.IsCompleted);
        up.Handle(">STATE:1,EXITING,tls-error,,,,,");
        Check("the reason for the end", up.ExitReason == "tls-error");

        var queue = new LineQueue();
        queue.Add("one");
        queue.Add("two");
        Check("lines wait in order", queue.Take()!.SequenceEqual(["one", "two"]) && queue.Take()!.Count == 0);
        for (var i = 0; i < 100; i++) queue.Add(new string('x', 8000));
        Check("a large answer is taken", queue.Take()?.Count == 100);
        for (var i = 0; i < 200; i++) queue.Add(new string('x', 8000));
        Check("a flood is not taken, nor what comes after it", queue.Take() == null && queue.Take() == null);
        queue = new LineQueue();
        for (var i = 0; i < 100_000; i++) queue.Add("");
        Check("a flood of empty lines, too", queue.Take() == null);

        var lines = new List<string>();
        new LineReader(new MemoryStream(Bytes("one\r\n" + new string('x', 9000) + "\ntwo\nnot finished")), lines.Add, _ => lines.Add("failed")).Finish();
        Check("lines are split, and long ones cut", lines.Count == 3 && lines[0] == "one" && lines[1].Length == 8192 && lines[2] == "two");
        lines.Clear();
        // Without that, the first line would end this program, as it would end the service with every tunnel.
        new LineReader(new MemoryStream(Bytes("bad\nbad\ngood\n")), line => lines.Add(line == "bad" ? throw new InvalidOperationException(line) : line), e => lines.Add(e.Message + "!")).Finish();
        Check("one that nobody can handle is told, and the next ones come", lines.SequenceEqual(["bad!", "bad!", "good"]));
        using (var broken = new BrokenSession())
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            broken.Start(_ => { });
            Check($"it ends its own session, after {(broken.Ended.Wait(10000) ? clock.ElapsedMilliseconds : -1)} ms: {(broken.Ended.IsCompleted ? broken.Ended.Result : null)}", broken.Ended is { IsCompleted: true, Result: { Code: "internal_error", Detail: "InvalidOperationException" } });
        }
        using var stopped = new BrokenSession();
        stopped.RequestStop(Reasons.Requested);
        stopped.Start(_ => { });
        Check("unless it was to end anyway", stopped.Ended.Wait(5000) && stopped.Ended.Result is { Code: "disconnected", Reason: Reasons.Requested });

        var log = Path.GetTempFileName();
        Log.Path = log;
        Log.Write("one\n2001-01-01T00:00:00.0000000Z two\r\n2001 three\r2001 four\u20282001 five \ud800");
        Log.Path = null;
        var entries = File.ReadAllLines(log);
        Check("what is in an entry of the log does not look like another one", entries.Length == 5 && entries[0].EndsWith(" one") && entries.Skip(1).All(line => line.StartsWith("    2001")));
        File.Delete(log);
        // As when somebody still reads the old one, and it cannot be made anew.
        Log.Path = Path.GetTempPath();
        Check("a log that cannot be opened stops nothing", Code(() => Log.Write("x")) == "ok");
        Log.Path = null;
        var own = new MemoryStream();
        Check("nor does half a character in that of a session", Code(() => new OpenVpnLog(own).Write("a \ud800 b")) == "ok" && own.Length > 4);
    }

    /// One whose program says something that the service breaks at.
    private sealed class BrokenSession() : SessionThread("alice"), IDisposable
    {
        protected override Reply Run()
        {
            new LineReader(new MemoryStream(Bytes("bad\n")), _ => throw new InvalidOperationException("bad"), Fail).Finish();
            return stopRequested.WaitOne(3000) ? Stopped : new Reply("connected");
        }

        protected override void CleanUp() { }
        protected override void Wipe() { }
        protected override bool MaySignInBeSent => false;
        public void Dispose() => stopRequested.Dispose();
    }

    private const string Hold = ">HOLD:Waiting for hold release:0", Release = "hold release\n";

    /// Others can connect to the port for OpenVPN too, and go away again at any moment.
    private static void Listener()
    {
        var path = Path.GetTempFileName();
        Log.Path = path;
        try
        {
            using var listener = new ManagementListener();
            using var never = new ManualResetEvent(false);
            Socket Connect()
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Connect(IPAddress.Loopback, listener.Port);
                return socket;
            }
            for (var i = 0; i < 20; i++)
            {
                using var stranger = Connect();
                // Closing sends a reset.
                stranger.LingerState = new LingerOption(true, 0);
            }
            using var waiting = Connect();
            using var ours = Connect();
            var port = ((IPEndPoint)ours.LocalEndPoint!).Port;
            NetworkStream? accepted = null;
            var seen = 0;
            bool IsOurs(IPEndPoint peer)
            {
                // What Windows says about a connection that was reset; macOS does not.
                if (seen++ == 0) throw new SocketException((int)SocketError.ConnectionReset);
                return peer.Port == port;
            }
            Check("connections that are gone again do not end the session", !Throws<SocketException>(() => accepted = listener.Accept(IsOurs, never)));
            ours.Send("hello"u8);
            var buffer = new byte[5];
            accepted?.ReadExactly(buffer);
            Check("OpenVPN is let in after others", buffer.SequenceEqual("hello"u8.ToArray()));
            accepted?.Dispose();
            Check("others make one line in the log", File.ReadAllLines(path).Length == 1);
        }
        finally
        {
            Log.Path = null;
            File.Delete(path);
        }
    }

    private static void Endings()
    {
        static Reply End(Func<Reply> run, Action? cleanUp = null) => Session.Conclude(run, cleanUp ?? (() => { }), () => true);

        Check("every end says that the sign-in was sent",
            End(() => new Reply("disconnected", Reason: Reasons.Requested)) == new Reply("disconnected", null, true, Reason: Reasons.Requested)
            && End(() => throw new RefusedException("route_conflict", "x")) == new Reply("route_conflict", "x", true)
            && End(() => throw new System.ComponentModel.Win32Exception(5)) == new Reply("internal_error", "Windows error 5", true));
        Check("a cleanup that fails does not hide the reason",
            End(() => throw new RefusedException("sign_in_refused", "wrong code"), () => throw new RefusedException("cleanup_failed", "error 5"))
                == new Reply("sign_in_refused", "wrong code; cleanup_failed error 5", true)
            && End(() => new Reply("sign_in_refused"), () => throw new IOException()) == new Reply("sign_in_refused", "internal_error IOException", true));
    }

    private static void Addresses()
    {
        IPNetwork[] others =
        [
            IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("10.1.0.0/20"), IPNetwork.Parse("224.0.0.0/4"),
            IPNetwork.Parse("255.255.255.255/32")
        ];
        Address("a private network passes", "10.77.0.2", 24, others, "ok");
        Address("public address", "192.0.2.10", 24, others, "address_not_allowed");
        Address("loopback", "127.0.0.2", 24, others, "address_not_allowed");
        Address("half of all addresses", "10.0.0.1", 1, others, "address_not_allowed");
        Address("everything", "10.0.0.1", 0, others, "address_not_allowed");
        Address("network address", "10.77.0.0", 24, others, "address_not_allowed");
        Address("broadcast address", "10.77.0.255", 24, others, "address_not_allowed");
        Address("covers another adapter's network", "10.1.200.1", 16, others, "route_conflict");
        Address("inside another adapter's network", "10.1.3.2", 24, others, "route_conflict");
        Address("another VPN takes everything in two halves", "10.77.0.2", 24,
            [IPNetwork.Parse("0.0.0.0/1"), IPNetwork.Parse("128.0.0.0/1")], "route_conflict");
        Check("a mask with holes is refused", Code(() => AddressPolicy.Parse("10.77.0.2", "255.0.255.0")) == "address_not_allowed");
        // OpenVPN's routes need a gateway beside the address. AnyConnect's do not, and only it may have an address alone.
        foreach (var (mask, length) in new[] { ("255.255.255.254", 31), ("255.255.255.255", 32) })
            foreach (var (address, code) in new[] { ("10.77.0.2", "address_not_allowed"), ("198.51.100.7", "address_not_allowed") })
            {
                Reply? refusal = null;
                try { AddressPolicy.Check(AddressPolicy.Parse(address, mask), [], null); }
                catch (RefusedException e) { refusal = e.Reply; }
                Check($"OpenVPN gets no network without room for a gateway: {refusal}", refusal?.Code == code && refusal.Detail == $"{address}/{length}");
            }
        Check("an IPv6 address is refused", Code(() => AddressPolicy.Parse("fd00::2", "255.255.255.0")) == "address_not_allowed");
        Check("no address is refused", Code(() => AddressPolicy.Parse(null, "255.255.255.0")) == "address_not_allowed");
        Check("an older topology is refused", Code(() => AddressPolicy.Parse("10.77.0.2", null)) == "topology_not_supported");
        foreach (var mtu in new[] { null, "", "x", "575", "1501", "-1", "99999999999" })
            Check($"MTU {mtu}", Code(() => AddressPolicy.ParseMtu(mtu)) == "mtu_not_allowed");
    }

    private static void Pipe()
    {
        var sent = new Request("connect", Bytes(Valid + "+/=\u00E7"), Bytes("alice"), [0xFB, 0xFF, 0xFE], true, "work");
        var received = ReadBack(sent);
        Check("a request survives the pipe format",
            received.Op == sent.Op && received.ProfileId == "work" && received.OneTime == true && received.Config!.SequenceEqual(sent.Config!)
            && received.Username!.SequenceEqual(sent.Username!) && received.Secret!.SequenceEqual(sent.Secret!));
        Check("no copies of a request are left behind", IsPinned(received.Config!) && IsPinned(received.Username!) && IsPinned(received.Secret!));
        Check("nor of a config", IsPinned(ConfigPolicy.Read(
            "{\"output\":\"client\",\"tls_version_min\":[\"1.2\"],\"windows\":{\"without_effect\":[],\"refused\":[],\"pull_filters\":[],\"pulls_options\":true,\"ignores_pushed_routes\":false,\"dns_options\":[]}}"u8).Text) && !IsPinned(new byte[6]));
        Check("the largest allowed request fits",
            Code(() => ReadBack(new Request("connect", new byte[ConfigPolicy.MaxBytes], new byte[512], new byte[4095], true))) == "ok");
        var reply = new Reply("connected", "detail", true, ["one"], new("10.8.0.6", [.. Enumerable.Range(0, RoutePolicy.MaxRoutes).Select(i => $"172.16.{i % 256}.0/24")], ["10.8.0.1"], ["corp.example"]),
            Reasons.Requested, new(1, "up", "not allowed"), "work", DateTimeOffset.UtcNow, 123,
            new("other", DateTimeOffset.UnixEpoch, "disconnected", Reasons.Requested, 789, false));
        Check("a reply with everything survives it, too", Frame.ToJson(ReadBack<Reply, Reply>(reply)) == Frame.ToJson(reply));
        foreach (var end in new SessionEnd[] { new("work", default, "sign_in_refused", null, null, true), new("work", default, "connect_failed", Reasons.OpenVpnExited, null, false) })
            Check($"a reply after a connection that never came up is understood ({end.Code})", ReadBack<Reply, Reply>(new Reply(end.Code, LastEnd: end)).LastEnd == end);
        Check("a reply with nothing in a field leaves it out, for an older app", Frame.ToJson(new Reply("disconnected")) == "{\"code\":\"disconnected\",\"signInSent\":false}");
        Check("a newer service may say more", ReadBack<object, Reply>(new { code = "connected", mood = "good" }).Code == "connected");
        Check("an unknown member is refused", Code(() => ReadBack(new { op = "status", program = "x" })) == "bad_request");
        Check("a request without an operation", Code(() => ReadBack(new { config = "" })) == "bad_request");
        Check("a config that is not Base64", Code(() => ReadBack(new { op = "connect", config = "client\n" })) == "bad_request");
        Check("a huge message is refused by its header", Code(() =>
            Frame.Read<Request>(new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]), default).GetAwaiter().GetResult()) == "message_too_large");

        // FILE_CREATE_PIPE_INSTANCE, DELETE, WRITE_DAC and WRITE_OWNER: with any of them a client could take the place of the service.
        Check("a client gets no right to be the server", (PipeClient.Access & (0x4 | 0x10000 | 0x40000 | 0x80000)) == 0);
        const string group = "S-1-5-21-3-1001";
        static string[] Allowed(string sddl) => [.. sddl.Split('(', ')').Where(entry => entry.StartsWith("A;")).Select(entry => entry.Split(';')[^1])];
        var (members, newMembers) = (Service.Pipe.SecurityForMembers(group), Service.Pipe.SecurityForNewMembers);
        Check("only members can open their pipe", Allowed(members).SequenceEqual(["SY", group]));
        Check("only who is signed in can open the other one", Allowed(newMembers).SequenceEqual(["SY", "IU"]));
        Check("neither lets anybody in from the network or without a name, and both belong to SYSTEM",
            new[] { members, newMembers }.All(sddl => sddl.StartsWith("O:SYG:SYD:P(D;;GA;;;NU)(D;;GA;;;AN)(A;")));
        Check("only administrators can make pipes with these names",
            new[] { PipeClient.PipeName, PipeClient.NewMembersPipeName }.All(name => name.StartsWith(@"ProtectedPrefix\Administrators\")));
        var (tries, said) = (0, new List<string>());
        var obtained = PipeServer.Obtain(
            () => ++tries switch { 1 or 2 => throw new Win32Exception(5), 3 => throw new Win32Exception(1450), _ => "pipe" }, TimeSpan.FromMilliseconds(1), said.Add, default);
        Check("a pipe that cannot be made is tried again, and each reason said once", obtained.GetAwaiter().GetResult() == "pipe" && tries == 4 && said.Count == 2);
        using (var stop = new CancellationTokenSource(50))
        {
            var trying = PipeServer.Obtain<string>(() => throw new Win32Exception(5), TimeSpan.FromHours(1), _ => { }, stop.Token);
            Check("until the service stops", Task.WhenAny(trying, Task.Delay(5000)).GetAwaiter().GetResult() == trying && trying.IsCanceled);
        }
        Check("nothing looks into a message when it is read",
            Frame.ReadMessage(new MemoryStream([3, 0, 0, 0, 0xFF, 0, 0x7B]), default).GetAwaiter().GetResult() is [0xFF, 0, 0x7B] message && IsPinned(message));

        var quota = new Quota(perUser: 2, total: 3);
        Check("a user's share is limited", quota.TryTake("a") && quota.TryTake("a") && !quota.TryTake("a"));
        Check("all shares are limited", quota.TryTake("b") && !quota.TryTake("c"));
        quota.Return("a");
        Check("a share comes back", quota.TryTake("c") && !quota.TryTake("a"));
    }

    private static void Files()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "2026-01-01 10:00:00 Control Channel: of the last session\n");
            var log = OpenVpnLog.Open(path);
            Check("a log starts empty", new FileInfo(path).Length == 0 && log.Refusal == null);
            log.Write("2026-01-01 10:00:00 MANAGEMENT: CMD 'username \"Auth\" \"alice\"'");
            log.Write("Pushed option accepted by filter: 'auth-token SESS_ID_TOKEN'");
            log.Write("PUSH: Received control message: 'PUSH_REPLY,auth-token-user TOKEN,auth-token TOKEN,ping 5'");
            log.Write("PUSH: Received control message: 'PUSH_REPLY,auth-token SESS_ID_,ping 6'");
            log.Write("2026-01-01 10:00:00 AUTH: Received control message: AUTH_FAILED,CRV1:R,E:TOKEN:YWxpY2U=:Enter TOKEN");
            Check("the log tells that the sign-in was refused, and why", log.Refusal!.StartsWith("CRV1:R,E:TOKEN"));
            log.Write("2026-01-01 10:00:00 AUTH: Received control message: AUTH_FAILED");
            Check("or without a reason", log.Refusal == "");
            for (var i = 0; i < 200; i++) log.Write(new string('x', 8000));
            log.Close();
            log.Write("after the end");
            var text = File.ReadAllText(path);
            Check("the log has no token, and what comes after one", !text.Contains("TOKEN") && !text.Contains("YWxpY2U=") && text.Contains(",ping 5'") && text.Contains(",ping 6'"));
            Check("the log has no user name and an end", !text.Contains("alice") && !text.Contains("after") && text.Length is > 1024 * 1024 and < 1100 * 1024);
        }
        finally { File.Delete(path); }
    }

    private static void Address(string name, string address, int prefix, IPNetwork[] others, string code) =>
        Check(name, Code(() => AddressPolicy.Check(new TunnelAddress(IPAddress.Parse(address), prefix), others, null)) == code);

    internal static string Code(Action action)
    {
        try { action(); }
        catch (RefusedException e) { return e.Reply.Code; }
        return "ok";
    }

    internal static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    private static Request ReadBack<T>(T message) => ReadBack<T, Request>(message);

    private static TRead ReadBack<T, TRead>(T message)
    {
        var stream = new MemoryStream();
        Frame.Write(stream, message, default).GetAwaiter().GetResult();
        stream.Position = 0;
        return Frame.Read<TRead>(stream, default).GetAwaiter().GetResult();
    }

    internal static void Check(string name, bool passed)
    {
        count++;
        if (passed) return;
        failures++;
        Console.WriteLine($"FAILED {name}");
    }
}
