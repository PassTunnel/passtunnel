using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// A config that may run, and what has to go on the command line with it.
internal sealed record CheckedConfig(byte[] Text, int Verb, string[] TlsVersionMin);

/// The rules for a config are those of the Mac: the Swift sanitizer decides, and its output runs as it is. Only what
/// means something on Windows alone is dealt with here.
internal static class ConfigPolicy
{
    /// The sanitizer takes up to 2 s for a hostile MiB (docs/WINDOWS_C_INTERFACE.md), so a fraction of that here.
    public const int MaxBytes = 128 * 1024;

    private const int DefaultVerb = 3;

    /// Options that change something outside the tunnel, or choose how OpenVPN sets what the service sets itself. They
    /// are common in profiles for Windows, above all `block-outside-dns`, so they are left out instead of refused.
    private static readonly string[] WithoutEffect =
    [
        "block-outside-dns", "register-dns", "dhcp-renew", "dhcp-release", "dhcp-pre-release", "dhcp-internal",
        "rdns-internal", "ip-win32", "route-method", "tap-sleep", "show-net-up", "pause-exit", "windows-driver", "disable-dco"
    ];

    private sealed record Violation(int Line, string Directive, string Reason);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CheckedConfig Check(PassTunnelCore core, byte[] config)
    {
        if (config.Length > MaxBytes) throw new RefusedException("config_too_large", $"over {MaxBytes / 1024} KiB");
        byte[] result;
        try { result = core.Sanitize(config); }
        catch (CoreException e) when (e.Status == CoreStatus.InvalidUtf8)
        {
            throw new RefusedException("config_not_allowed", "not UTF-8");
        }
        try { return Read(result); }
        finally { CryptographicOperations.ZeroMemory(result); }
    }

    /// Reads the sanitizer's JSON without making a string of the config, because a string cannot be wiped.
    internal static CheckedConfig Read(ReadOnlySpan<byte> result)
    {
        byte[]? output = null;
        Violation[]? violations = null;
        string[]? tlsVersionMin = null;
        var verb = DefaultVerb;
        var reader = new Utf8JsonReader(result);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString();
            reader.Read();
            if (name == "output")
            {
                var buffer = GC.AllocateArray<byte>(reader.ValueSpan.Length, pinned: true);
                output = buffer[..reader.CopyString(buffer)];
                CryptographicOperations.ZeroMemory(buffer);
            }
            else if (name == "violations") violations = JsonSerializer.Deserialize<Violation[]>(ref reader, Json);
            else if (name == "tls_version_min") tlsVersionMin = JsonSerializer.Deserialize<string[]>(ref reader, Json);
            else if (name == "verb") verb = reader.GetInt32();
            else reader.Skip();
        }
        if (violations is [var first, ..])
        {
            var more = violations.Length > 1 ? $" (and {violations.Length - 1} more)" : "";
            throw new RefusedException(
                "config_not_allowed", OpenVpnControl.Clean($"line {first.Line}: {first.Directive}: {first.Reason}") + more);
        }
        if (output == null || tlsVersionMin is not { Length: > 0 }) throw new InvalidDataException("Unexpected sanitizer result.");
        return new CheckedConfig(ForWindows(output), verb, tlsVersionMin);
    }

    /// Changes the config in place: a line without effect becomes a comment, so that every other line keeps its number.
    /// Lines in blocks are looked at like all others, because the options of `<connection>` are in one.
    internal static byte[] ForWindows(byte[] config)
    {
        for (var start = 0; start < config.Length;)
        {
            var end = Array.IndexOf(config, (byte)'\n', start);
            if (end < 0) end = config.Length;
            var line = config.AsSpan(start, end - start);
            start = end + 1;
            // An option's name is always there as it is, never escaped, so key material never becomes a string.
            if (!MightConcernWindows(line)) continue;
            if (Tokenize(Encoding.Latin1.GetString(line).TrimEnd('\r')) is not { Count: > 0 } tokens) continue;
            if (tokens is ["setenv" or "--setenv", "opt", _, ..]) tokens = tokens[2..];
            var name = tokens[0].StartsWith("--") ? tokens[0][2..] : tokens[0];
            if (WithoutEffect.Contains(name))
            {
                line.Fill((byte)' ');
                line[0] = (byte)'#';
            }
            else if (name == "cryptoapicert")
                throw new RefusedException("config_not_allowed", "cryptoapicert: the service must not use the machine's certificates");
            else if (name is "redirect-gateway" or "redirect-private" && tokens.Contains("block-local"))
                throw new RefusedException("config_not_allowed", $"{name}: block-local is not supported");
        }
        return config;
    }

    private static bool MightConcernWindows(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf("cryptoapicert"u8) >= 0 || line.IndexOf("block-local"u8) >= 0) return true;
        Span<byte> name = stackalloc byte[32];
        foreach (var option in WithoutEffect)
            if (line.IndexOf(name[..Encoding.ASCII.GetBytes(option, name)]) >= 0) return true;
        return false;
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
}
