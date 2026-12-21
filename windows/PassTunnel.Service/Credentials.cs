using System.Buffers.Text;
using System.Security.Cryptography;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service;

/// The user name and secret of one session, in memory only, and wiped as soon as they are not needed any more. The app
/// has already put the one-time code into the secret (appended, prepended, or as `SCRV1:` for a static challenge).
internal sealed class Credentials : IDisposable
{
    // The macOS helper's limits, less the byte OpenVPN needs for the end of the text.
    private const int MaxUsername = 512, MaxSecret = 4095;

    /// OpenVPN adds what it reads, 256 bytes at a time, to a buffer of 1024 bytes, and empties that when it is full. So
    /// from 768 bytes on, the start of a line can get lost and the rest be taken for another command.
    private const int MaxLine = 760;

    private readonly byte[] username, secret;
    private readonly bool oneTime;
    private bool isAnswered;

    private Credentials(byte[] username, byte[] secret, bool oneTime)
    {
        this.username = Pinned(username);
        this.secret = Pinned(secret);
        this.oneTime = oneTime;
    }

    /// Null for a profile that does not sign in with a password.
    public static Credentials? From(Request request)
    {
        if (request.Username == null && request.Secret == null && request.OneTime == null) return null;
        if (request is not { Username: { Length: > 0 } username, Secret: { Length: > 0 } secret, OneTime: { } oneTime })
            throw new RefusedException("bad_request", "user name, secret and oneTime go together");
        if (username.Length > MaxUsername || secret.Length > MaxSecret || EscapedLength(username) + 20 > MaxLine)
            throw new RefusedException("credentials_not_allowed", "too long");
        if (username.Concat(secret).Any(value => value is 0 or (byte)'\n' or (byte)'\r'))
            throw new RefusedException("credentials_not_allowed", "line break");
        // OpenVPN would leave these out.
        if (username.Any(value => value is < 32 or 127)) throw new RefusedException("credentials_not_allowed", "control character");
        return new Credentials(username, secret, oneTime);
    }

    /// Writes the answer to OpenVPN's question. A secret with a one-time code is only ever given once.
    public void Answer(Stream management)
    {
        if (oneTime && isAnswered) throw new RefusedException("sign_in_expired", "the server asked for a new one-time code");
        isAnswered = true;
        var answer = Command();
        try { management.Write(answer); }
        finally { CryptographicOperations.ZeroMemory(answer); }
        if (oneTime) Dispose();
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(username);
        CryptographicOperations.ZeroMemory(secret);
    }

    /// The user name quoted as in a config. The secret as Base64 over several lines, which a client of management
    /// version 6 may use, so that its length and characters do not matter.
    private byte[] Command()
    {
        const int base64Line = MaxLine / 4 * 3;
        var lines = (secret.Length + base64Line - 1) / base64Line;
        var buffer = GC.AllocateArray<byte>(
            EscapedLength(username) + Base64.GetMaxEncodedToUtf8Length(secret.Length) + lines + 64, pinned: true);
        var length = 0;
        void Add(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(buffer.AsSpan(length));
            length += bytes.Length;
        }

        Add("username \"Auth\" \""u8);
        foreach (var value in username)
        {
            if (value is (byte)'"' or (byte)'\\') buffer[length++] = (byte)'\\';
            buffer[length++] = value;
        }
        Add("\"\npassword \"Auth\"\n"u8);
        for (var start = 0; start < secret.Length; start += base64Line)
        {
            var part = secret.AsSpan(start, Math.Min(base64Line, secret.Length - start));
            Base64.EncodeToUtf8(part, buffer.AsSpan(length), out _, out var written);
            length += written;
            Add("\n"u8);
        }
        Add("END\n"u8);
        // Exactly the text: what follows it would be commands too.
        var command = GC.AllocateArray<byte>(length, pinned: true);
        buffer.AsSpan(0, length).CopyTo(command);
        CryptographicOperations.ZeroMemory(buffer);
        return command;
    }

    private static int EscapedLength(byte[] text) => text.Length + text.Count(value => value is (byte)'"' or (byte)'\\');

    /// The garbage collector does not move a pinned array, so it leaves no copies behind.
    private static byte[] Pinned(byte[] value)
    {
        var copy = GC.AllocateArray<byte>(value.Length, pinned: true);
        value.CopyTo(copy, 0);
        return copy;
    }
}
