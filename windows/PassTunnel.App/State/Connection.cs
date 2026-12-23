namespace PassTunnel.App.State;

/// The connection of one profile. The service reports `connecting`, `connected` and the failures; waiting for a fresh code
/// is up to the app.
public abstract record Connection
{
    public sealed record None : Connection;

    public sealed record WaitingForCode(int Seconds) : Connection;

    public sealed record Connecting : Connection;

    /// Until the service says that nothing of the connection is left.
    public sealed record Disconnecting : Connection;

    /// <param name="CodeSentAt">When the sign-in went to the service. Null when the app found the connection and does not know.</param>
    /// <param name="Routes">Null when the service did not say, as `DnsServers`.</param>
    /// <param name="ConnectMilliseconds">How long connecting took.</param>
    public sealed record Up(
        DateTimeOffset Since, DateTimeOffset? CodeSentAt, string Address, IReadOnlyList<string>? Routes,
        IReadOnlyList<string>? DnsServers, IReadOnlyList<string> DnsDomains, long? ConnectMilliseconds = null) : Connection;

    public sealed record Failed(Failure Failure) : Connection;
}

/// How the last connection of a profile ended, or the last try. Also from before the app was started.
/// <param name="Why">In a few words, if they are known.</param>
public sealed record LastEnd(DateTimeOffset At, bool WasUp, string? Why);

/// Why a connect or a connection ended, grouped by what the user can do about it.
public enum FailureKind
{
    /// `sign_in_refused`
    SignInRejected,
    /// `connect_failed` with a timeout or a lost server
    Unreachable,
    /// `sign_in_expired`
    SignInExpired,
    /// Nobody answers on the service's pipe.
    ServiceNotRunning,
    /// This user is not in the group whose members may use the service.
    NoAccess,
    /// `disconnected`: it was connected, and nobody asked for the end.
    Dropped,
    /// Windows cannot decrypt what was saved.
    Unreadable,
    /// `in_use`
    InUse,
    /// `config_not_allowed`
    ProfileRefused,
    /// Anything else, with its reason
    Other
}

/// <param name="Reason">For people: the server's or the service's own words, if it gave any.</param>
/// <param name="SecondsLeft">Of the code, when it was sent.</param>
/// <param name="Line">Of the profile, that the service refused.</param>
public sealed record Failure(
    FailureKind Kind, bool SignInSent = false, string? Reason = null, int? SecondsLeft = null, ProfileLine? Line = null);

/// <summary>A line of an OpenVPN profile that PassTunnel does not use.</summary>
public sealed record ProfileLine(int Number, string Text)
{
    public string Label => string.Format(Texts.Line, Number);
}

public enum Tone { Normal, Good, Waiting, Bad }

/// <summary>An entry of a profile's activity: what the app did and heard, without a password and with half a code at most.</summary>
public sealed record ActivityEntry(DateTimeOffset At, string Text, Tone Tone = Tone.Normal)
{
    public string Time => At.ToString("HH:mm:ss");
    public bool IsGood => Tone == Tone.Good;
    public bool IsWaiting => Tone == Tone.Waiting;
    public bool IsBad => Tone == Tone.Bad;
}
