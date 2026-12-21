using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PassTunnel.WindowsPrototype;

/// What the service takes over from a caller's profile. Everything else OpenVPN is told is the service's own.
internal sealed record Profile(
    string Host, int Port, string Protocol, string DataCiphers, string TlsVersionMin,
    string Ca, string Cert, string Key);

/// Reads a profile the way OpenVPN does (OVPNSanitizer.swift has the same tokenizer), accepts a short list of
/// directives, and writes a new config from the values. The caller's text never reaches OpenVPN. The product
/// would call the Swift sanitizer; this is a strict subset for the prototype.
internal static partial class ConfigPolicy
{
    /// OpenVPN reads a config with a 256-byte buffer and splits longer lines.
    private const int MaxLineLength = 254;

    private static readonly string[] Ciphers = ["AES-256-GCM", "AES-128-GCM", "CHACHA20-POLY1305"];

    /// Pushed options the tunnel needs, as prefixes. Everything else the server pushes is dropped: routes, DNS,
    /// IPv6, `verb` and whatever a later OpenVPN adds.
    private static readonly string[] AcceptedPushes =
    [
        "ifconfig ", "topology subnet", "route-gateway ", "ping ", "ping-restart ", "peer-id ", "cipher ",
        "protocol-flags ", "key-derivation ", "tun-mtu "
    ];

    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z")]
    private static partial Regex HostPattern();

    public static Profile Parse(string text)
    {
        string? host = null, protocol = null, remoteProtocol = null, ciphers = null, tlsVersion = null;
        var port = 1194;
        var seen = new HashSet<string>();
        var blocks = new Dictionary<string, string>();
        string? open = null;
        var content = new StringBuilder();

        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.Length > MaxLineLength) throw Refuse("line_too_long", "");
            if (line.Any(c => c != '\t' && c is < ' ' or > '~')) throw Refuse("invalid_character", "");

            if (open != null)
            {
                var trimmed = line.Trim();
                if (trimmed == $"</{open}>")
                {
                    blocks[open] = Pem(open, content.ToString());
                    open = null;
                }
                else if (trimmed.StartsWith('<')) throw Refuse("invalid_block", trimmed);
                else content.Append(line).Append('\n');
                continue;
            }

            var tokens = Tokenize(line) ?? throw Refuse("invalid_syntax", "");
            if (tokens.Count == 0) continue;
            var name = tokens[0];
            var isBlock = name is "<ca>" or "<cert>" or "<key>" && tokens.Count == 1;
            if (!isBlock && !IsAllowed(name)) throw Refuse("directive_not_allowed", name);
            if (!seen.Add(name)) throw Refuse("duplicate_directive", name);
            if (isBlock)
            {
                open = name[1..^1];
                content.Clear();
                continue;
            }

            switch (tokens)
            {
                case ["client" or "nobind" or "persist-key" or "persist-tun"]:
                case ["dev", "tun"]:
                case ["remote-cert-tls", "server"]:
                case ["resolv-retry", "infinite"]:
                case ["verb", [>= '0' and <= '9']]:
                    break; // the rendered config decides these
                case ["proto", var value]:
                    protocol = Protocol(value) ?? throw Refuse("invalid_value", name);
                    break;
                case ["remote", var value, .. var rest] when rest.Count <= 2 && HostPattern().IsMatch(value):
                    host = value;
                    if (rest.Count > 0 && (!int.TryParse(rest[0], out port) || port is < 1 or > 65535))
                        throw Refuse("invalid_value", name);
                    if (rest.Count > 1) remoteProtocol = Protocol(rest[1]) ?? throw Refuse("invalid_value", name);
                    break;
                case ["data-ciphers", var value] when value.Split(':').All(Ciphers.Contains):
                    ciphers = value;
                    break;
                case ["tls-version-min", "1.2" or "1.3"]:
                    tlsVersion = tokens[1];
                    break;
                default:
                    throw Refuse("invalid_value", name);
            }
        }

        if (open != null) throw new RefusedException("invalid_block", $"<{open}> is never closed");
        foreach (var required in new[] { "client", "dev", "remote", "<ca>", "<cert>", "<key>" })
            if (!seen.Contains(required)) throw new RefusedException("missing_directive", required);

        return new Profile(
            host!, port, remoteProtocol ?? protocol ?? "udp", ciphers ?? "AES-256-GCM:AES-128-GCM",
            tlsVersion ?? "1.2", blocks["ca"], blocks["cert"], blocks["key"]);

        RefusedException Refuse(string code, string what) =>
            new(code, $"line {number}: {(what.Length > 60 ? what[..60] : what)}".TrimEnd(' ', ':'));
    }

    private static bool IsAllowed(string name) => name is
        "client" or "nobind" or "persist-key" or "persist-tun" or "dev" or "remote-cert-tls" or "resolv-retry"
        or "verb" or "proto" or "remote" or "data-ciphers" or "tls-version-min";

    private static string? Protocol(string value) => value switch
    {
        "udp" or "udp4" or "tcp-client" or "tcp4-client" => value,
        "tcp" => "tcp-client",
        _ => null
    };

    /// Decodes the block and encodes it again, so that nothing but certificates or one key can be in it.
    private static string Pem(string block, string text)
    {
        var output = new StringBuilder();
        var count = 0;
        ReadOnlySpan<char> rest = text;
        while (PemEncoding.TryFind(rest, out var found))
        {
            var label = rest[found.Label].ToString();
            var expected = block == "key"
                ? label is "PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY"
                : label is "CERTIFICATE";
            if (!expected) throw new RefusedException("invalid_pem", block);
            var der = Convert.FromBase64String(rest[found.Base64Data].ToString());
            output.Append(PemEncoding.Write(label, der)).Append('\n');
            count++;
            rest = rest[found.Location.End..];
        }
        var begun = text.Split("-----BEGIN").Length - 1;
        if (count == 0 || count != begun || (block == "key" && count != 1))
            throw new RefusedException("invalid_pem", block);
        return output.ToString();
    }

    /// OpenVPN's parse_line. Null for what OpenVPN refuses: an unknown escape or an unclosed quote.
    internal static List<string>? Tokenize(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var inside = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            var escaped = false;
            if (c == '\\' && quote != '\'')
            {
                if (++i == line.Length) return null;
                c = line[i];
                if (c is not ('\\' or '"' or ' ' or '\t')) return null;
                escaped = true;
            }
            var space = c is ' ' or '\t';
            if (!inside)
            {
                // As in OpenVPN, an escaped space outside a token is still only a space.
                if (space) continue;
                if (!escaped && c is '#' or ';') return tokens;
                inside = true;
                if (!escaped && c is '"' or '\'') quote = c;
                else current.Append(c);
            }
            else if (!escaped && (quote == '\0' ? space : c == quote))
            {
                tokens.Add(current.ToString());
                current.Clear();
                inside = false;
                quote = '\0';
            }
            else current.Append(c);
        }
        if (quote != '\0') return null;
        if (inside) tokens.Add(current.ToString());
        return tokens;
    }

    public static string Render(Profile profile, string adapterName)
    {
        var config = new StringBuilder();
        void Line(string line) => config.Append(line).Append('\n');

        Line("client");
        Line("dev tun");
        Line($"dev-node \"{adapterName}\"");
        Line("topology subnet");
        // OpenVPN changes no network setting and starts no program: the service sets the address itself.
        Line("ifconfig-noexec");
        Line("route-noexec");
        Line("script-security 0");
        Line($"proto {profile.Protocol}");
        Line($"remote {profile.Host} {profile.Port}");
        Line("nobind");
        Line("remote-cert-tls server");
        Line($"tls-version-min {profile.TlsVersionMin}");
        Line($"data-ciphers {profile.DataCiphers}");
        Line("auth-nocache");
        // One try per connect: a lost server ends the process, and the service cleans up and says so.
        Line("remap-usr1 SIGTERM");
        Line("server-poll-timeout 10");
        Line("verb 3");
        // The first filter that matches decides.
        foreach (var prefix in AcceptedPushes) Line($"pull-filter accept \"{prefix}\"");
        Line("pull-filter ignore \"\"");
        config.Append("<ca>\n").Append(profile.Ca).Append("</ca>\n");
        config.Append("<cert>\n").Append(profile.Cert).Append("</cert>\n");
        config.Append("<key>\n").Append(profile.Key).Append("</key>\n");
        return config.ToString();
    }
}
