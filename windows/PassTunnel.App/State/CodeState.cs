using System.Globalization;

namespace PassTunnel.App.State;

/// How a secret makes codes. What is not said is what nearly every server has. The choices are those of the library (`OTPAuthURI`).
public sealed record CodeSettings(int Digits = 6, int Period = 30, string Algorithm = "sha1")
{
    public const int MaxPeriod = 600;

    /// Digits and algorithms in the order in which the user chooses from them.
    public static IReadOnlyList<int> AllDigits { get; } = [6, 7, 8];
    public static IReadOnlyList<string> AllAlgorithms { get; } = ["sha1", "sha256", "sha512"];

    /// "SHA-256"
    public static string NameOf(string algorithm) => algorithm.ToUpperInvariant().Insert(3, "-");

    /// Null for what is no period.
    public static int? ReadPeriod(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= MaxPeriod ? seconds : null;
}

/// What somebody wants to be saved of them. Null keeps what there is.
public sealed record CodeChange(int? Digits, int? Period, string? Algorithm)
{
    public static CodeChange? All(CodeSettings? settings) => settings == null ? null : new(settings.Digits, settings.Period, settings.Algorithm);
}

/// <summary>The one-time code of one moment.</summary>
/// <param name="SecondsLeft">Until <paramref name="Next"/> takes its place.</param>
public sealed record CodeState(string Current, string Next, double SecondsLeft, int Period = 30)
{
    /// The last seconds of a code are amber, and a connect may wait for the next one (`Preferences.freshCodeSeconds` on the Mac).
    public const int FewSeconds = 5;

    public string Grouped => Group(Current);
    public string NextGrouped => Group(Next);
    public int Seconds => (int)Math.Ceiling(SecondsLeft);
    public double Fraction => SecondsLeft / Period;
    public bool IsEnding => Seconds <= FewSeconds;
    public string Spoken => string.Format(Seconds == 1 ? Texts.CodeSpokenOne : Texts.CodeSpokenMany, Spell(Current), Seconds, Spell(Next));

    /// "482913" as "482 913".
    public static string Group(string code) => code.Length < 6 ? code : code[..(code.Length / 2)] + " " + code[(code.Length / 2)..];

    /// For the activity: "482 •••".
    public static string Half(string code) => code[..(code.Length / 2)] + " " + new string('•', code.Length - code.Length / 2);

    /// Digit by digit, so that a screen reader does not say a large number.
    private static string Spell(string code) => string.Join(' ', code.ToCharArray());
}
