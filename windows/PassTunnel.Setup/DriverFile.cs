using System.Text.RegularExpressions;

namespace PassTunnel.Setup;

/// Reads the setup information file (.inf) of a driver. `pnputil` could list the drivers too, but in the language of Windows.
internal static partial class DriverFile
{
    public const string HardwareId = "ovpn-dco";

    /// Null for every other driver.
    public static Version? VersionOf(string inf) =>
        Model().IsMatch(inf) && DriverVer().Match(inf) is { Success: true } found && Version.TryParse(found.Groups[1].Value, out var version) ? version : null;

    /// `%description%=install-section, hardware-id`
    [GeneratedRegex(@"^[ \t]*[^;=\r\n]+=[^,;=\r\n]+,[ \t]*""?ovpn-dco""?[ \t]*(?:[,;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Model();

    /// `DriverVer = 05/13/2026,2.8.15.0`
    [GeneratedRegex(@"^[ \t]*DriverVer[ \t]*=[^,;\r\n]*,[ \t]*([0-9]+(?:\.[0-9]+){1,3})[ \t]*(?:[;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DriverVer();
}
