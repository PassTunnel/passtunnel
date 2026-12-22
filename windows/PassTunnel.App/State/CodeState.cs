namespace PassTunnel.App.State;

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
