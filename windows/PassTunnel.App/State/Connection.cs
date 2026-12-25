namespace PassTunnel.App.State;

/// The connection of one profile. The service reports `connecting`, `connected` and the failures; waiting for a fresh code
/// is up to the app.
public abstract record Connection
{
    public sealed record None : Connection;

    public sealed record WaitingForCode(int Seconds) : Connection;

    public sealed record Connecting : Connection;

    /// It was lost, and the app makes it again after a while. Nothing of it is there meanwhile.
    /// <param name="Seconds">Until the next try. Null while there is no network.</param>
    public sealed record Reconnecting(int? Seconds) : Connection;

    /// Until the service says that nothing of the connection is left.
    public sealed record Disconnecting : Connection;

    /// <param name="CodeSentAt">When the sign-in went to the service. Null when the app found the connection and does not know.</param>
    /// <param name="Routes">Null when the service did not say, as `DnsServers`.</param>
    /// <param name="ConnectMilliseconds">How long connecting took.</param>
    /// <param name="Excluded">Cisco AnyConnect: networks that go past the tunnel although they are within `Routes`.</param>
    /// <param name="Expires">Cisco AnyConnect: when the server ends it, if it has said so.</param>
    /// <param name="IsBroken">Cisco AnyConnect: the server does not answer, and the service tries to go on with the same session. The routes stay.</param>
    public sealed record Up(
        DateTimeOffset Since, DateTimeOffset? CodeSentAt, string Address, IReadOnlyList<string>? Routes,
        IReadOnlyList<string>? DnsServers, IReadOnlyList<string> DnsDomains, long? ConnectMilliseconds = null,
        IReadOnlyList<string>? Excluded = null, DateTimeOffset? Expires = null, bool IsBroken = false) : Connection;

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
    CodesInDoubt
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
    /// It cannot be beside another connection of this user.
    Conflict,
    /// `config_not_allowed`
    ProfileRefused,
    /// Cisco AnyConnect: the certificate of the server is not trusted, or its key is not the one that the profile trusts.
    NotTrusted,
    /// The server has groups, and the profile names none of them.
    GroupNeeded,
    /// The server asks for a code, and the profile has none for that.
    CodeWanted,
    /// The server asked for a code and got none in the time that it waits.
    CodeTooLate,
    /// Windows and the program for the sign-in take no such name for a server. An older version has saved it.
    WrongServerName,
    /// `adapter_missing` for Cisco AnyConnect, as another program has an older version of the driver.
    OldDriver,
    /// The server wants something that this version does not do.
    SingleSignOn,
    ClientCertificate,
    HostScan,
    /// Anything else, with its reason
    Other
}

/// <param name="Reason">For people: the server's or the service's own words, if it gave any.</param>
/// <param name="SecondsLeft">Of the code, when it was sent.</param>
/// <param name="Line">Of the profile, that the service refused.</param>
/// <param name="IsTemporary">A lost connection, or a try of which it is certain that no sign-in was sent. Only then can the app try again without the
/// user: an account must not get locked by it.</param>
/// <param name="Word">OpenVPN's own word for it, which says something to an IT team alone.</param>
/// <param name="Stopped">For a profile that reconnects by itself: why it did not, or no longer.</param>
/// <param name="Trust">What the user can trust instead. Null when there is nothing to offer.</param>
/// <param name="Pin">The key that the server showed, if it is about that.</param>
/// <param name="Groups">What the user can choose from.</param>
/// <param name="IsKeyChange">The server has another key than the one that the profile trusts, or than at the sign-in.</param>
/// <param name="ServerSays">Cisco AnyConnect: the server's own words at the end of a connection. They can repeat what an earlier sign-in had, and nobody can tell
/// then. So they are for the page alone, and neither in the activity nor in what is copied.</param>
/// <param name="Server">Cisco AnyConnect: the one it was about. The profile can have another by now.</param>
/// <param name="IsUnclear">With `CodeWanted`: the server wants a code, or the password was wrong. It did not say which.</param>
public sealed record Failure(
    FailureKind Kind, bool SignInSent = false, string? Reason = null, int? SecondsLeft = null, ProfileLine? Line = null, bool IsTemporary = false,
    StopReason? Stopped = null, string? Word = null, TrustOffer? Trust = null, string? Pin = null, GroupOffer? Groups = null, bool IsKeyChange = false,
    string? ServerSays = null, string? Server = null, bool IsUnclear = false);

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
