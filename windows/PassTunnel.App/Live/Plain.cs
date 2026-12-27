using System.Globalization;

namespace PassTunnel.App.Live;

/// Text and times for a terminal, a log and JSON.
internal static class Plain
{
    /// What a server says. An explanation with our own words around it can be longer.
    private const int Longest = 200, LongestReason = 600;

    /// On one line, not endless, and without anything that could steer a terminal or turn the order of its letters around. Null if nothing is left.
    public static string? Line(string? text, int longest = Longest)
    {
        if (text == null) return null;
        var line = Harmless(text).Trim();
        return line.Length == 0 ? null : line.Length <= longest ? line : line[..longest] + "…";
    }

    public static string? Reason(string? text) => Line(text, LongestReason);

    public static string Harmless(string text) => string.Concat(text.Select(letter => IsHarmless(letter) ? letter : ' '));

    /// Words of somebody else, so that nobody takes them for those of PassTunnel. Null if there are none.
    public static string? Quote(string? text) => Reason(text) is { } line ? $"“{line.Replace('“', '"').Replace('”', '"')}”" : null;

    private static bool IsHarmless(char letter) =>
        !char.IsControl(letter) && letter is not ('\u061C' or (>= '\u200E' and <= '\u200F') or (>= '\u2028' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\uFEFF');

    /// "2026-12-21T09:41:10Z"
    public static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    public static DateTimeOffset? Time(string? utc) =>
        DateTimeOffset.TryParseExact(utc, Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private const string Format = "yyyy-MM-dd'T'HH:mm:ss'Z'";
}
