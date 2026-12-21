using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PassTunnel.WindowsPrototype;

/// Hostile inputs for the parts that need no Windows. Every case is one change to a profile that passes, so the
/// change is the only possible reason for the refusal, and the code says which rule refused it.
internal static class PolicyChecks
{
    private static readonly string Pem = PemEncoding.WriteString("CERTIFICATE", new byte[90]);
    private static readonly string Key = PemEncoding.WriteString("PRIVATE KEY", new byte[90]);

    private static readonly string Valid =
        $"client\ndev tun\nproto udp4\nremote vpn.example.com 1194\nverb 9 # comment\n"
        + $"<ca>\nsome text openssl prints\n{Pem}\n</ca>\n<cert>\n{Pem}\n</cert>\n<key>\n{Key}\n</key>\n";

    private static readonly string[] Dangerous =
    [
        "up", "down", "route-up", "route-pre-down", "ipchange", "learn-address", "client-connect",
        "client-disconnect", "client-crresponse", "tls-verify", "auth-user-pass-verify", "tls-crypt-v2-verify",
        "dns-updown", "script-security", "plugin", "engine", "providers", "pkcs11-providers", "show-pkcs11-ids",
        "management", "management-client", "log", "log-append", "status", "writepid", "replay-persist", "tmp-dir",
        "tls-export-cert", "genkey", "ifconfig-pool-persist", "client-config-dir", "config", "cd", "capath",
        "auth-user-pass", "askpass", "pkcs12", "crl-verify", "setenv", "setenv-safe", "dev-node", "win-sys",
        "service", "msg-channel", "mode", "server", "ifconfig", "route", "dhcp-option", "dns", "block-outside-dns",
        "redirect-gateway", "pull-filter", "register-dns", "ignore-unknown-option", "PLUGIN"
    ];

    private static int failures;
    private static int count;

    public static int Run()
    {
        foreach (var name in Dangerous)
        {
            Refused(name, Valid + $"{name} x\n", "directive_not_allowed", name);
            Refused($"quoted {name}", Valid + $"\"{name}\" x\n", "directive_not_allowed", name);
        }
        Refused("single quotes", Valid + "'plugin' x\n", "directive_not_allowed", "plugin");
        Refused("leading dashes", Valid + "--plugin x\n", "directive_not_allowed", "--plugin");
        Refused("leading space", Valid + " \t plugin x\n", "directive_not_allowed", "plugin");
        Refused("escaped leading space", Valid + "\\ plugin x\n", "directive_not_allowed", "plugin");
        Refused("quote inside a word", Valid + "plu\"gin\" x\n", "directive_not_allowed", "plu\"gin\"");
        Refused("escaped letter", Valid + "\\plugin x\n", "invalid_syntax");
        Refused("open quote", Valid + "\"plugin x\n", "invalid_syntax");
        Refused("backslash at the end", Valid + "plugin x\\\n", "invalid_syntax");
        Refused("setenv opt", Valid + "setenv opt plugin x\n", "directive_not_allowed", "setenv");
        Refused("connection block", Valid + "<connection>\nremote vpn.example.com\nplugin x\n</connection>\n",
            "directive_not_allowed", "<connection>");
        Refused("quoted block tag", Valid + "\"<plugin>\"\nx\n</plugin>\n", "directive_not_allowed", "<plugin>");
        Refused("after a block", Valid.Replace("</ca>\n", "</ca>\nplugin x\n"), "directive_not_allowed", "plugin");
        Refused("on the line of the end tag", Valid.Replace("</ca>\n", "</ca> plugin x\n"), "invalid_block");
        Refused("end tag of another block", Valid.Replace("</ca>\n", "</cert>\nplugin x\n</ca>\n"), "invalid_block");
        Refused("block inside a block", Valid.Replace("</ca>\n", "<key>\n</ca>\n"), "invalid_block");
        Refused("end tag in capitals", Valid.Replace("</ca>\n", "</CA>\nplugin x\n</ca>\n"), "invalid_block");
        Refused("open block", Valid.Replace("</key>\n", ""), "invalid_block");
        Refused("file instead of a block", Valid.Replace("<ca>\n", "ca C:\\\\x\n<ca>\n"), "directive_not_allowed", "ca");
        Refused("inline marker", Valid + "ca [inline]\n", "directive_not_allowed", "ca");
        Refused("second block", Valid + $"<ca>\n{Pem}\n</ca>\n", "duplicate_directive", "<ca>");
        Refused("second remote", Valid + "remote vpn.example.com\n", "duplicate_directive", "remote");
        Refused("key in the ca block", Valid.Replace($"openssl prints\n{Pem}", $"openssl prints\n{Key}"), "invalid_pem");
        Refused("no certificate", Valid.Replace($"openssl prints\n{Pem}", "openssl prints"), "invalid_pem");
        Refused("broken second certificate",
            Valid.Replace("</ca>\n", "-----BEGIN CERTIFICATE-----\n*\n-----END CERTIFICATE-----\n</ca>\n"), "invalid_pem");
        Refused("dev with a path", Valid.Replace("dev tun", "dev ..\\\\x"), "invalid_value", "dev");
        Refused("dev tap", Valid.Replace("dev tun", "dev tap"), "invalid_value", "dev");
        Refused("listening protocol", Valid.Replace("udp4", "tcp-server"), "invalid_value", "proto");
        Refused("listening protocol in remote", Valid.Replace("com 1194", "com 1194 tcp-server"), "invalid_value", "remote");
        Refused("option as host", Valid.Replace("vpn.example.com", "--plugin"), "invalid_value", "remote");
        Refused("host with a line break", Valid.Replace("vpn.example.com", "\"vpn\rplugin\""), "invalid_character");
        Refused("port", Valid.Replace("com 1194", "com 0"), "invalid_value", "remote");
        Refused("no encryption", Valid + "data-ciphers AES-256-GCM:none\n", "invalid_value", "data-ciphers");
        Refused("old TLS", Valid + "tls-version-min 1.0\n", "invalid_value", "tls-version-min");
        Refused("NUL", Valid + "verb\0plugin x\n", "invalid_character");
        Refused("byte order mark", "\uFEFF" + Valid, "invalid_character");
        Refused("vertical tab", Valid + "\vplugin x\n", "invalid_character");
        Refused("line OpenVPN would split", Valid + "#" + new string(' ', 254) + "plugin x\n", "line_too_long");
        Refused("no remote", Valid.Replace("remote vpn.example.com 1194\n", ""), "missing_directive", "remote");
        Refused("empty", "", "missing_directive", "client");

        var rendered = ConfigPolicy.Render(ConfigPolicy.Parse(Valid.Replace("\n", "\r\n")), "Adapter Name");
        Check("the valid profile passes and is written anew",
            rendered.Contains("\nremote vpn.example.com 1194\n") && rendered.Contains("\nscript-security 0\n")
            && !rendered.Contains("verb 9") && !rendered.Contains("openssl") && !rendered.Contains('\r'));
        Check("every rendered line fits OpenVPN's buffer", rendered.Split('\n').All(line => line.Length <= 254));
        Check("the last filter drops what no other accepts",
            rendered.Split('\n').Last(line => line.StartsWith("pull-filter")) == "pull-filter ignore \"\"");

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

        const string note = "2026-01-01 10:00:00 ******** NOTE:  Please manually set the IP/netmask of 'A' to ";
        const string end = " (if it is not already set)";
        Check("the address is read from the log",
            OpenVpnLog.Address(note + "10.77.0.2/255.255.255.0" + end) == new TunnelAddress(IPAddress.Parse("10.77.0.2"), 24));
        Check("a pushed text cannot pose as the address line",
            OpenVpnLog.Address("2026-01-01 10:00:00 PUSH: Received control message: '" + note + "10.0.0.2/255.0.0.0" + end) == null);
        Check("a mask with holes is refused", Code(() => OpenVpnLog.Address(note + "10.77.0.2/255.0.255.0" + end)) == "address_not_allowed");
        Check("completion with errors is not completion",
            OpenVpnLog.IsCompleted("2026-01-01 10:00:00 Initialization Sequence Completed")
            && !OpenVpnLog.IsCompleted("2026-01-01 10:00:00 Initialization Sequence Completed With Errors ( see x )"));

        Check("a request survives the pipe format", ReadBack(new Request("connect", Valid)) == new Request("connect", Valid));
        Check("an unknown member is refused", Code(() => ReadBack(new { op = "status", program = "x" })) == "bad_request");
        Check("a huge message is refused by its header", Code(() =>
            Frame.Read<Request>(new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]), default).GetAwaiter().GetResult()) == "message_too_large");

        // The watcher can poll before the new OpenVPN opens --log and truncates the previous run.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "2026-01-01 10:00:00 Initialization Sequence Completed\nold fragment");
            var tail = LogTail.StartSession(path);
            var early = tail.ReadLines().ToArray();
            File.WriteAllText(path, "new\n");
            var fresh = tail.ReadLines().ToArray();
            Check("only the new session's log is read", early.Length == 0 && fresh.SequenceEqual(["new"]));
            File.WriteAllText(path, "");
            Check("a shrinking session log disconnects", Code(() => tail.ReadLines()) == "disconnected");
        }
        finally { File.Delete(path); }

        // Sizes on 64-bit Windows, from the SDK headers.
        Check("native layouts",
            Marshal.SizeOf<Native.StartupInfoEx>() == 112 && Marshal.SizeOf<Native.JobExtendedLimits>() == 144
            && Marshal.SizeOf<Native.UnicastAddressRow>() == 80 && Marshal.SizeOf<Native.ForwardRow>() == 104
            && Marshal.SizeOf<Native.ServiceStatus>() == 28 && Marshal.SizeOf<Native.ServiceTableEntry>() == 16);

        Console.WriteLine($"{count - failures} of {count} policy checks passed");
        return failures == 0 ? 0 : 1;
    }

    private static void Refused(string name, string config, string code, string? detail = null)
    {
        Reply? reply = null;
        try { ConfigPolicy.Parse(config); }
        catch (RefusedException e) { reply = e.Reply; }
        var right = reply?.Code == code
            && (detail == null || reply.Detail == detail || reply.Detail!.EndsWith(": " + detail));
        Check($"{name}: {reply?.ToString() ?? "accepted"}", right);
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
