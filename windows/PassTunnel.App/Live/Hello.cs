namespace PassTunnel.App.Live;

/// What became of a question of Windows Hello. None of them says that anything is damaged.
public enum HelloOutcome
{
    Confirmed,
    /// The user said no, or whoever asked no longer wants to know.
    Cancelled,
    /// Windows cannot ask now: no PIN is set up, a policy forbids it, this is not the user's desktop, or something went wrong. It may work later.
    Unavailable,
    /// The key is not there any more, for example because the Windows PIN was reset. What was encrypted with it is lost.
    KeyMissing
}

/// `Detail` is for the log: what Windows said, without anything about the user.
public readonly record struct HelloAnswer(HelloOutcome Outcome, byte[]? PublicKey = null, byte[]? Signature = null, string? Detail = null);

/// Windows Hello, for the key `PassTunnel` of this user of Windows. The checks have another one.
///
/// Nothing here runs on the caller's thread for long, and none of it throws. Only one question is there at a time: the next one waits for it.
public interface IHello
{
    /// Whether Windows could ask. Asks nobody. It may change while the app runs.
    Task<bool> IsAvailable();

    /// Opens the key, or makes it when there is none. Making it asks the user. One that is there is never replaced: everything that was encrypted with
    /// it would be lost. Confirmed comes with `PublicKey` (SubjectPublicKeyInfo).
    Task<HelloAnswer> Prepare(CancellationToken cancel);

    /// Asks the user and signs `challenge` with the key. Makes none. Confirmed comes with `PublicKey` and `Signature`; the signature is a secret, in an
    /// array of `SecretBytes` that the caller wipes.
    Task<HelloAnswer> Sign(byte[] challenge, CancellationToken cancel);
}
