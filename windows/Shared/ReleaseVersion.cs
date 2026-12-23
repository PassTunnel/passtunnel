using System.Globalization;
using System.Text.RegularExpressions;

namespace PassTunnel.Shared;

/// The version of a release: `1.9.0`, or `1.9.0-beta.2` for a beta of it, which comes before it. No others exist.
public sealed partial record ReleaseVersion(int Major, int Minor, int Patch, int? Beta = null) : IComparable<ReleaseVersion>
{
    /// What the build script takes too. Every version has one way to be written.
    private const string Number = "(0|[1-9][0-9]{0,4})";

    public bool IsBeta => Beta != null;

    public static ReleaseVersion? Parse(string? text)
    {
        if (text == null || Pattern().Match(text) is not { Success: true } match) return null;
        int Part(int group) => int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
        return new(Part(1), Part(2), Part(3), match.Groups[4].Success ? Part(4) : null);
    }

    public int CompareTo(ReleaseVersion? other) => other == null ? 1
        : (Major, Minor, Patch, Beta ?? int.MaxValue).CompareTo((other.Major, other.Minor, other.Patch, other.Beta ?? int.MaxValue));

    public static bool operator >(ReleaseVersion? one, ReleaseVersion? other) => one != null && one.CompareTo(other) > 0;
    public static bool operator <(ReleaseVersion? one, ReleaseVersion? other) => other > one;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}{(Beta is { } beta ? $"-beta.{beta}" : "")}");

    [GeneratedRegex($@"\A{Number}\.{Number}\.{Number}(?:-beta\.([1-9][0-9]{{0,3}}))?\z")]
    private static partial Regex Pattern();
}
