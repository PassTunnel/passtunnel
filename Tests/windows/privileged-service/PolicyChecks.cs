using System.Net;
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
        WindowsOptions();
        if (library != null) Sanitizer(new PassTunnelCore(Path.GetFullPath(library)));
        Arguments();
        SignIn();
        Management();
        Addresses();
        Pipe();
        Files();

        // Sizes on 64-bit Windows, from the SDK headers.
        Check("native layouts",
            Marshal.SizeOf<Native.StartupInfoEx>() == 112 && Marshal.SizeOf<Native.JobExtendedLimits>() == 144
            && Marshal.SizeOf<Native.UnicastAddressRow>() == 80 && Marshal.SizeOf<Native.ForwardRow>() == 104
            && Marshal.SizeOf<Native.InterfaceRow>() == 168 && Marshal.SizeOf<Native.TcpRow>() == 24
            && Marshal.SizeOf<Native.MandatoryLabel>() == 16
            && Marshal.SizeOf<Native.ServiceStatus>() == 28 && Marshal.SizeOf<Native.ServiceTableEntry>() == 16);

        var scope = library == null ? ", without the sanitizer" : "";
        Console.WriteLine($"{count - failures} of {count} policy checks passed{scope}");
        return failures == 0 ? 0 : 1;
    }

    private static void WindowsOptions()
    {
        static string Windows(string text) => Encoding.UTF8.GetString(ConfigPolicy.ForWindows(Encoding.UTF8.GetBytes(text)));
        static string[] Active(string text) => [.. Windows(text).Split('\n').Where(line => !line.StartsWith('#'))];

        Check("a profile without Windows options stays as it is", Windows(Valid) == Valid);
        foreach (var line in new[]
        {
            "block-outside-dns", "setenv opt block-outside-dns", "\"block-outside-dns\"", "--block-outside-dns", " \tregister-dns\r",
            "'ip-win32' netsh", "ip-win32 dynamic", "route-method exe", "dhcp-renew", "pause-exit", "windows-driver wintun",
            "disable-dco", "register-dns # comment", "\\ register-dns"
        })
        {
            Check($"{line.Trim()} has no effect", Active($"client\n{line}\ndev tun").SequenceEqual(["client", "dev tun"]));
            Check($"{line.Trim()} at the end", Active($"client\n{line}").SequenceEqual(["client"]));
            Check($"{line.Trim()} in a connection block",
                Active($"<connection>\n{line}\n</connection>\n").SequenceEqual(["<connection>", "</connection>", ""]));
        }
        foreach (var line in new[] { "# block-outside-dns", "remote register-dns", "setenv UV_x block-outside-dns", "register-dns-x" })
            Check($"{line} stays", Windows($"{line}\ndev tun\n") == $"{line}\ndev tun\n");
        foreach (var line in new[]
        {
            "cryptoapicert SUBJ:x", "\"cryptoapicert\" SUBJ:x", "setenv opt cryptoapicert SUBJ:x", "--cryptoapicert SUBJ:x",
            "redirect-gateway def1 block-local", "redirect-private \"block-local\""
        })
            Check($"{line} is refused", Code(() => Windows($"client\n{line}\n")) == "config_not_allowed");
        Check("redirect-gateway stays", Windows("redirect-gateway def1\n") == "redirect-gateway def1\n");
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
        Check("its verb and TLS version are found", valid.Verb == 9 && valid.TlsVersionMin is ["1.2", ..]);
        Check("without a verb it is 3", Checked(Valid.Replace("verb 9 # comment\n", "")).Verb == 3);
        Check("line ends of Windows pass", Encoding.UTF8.GetString(Checked(Valid.Replace("\n", "\r\n")).Text).Contains("dev tun\r\n"));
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
        var config = new CheckedConfig([], 9, ["1.2"]);
        var arguments = OpenVpnArguments.For(config, "PassTunnel", 5000, signsIn: true);
        var configAt = Array.IndexOf(arguments, "--config");
        Check("the config comes on standard input", arguments[configAt + 1] == "stdin");
        Check("the last filter drops what no other accepts, and all are before the config",
            Array.LastIndexOf(arguments, "--pull-filter") is var last && last < configAt && arguments[last + 1] == "ignore" && arguments[last + 2] == "");
        foreach (var name in new[] { "--script-security", "--ifconfig-noexec", "--route-noexec", "--auth-retry", "--verb", "--dev-node" })
            Check($"{name} wins over the config", Array.IndexOf(arguments, name) > configAt);
        Check("the log level is limited", arguments[Array.IndexOf(arguments, "--verb") + 1] == "4");
        Check("no argument can end its quotes", !arguments.Any(argument => argument.Contains('"') || argument.EndsWith('\\')));
        Check("without a sign-in, OpenVPN is not told to ask",
            !OpenVpnArguments.For(config, "PassTunnel", 5000, signsIn: false).Contains("--auth-user-pass"));
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static Credentials Given(string user, string secret, bool oneTime = true) =>
        Credentials.From(new Request("connect", [], Bytes(user), Bytes(secret), oneTime))!;

    private static void SignIn()
    {
        static string Answer(Credentials credentials)
        {
            var stream = new MemoryStream();
            credentials.Answer(stream);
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
        Check("a one-time code is not given twice", Code(() => once.Answer(second)) == "sign_in_expired" && second.Length == 0);
        var kept = Given("alice", "password", oneTime: false);
        Check("a password is", Answer(kept) == Answer(kept));

        var request = new Request("connect", Bytes("config"), Bytes("alice"), Bytes("secret"), true);
        request.Wipe();
        Check("a request can be wiped", request.Config!.Concat(request.Username!).Concat(request.Secret!).All(value => value == 0));
    }

    private const string Greeting = ">INFO:OpenVPN Management Interface Version 6 -- type 'help' for more info";

    private static void Management()
    {
        static (OpenVpnControl Control, MemoryStream Sent) New(Credentials? credentials = null, bool greeted = true)
        {
            var sent = new MemoryStream();
            var control = new OpenVpnControl(sent, credentials);
            if (greeted) control.Handle(Greeting);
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

        Check("OpenVPN is released after the greeting",
            Encoding.ASCII.GetString(New().Sent.ToArray()) == "version 6\nstate on\nhold release\n");
        Check("an old OpenVPN", Code(() => New(greeted: false).Control.Handle(Greeting.Replace("6", "5"))) == "openvpn_not_supported");
        Check("something else", Code(() => New(greeted: false).Control.Handle("SSH-2.0")) == "openvpn_not_supported");

        const string need = ">PASSWORD:Need 'Auth' username/password";
        Check("the first question is answered", After(need) == "ok");
        Check("the second is not", After(need, need) == "sign_in_expired");
        Check("a question without credentials", Code(() => New().Control.Handle(need)) == "credentials_missing");
        Check("a question for the key's password", After(">PASSWORD:Need 'Private Key' password") == "credentials_not_supported");
        Check("a proxy's question", After(">PASSWORD:Need 'HTTP Proxy' username/password") == "credentials_not_supported");
        Check("a refused sign-in", After(need, ">PASSWORD:Verification Failed: 'Auth'") == "sign_in_refused");
        Check("the server's reason", Detail(">PASSWORD:Verification Failed: 'Auth' ['wrong \u001B[2J code']") == "wrong ?[2J code");
        Check("a challenge is not shown", !Detail(">PASSWORD:Verification Failed: 'Auth' ['CRV1:R,E:SECRET:YWxpY2U=:Code']").Contains("SECRET"));
        Check("a session token is ignored", After(need, ">PASSWORD:Auth-Token:SESS_ID_x") == "ok");
        Check("a refused command is not repeated", Detail("ERROR: unknown command [c2VjcmV0]") == "OpenVPN refused a command");

        var (up, _) = New();
        foreach (var line in new[]
        {
            ">UPDOWN:ENV,ifconfig_local=10.0.0.1", ">UPDOWN:UP", ">UPDOWN:ENV,tun_mtu=1400", ">UPDOWN:ENV,ifconfig_local=10.77.0.2",
            ">UPDOWN:ENV,X509_0_CN=a=b", ">UPDOWN:ENV,ifconfig_netmask=255.255.255.0"
        })
            up.Handle(line);
        Check("the address counts once it is complete", up.Address == null);
        up.Handle(">UPDOWN:ENV,END");
        Check("the address and MTU are read", up.Address == new TunnelAddress(IPAddress.Parse("10.77.0.2"), 24) && up.Mtu == 1400);
        up.Handle(">STATE:1,CONNECTED,ERROR,10.77.0.2,,,,");
        Check("connected with errors is not connected", !up.IsCompleted);
        up.Handle(">STATE:1,CONNECTED,SUCCESS,10.77.0.2,192.0.2.1,1194,,");
        Check("connected", up.IsCompleted);
        up.Handle(">STATE:1,EXITING,tls-error,,,,,");
        Check("the reason for the end", up.ExitReason == "tls-error");

        var lines = new List<string>();
        new LineReader(new MemoryStream(Bytes("one\r\n" + new string('x', 9000) + "\ntwo\nnot finished")), lines.Add).Finish();
        Check("lines are split, and long ones cut", lines.Count == 3 && lines[0] == "one" && lines[1].Length == 8192 && lines[2] == "two");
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
        Check("an IPv6 address is refused", Code(() => AddressPolicy.Parse("fd00::2", "255.255.255.0")) == "address_not_allowed");
        Check("no address is refused", Code(() => AddressPolicy.Parse(null, "255.255.255.0")) == "address_not_allowed");
        Check("an older topology is refused", Code(() => AddressPolicy.Parse("10.77.0.2", null)) == "topology_not_supported");
        foreach (var mtu in new[] { null, "", "x", "575", "1501", "-1", "99999999999" })
            Check($"MTU {mtu}", Code(() => AddressPolicy.ParseMtu(mtu)) == "mtu_not_allowed");
    }

    private static void Pipe()
    {
        var sent = new Request("connect", Bytes(Valid + "+/=\u00E7"), Bytes("alice"), [0xFB, 0xFF, 0xFE], true);
        var received = ReadBack(sent);
        Check("a request survives the pipe format",
            received.Op == sent.Op && received.OneTime == true && received.Config!.SequenceEqual(sent.Config!)
            && received.Username!.SequenceEqual(sent.Username!) && received.Secret!.SequenceEqual(sent.Secret!));
        Check("the largest allowed request fits",
            Code(() => ReadBack(new Request("connect", new byte[ConfigPolicy.MaxBytes], new byte[512], new byte[4095], true))) == "ok");
        Check("an unknown member is refused", Code(() => ReadBack(new { op = "status", program = "x" })) == "bad_request");
        Check("a request without an operation", Code(() => ReadBack(new { config = "" })) == "bad_request");
        Check("a config that is not Base64", Code(() => ReadBack(new { op = "connect", config = "client\n" })) == "bad_request");
        Check("a huge message is refused by its header", Code(() =>
            Frame.Read<Request>(new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]), default).GetAwaiter().GetResult()) == "message_too_large");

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
            var log = new OpenVpnLog(path);
            Check("a log starts empty", new FileInfo(path).Length == 0 && !log.ReachedSignIn);
            log.Write("2026-01-01 10:00:00 MANAGEMENT: CMD 'username \"Auth\" \"alice\"'");
            log.Write("2026-01-01 10:00:00 Control Channel: TLSv1.3");
            Check("the log tells that the sign-in was sent", log.ReachedSignIn && !log.SignInRefused);
            log.Write("2026-01-01 10:00:00 AUTH: Received control message: AUTH_FAILED");
            Check("the log tells that it was refused", log.SignInRefused);
            for (var i = 0; i < 200; i++) log.Write(new string('x', 8000));
            log.Close();
            log.Write("after the end");
            var text = File.ReadAllText(path);
            Check("the log has no user name and an end", !text.Contains("alice") && !text.Contains("after") && text.Length is > 1024 * 1024 and < 1100 * 1024);
        }
        finally { File.Delete(path); }
    }

    private static void Address(string name, string address, int prefix, IPNetwork[] others, string code) =>
        Check(name, Code(() => AddressPolicy.Check(new TunnelAddress(IPAddress.Parse(address), prefix), others)) == code);

    private static string Code(Action action)
    {
        try { action(); }
        catch (RefusedException e) { return e.Reply.Code; }
        return "ok";
    }

    private static Request ReadBack<T>(T message)
    {
        var stream = new MemoryStream();
        Frame.Write(stream, message, default).GetAwaiter().GetResult();
        stream.Position = 0;
        return Frame.Read<Request>(stream, default).GetAwaiter().GetResult();
    }

    private static void Check(string name, bool passed)
    {
        count++;
        if (passed) return;
        failures++;
        Console.WriteLine($"FAILED {name}");
    }
}
