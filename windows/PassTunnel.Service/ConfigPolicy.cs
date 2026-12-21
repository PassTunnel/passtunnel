using System.Security.Cryptography;
using System.Text.Json;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// A config that may run, and what has to go on the command line with it.
internal sealed record CheckedConfig(byte[] Text, string[] TlsVersionMin)
{
    public PullFilter[] PullFilters { get; init; } = [];

    /// `client` or `pull`: the server sends options.
    public bool PullsOptions { get; init; } = true;

    /// `route-nopull`: the server's routes and DNS do not count. OpenVPN drops the routes itself.
    public bool IgnoresPushedRoutes { get; init; }

    /// The words of the profile's own `dns` and `dhcp-option`.
    public string[][] DnsOptions { get; init; } = [];

    public void Wipe() => CryptographicOperations.ZeroMemory(Text);
}

/// The Swift library decides everything about a config, for Windows too, because only its tokenizer reads a line as OpenVPN
/// does. Here its answer is only carried out.
internal static class ConfigPolicy
{
    /// The sanitizer takes up to 2 s for a hostile MiB (docs/WINDOWS_C_INTERFACE.md), so a fraction of that here.
    public const int MaxBytes = 128 * 1024;

    private sealed record Violation(int Line, string Directive, string Reason);

    private sealed record WindowsOptions(
        int[] WithoutEffect, Violation[] Refused, PullFilter[] PullFilters, bool PullsOptions, bool IgnoresPushedRoutes, string[][] DnsOptions);

    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        };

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
                else reader.Skip();
            }
            violations ??= windows?.Refused;
            if (violations is [var first, ..])
            {
                var more = violations.Length > 1 ? $" (and {violations.Length - 1} more)" : "";
                throw new RefusedException(
                    "config_not_allowed", OpenVpnControl.Clean($"line {first.Line}: {first.Directive}: {first.Reason}") + more,
                    // 0 is the profile as a whole.
                    first.Line == 0 ? null : new ConfigLine(first.Line, OpenVpnControl.Clean(first.Directive), OpenVpnControl.Clean(first.Reason)));
            }
            if (output == null || windows == null || tlsVersionMin is not { Length: > 0 })
                throw new InvalidDataException("Unexpected sanitizer result.");
            CheckFilters(windows.PullFilters);
            LeaveOut(windows.WithoutEffect, output);
            var config = new CheckedConfig(output, tlsVersionMin)
            {
                PullFilters = windows.PullFilters, PullsOptions = windows.PullsOptions, IgnoresPushedRoutes = windows.IgnoresPushedRoutes,
                DnsOptions = windows.DnsOptions
            };
            output = null;
            return config;
        }
        finally { CryptographicOperations.ZeroMemory(output); }
    }

    /// They go on the command line, which has room for 32,767 characters, and where a quote or a backslash could end an argument.
    private static void CheckFilters(PullFilter[] filters)
    {
        if (filters.Length > PullFilters.MaxFilters || filters.Any(filter => filter.Text.Length > PullFilters.MaxLength
            || filter.Text.Any(c => c is < ' ' or > '~' or '"' or '\\')))
            throw new RefusedException("config_not_allowed", "pull-filter: too many, too long, or with a character that is not supported");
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
