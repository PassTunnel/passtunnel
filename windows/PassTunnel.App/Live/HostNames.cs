namespace PassTunnel.App.Live;

/// What Windows and `passtunnel-connect.exe` want of the name of a server beyond what the library does (docs/WINDOWS_CONNECT_PROGRAM.md, "Input"). The
/// program would only refuse it at the first connect.
public static class HostNames
{
    private const string Digits = "0123456789", HexDigits = Digits + "abcdefABCDEF";

    /// Null when it is fine.
    /// <param name="host">One that the library has taken: a name or an address, IPv6 without brackets.</param>
    public static string? Problem(string host)
    {
        if (host.Contains(':') || IsIPv4(host)) return null;
        var parts = host.Split('.');
        // Windows reads `127.1` and `0x7f.0x1` as addresses of another form.
        if (IsNumber(parts[^1])) return Texts.ServerHostNumber;
        return host.Length <= 253 && parts.All(IsPart) ? null : Texts.ServerHostParts;
    }

    private static bool IsIPv4(string host) =>
        host.Split('.') is { Length: 4 } parts && parts.All(part => part.Length is >= 1 and <= 3 && !part.AsSpan().ContainsAnyExcept(Digits) && (part.Length == 1 || part[0] != '0') && int.Parse(part) <= 255);

    private static bool IsNumber(string part) =>
        part.Length > 0 && (!part.AsSpan().ContainsAnyExcept(Digits) || part.Length > 1 && part[0] == '0' && part[1] is 'x' or 'X' && !part.AsSpan(2).ContainsAnyExcept(HexDigits));

    private static bool IsPart(string part) =>
        part.Length is >= 1 and <= 63 && part[0] != '-' && part[^1] != '-' && part.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_');
}
