using System.Text.RegularExpressions;

namespace PassTunnel.Shared;

/// What the setup says to the service besides Windows' own words.
public static partial class ServiceControl
{
    /// Stop, but only if nobody is connected. From then on nobody can connect either.
    public const uint StopIfIdle = 128;

    /// The answer to it when somebody is connected (ERROR_BUSY). An older service says ERROR_CALL_NOT_IMPLEMENTED.
    public const uint Busy = 170, NotImplemented = 120;

    /// The end of `WaitForSetup`.
    public const uint Admit = 129;

    /// An argument for the start: no connection until `Admit`, because the setup may still have to stop the service again.
    public const string WaitForSetup = "--wait-for-setup";

    /// Who may do what with the service. It is what Windows gives every service, without the right CR (SERVICE_USER_DEFINED_CONTROL) for who is signed in
    /// (IU) and for other services (SU): with it, everybody could send the two codes above.
    public const string Access = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLORC;;;IU)(A;;CCLCSWLORC;;;SU)";

    /// Whether nobody but SYSTEM and administrators can send the codes. The service listens to them only then.
    /// <param name="access">As Windows writes it. What is not understood here counts as open.</param>
    public static bool IsClosed(string access)
    {
        if (List().Match(access) is not { Success: true } match) return false;
        var (rights, who) = (match.Groups[1].Captures, match.Groups[2].Captures);
        return Enumerable.Range(0, who.Count).All(i => who[i].Value is "SY" or "BA" || rights[i].Value.Chunk(2).All(right => new string(right) is "CC" or "LC" or "SW" or "LO" or "RC"));
    }

    [GeneratedRegex(@"\AD:(?:AI|AR|P)*(?:\(A;;((?:[A-Z]{2})+);;;([A-Z]{2}|S-[0-9-]+)\))+\z")]
    private static partial Regex List();
}
