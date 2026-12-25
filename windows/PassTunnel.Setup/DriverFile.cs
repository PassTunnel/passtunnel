using System.Globalization;
using System.Text.RegularExpressions;

namespace PassTunnel.Setup;

/// Reads the setup information file (.inf) of a driver. `pnputil` could list the drivers too, but in the language of Windows.
internal static partial class DriverFile
{
    /// Null for every other driver than ovpn-dco.
    public static Driver? Read(string name, string inf) => Read(name, inf, Model());

    /// Null for every other driver than tap-windows6.
    public static Driver? ReadTap(string name, string inf) => Read(name, inf, TapModel());

    private static Driver? Read(string name, string inf, Regex model) =>
        model.IsMatch(inf) && DriverVer().Match(inf) is { Success: true } found && Version.TryParse(found.Groups[2].Value, out var version)
            ? new(name, version) { Date = DateOnly.TryParseExact(found.Groups[1].Value, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : default } : null;

    /// `%description%=install-section, hardware-id`
    [GeneratedRegex(@"^[ \t]*[^;=\r\n]+=[^,;=\r\n]+,[ \t]*""?ovpn-dco""?[ \t]*(?:[,;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Model();

    [GeneratedRegex(@"^[ \t]*[^;=\r\n]+=[^,;=\r\n]+,[ \t]*""?(?:root\\)?tap0901""?[ \t]*(?:[,;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex TapModel();

    /// `DriverVer = 05/13/2026,2.8.15.0`
    [GeneratedRegex(@"^[ \t]*DriverVer[ \t]*=[ \t]*([^,; \t\r\n]*)[ \t]*,[ \t]*([0-9]+(?:\.[0-9]+){1,3})[ \t]*(?:[;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DriverVer();
}
