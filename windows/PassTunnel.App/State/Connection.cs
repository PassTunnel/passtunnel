namespace PassTunnel.App.State;

/// The connection of one profile. The service reports `connecting`, `connected` and the failures; waiting for a fresh code
/// is up to the app.
public abstract record Connection
{
    public sealed record None : Connection;

    public sealed record WaitingForCode(int Seconds) : Connection;

    public sealed record Connecting : Connection;

    /// Windows Hello asks. Nothing was ended or sent yet.
    /// <param name="Server">Where the password goes, from the configuration itself: Windows does not say what it asks for.</param>
    public sealed record Confirming(string Server) : Connection;

    /// It was lost, and the app makes it again after a while. Nothing of it is there meanwhile.
    /// <param name="Seconds">Until the next try. Null while there is no network.</param>
    public sealed record Reconnecting(int? Seconds) : Connection;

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

/// While a lost connection is made again, from the first wait until it is up or given up.
/// <param name="Try">The one that waits or runs, counted from 1. From 1 again when the network is another one.</param>
public sealed record Reconnect(int Try)
{
    public const int MaxTries = 10;
}

/// Why the app does not make a lost connection again by itself, although the user wants that.
public enum StopReason
{
    TriesUsed,
    /// The server refused the sign-in.
    Refused,
    /// The sign-in was sent, and nobody knows what the server made of it.
    InDoubt,
    /// The server wants a new sign-in.
    AskedAgain,
    /// It drops again soon after each try.
    Unstable,
    /// Of another user, or of another profile.
    OtherConnection,
    /// It did not get lost: something ended it.
    NotLost,
    /// Something on this PC that another try does not put right.
    NoUse,
    /// The user asked for its end before, or this app does not know whether that was so.
    Unwanted,
    /// Nobody knows which codes were sent already.
    CodesInDoubt,
    /// Windows Hello has to ask first, and this app has not kept what was confirmed before: it was started since, the PC slept, or the command has connected.
    NeedsConfirmation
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
    /// The profile is protected, and `Failure.Refused` says why it cannot be used.
    NotConfirmed,
    /// `in_use`
    InUse,
    /// It cannot be beside another connection of this user.
    Conflict,
    /// `config_not_allowed`
    ProfileRefused,
    /// Anything else, with its reason
    Other
}

/// Why a protected profile's password and code secret cannot be used or saved. Nothing was changed or sent then.
public enum Refusal
{
    /// The user said no, or Windows cannot ask now: no PIN is set up, a policy forbids it, or this is not the user's desktop.
    Cancelled, Unavailable,
    /// The key is gone, or another one has its place. What is saved is lost, and the user can enter it again.
    KeyLost,
    /// Windows Hello of this PC does not sign as this needs it: always the same for the same question.
    Unusable,
    /// Somebody else has changed the configuration or the encrypted data.
    Altered,
    /// The profile was changed or deleted since the user has seen it or was asked.
    Changed,
    /// The PC has slept since the answer.
    Slept
}

/// <param name="Reason">For people: the server's or the service's own words, if it gave any.</param>
/// <param name="SecondsLeft">Of the code, when it was sent.</param>
/// <param name="Line">Of the profile, that the service refused.</param>
/// <param name="IsTemporary">A lost connection, or a try of which it is certain that no sign-in was sent. Only then can the app try again without the
/// user: an account must not get locked by it.</param>
/// <param name="Word">OpenVPN's own word for it, which says something to an IT team alone.</param>
/// <param name="Stopped">For a profile that reconnects by itself: why it did not, or no longer.</param>
/// <param name="Refused">For `NotConfirmed`.</param>
public sealed record Failure(
    FailureKind Kind, bool SignInSent = false, string? Reason = null, int? SecondsLeft = null, ProfileLine? Line = null, bool IsTemporary = false,
    StopReason? Stopped = null, string? Word = null, Refusal? Refused = null);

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
