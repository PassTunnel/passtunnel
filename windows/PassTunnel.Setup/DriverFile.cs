using System.Globalization;
using System.Text.RegularExpressions;

namespace PassTunnel.Setup;

/// Reads the setup information file (.inf) of a driver. `pnputil` could list the drivers too, but in the language of Windows.
internal static partial class DriverFile
{
    /// Null for every other driver, and for one that this Windows would not give to a device: other programs leave the package for 32-bit Windows on an x64 one
    /// (issue #491).
    public static Driver? Read(string name, string inf, Version windows) =>
        Fits(inf, windows) && DriverVer().Match(inf) is { Success: true } found && Version.TryParse(found.Groups[2].Value, out var version)
            ? new(name, version) { Date = DateOnly.TryParseExact(found.Groups[1].Value, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : default } : null;

    /// Whether it is one for our device, on whatever Windows.
    public static bool IsOpenVpn(string inf) => Model().IsMatch(inf);

    /// Whether a list of models for x64 and this Windows has the device. The name of the list ends with what it is for:
    /// `NTamd64[.Major[.Minor[.ProductType[.SuiteMask[.Build]]]]]`.
    private static bool Fits(string inf, Version windows)
    {
        var fits = false;
        foreach (var line in inf.Split('\n'))
        {
            if (Section().IsMatch(line))
            {
                fits = Models().Match(line) is { Success: true } models && new Version(Number(models, 1), Number(models, 2), Number(models, 3)) <= new Version(windows.Major, windows.Minor, windows.Build);
            }
            else if (fits && Model().IsMatch(line)) return true;
        }
        return false;
    }

    private static int Number(Match models, int group) => int.TryParse(models.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    [GeneratedRegex(@"^[ \t]*\[")]
    private static partial Regex Section();

    [GeneratedRegex(@"^[ \t]*\[[^\]]*\.NTamd64(?:\.([0-9]*)(?:\.([0-9]*)(?:\.[^.\]]*(?:\.[^.\]]*(?:\.([0-9]*))?)?)?)?)?[ \t]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex Models();

    /// `%description%=install-section, hardware-id`
    [GeneratedRegex(@"^[ \t]*[^;=\r\n]+=[^,;=\r\n]+,[ \t]*""?ovpn-dco""?[ \t]*(?:[,;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex Model();

    /// `DriverVer = 05/13/2026,2.8.15.0`
    [GeneratedRegex(@"^[ \t]*DriverVer[ \t]*=[ \t]*([^,; \t\r\n]*)[ \t]*,[ \t]*([0-9]+(?:\.[0-9]+){1,3})[ \t]*(?:[;\r\n]|\z)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DriverVer();
}
