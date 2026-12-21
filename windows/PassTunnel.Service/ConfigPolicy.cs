using System.Security.Cryptography;
using System.Text.Json;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// A config that may run, and what has to go on the command line with it.
internal sealed record CheckedConfig(byte[] Text, int Verb, string[] TlsVersionMin)
{
    public void Wipe() => CryptographicOperations.ZeroMemory(Text);
}

/// The Swift library decides everything about a config, for Windows too, because only its tokenizer reads a line as OpenVPN
/// does. Here its answer is only carried out.
internal static class ConfigPolicy
{
    /// The sanitizer takes up to 2 s for a hostile MiB (docs/WINDOWS_C_INTERFACE.md), so a fraction of that here.
    public const int MaxBytes = 128 * 1024;

    private const int DefaultVerb = 3;

    private sealed record Violation(int Line, string Directive, string Reason);

    private sealed record WindowsOptions(int[] WithoutEffect, Violation[] Refused);

    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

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
        try
        {
            Violation[]? violations = null;
            string[]? tlsVersionMin = null;
            WindowsOptions? windows = null;
            var verb = DefaultVerb;
            var reader = new Utf8JsonReader(result);
            reader.Read();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                if (name == "output") output = Pinned.ReadString(ref reader);
                else if (name == "violations") violations = JsonSerializer.Deserialize<Violation[]>(ref reader, Json);
                else if (name == "windows") windows = JsonSerializer.Deserialize<WindowsOptions>(ref reader, Json);
                else if (name == "tls_version_min") tlsVersionMin = JsonSerializer.Deserialize<string[]>(ref reader, Json);
                else if (name == "verb") verb = reader.GetInt32();
                else reader.Skip();
            }
            violations ??= windows?.Refused;
            if (violations is [var first, ..])
            {
                var more = violations.Length > 1 ? $" (and {violations.Length - 1} more)" : "";
                throw new RefusedException(
                    "config_not_allowed", OpenVpnControl.Clean($"line {first.Line}: {first.Directive}: {first.Reason}") + more);
            }
            if (output == null || windows == null || tlsVersionMin is not { Length: > 0 })
                throw new InvalidDataException("Unexpected sanitizer result.");
            LeaveOut(windows.WithoutEffect, output);
            var config = new CheckedConfig(output, verb, tlsVersionMin);
            output = null;
            return config;
        }
        finally { CryptographicOperations.ZeroMemory(output); }
    }

    /// Makes comments of these lines, in place, so that every other line keeps its number.
    private static void LeaveOut(int[] lines, byte[] config)
    {
        var number = 1;
        var start = 0;
        foreach (var wanted in lines)
        {
            for (; number < wanted; number++) start = Array.IndexOf(config, (byte)'\n', start) + 1;
            var end = Array.IndexOf(config, (byte)'\n', start);
            var line = config.AsSpan(start, (end < 0 ? config.Length : end) - start);
            line.Fill((byte)' ');
            line[0] = (byte)'#';
        }
    }
}
