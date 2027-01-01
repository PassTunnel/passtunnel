using System.Security.Cryptography;
using System.Text;

namespace PassTunnel.App.Live;

/// Encrypts for this user of Windows. The checks have another one, so that they run without Windows.
public interface IProtector
{
    byte[] Protect(ReadOnlySpan<byte> secret, string purpose);

    /// Into an array that `SecretBytes.Wipe` clears.
    /// <exception cref="CryptographicException">Not encrypted by this user, for this purpose, or damaged.</exception>
    byte[] Unprotect(ReadOnlySpan<byte> data, string purpose);

    /// The length of what `Seal` takes is a multiple of this.
    const int Block = 16;

    /// Encrypts in place what stays in the memory of this process, and only until it ends.
    void Seal(Span<byte> memory);
    void Unseal(Span<byte> memory);
}

/// Passwords, code secrets and profiles with their private keys: in arrays that the garbage collector does not move, so that
/// wiping one leaves no copy. What a text field holds is a string of .NET, which nobody can wipe.
public static class SecretBytes
{
    public static byte[] New(int length)
    {
        var made = GC.AllocateArray<byte>(length, pinned: true);
        Made?.Invoke(made);
        return made;
    }

    /// For the checks, which look whether each of them was wiped.
    internal static Action<byte[]>? Made { get; set; }

    public static byte[] Copy(ReadOnlySpan<byte> value)
    {
        var copy = New(value.Length);
        value.CopyTo(copy);
        return copy;
    }

    public static byte[] From(string text)
    {
        var bytes = New(Encoding.UTF8.GetByteCount(text));
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    public static void Wipe(byte[]? value) => CryptographicOperations.ZeroMemory(value);
}

/// Writes JSON with secrets. The writer of .NET leaves copies in arrays it shares with the rest of the process.
public sealed class SecretJson : IDisposable
{
    private byte[] buffer = SecretBytes.New(1024);
    private int length;

    public ReadOnlySpan<byte> Written => buffer.AsSpan(0, length);

    public SecretJson Raw(ReadOnlySpan<byte> json)
    {
        json.CopyTo(Room(json.Length));
        length += json.Length;
        return this;
    }

    /// `"name":` and then the value as a JSON string, or null.
    public SecretJson Text(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, bool isNull = false)
    {
        Raw(length > 1 ? ",\""u8 : "\""u8).Raw(name).Raw("\":"u8);
        return isNull ? Raw("null"u8) : Raw("\""u8).Escaped(value).Raw("\""u8);
    }

    /// What stands between the quotation marks.
    public SecretJson Escaped(ReadOnlySpan<byte> value)
    {
        foreach (var letter in value)
        {
            if (letter is (byte)'"' or (byte)'\\') Raw([(byte)'\\', letter]);
            else if (letter < 32) Raw([(byte)'\\', (byte)'u', (byte)'0', (byte)'0', (byte)('0' + (letter >> 4)), (byte)"0123456789abcdef"[letter & 15]]);
            else
            {
                Room(1)[0] = letter;
                length++;
            }
        }
        return this;
    }

    public SecretJson Text(ReadOnlySpan<byte> name, string value) => Text(name, Encoding.UTF8.GetBytes(value));

    public void Dispose()
    {
        SecretBytes.Wipe(buffer);
        length = 0;
    }

    private Span<byte> Room(int count)
    {
        if (length + count > buffer.Length)
        {
            var larger = SecretBytes.New(Math.Max(buffer.Length * 2, length + count));
            Written.CopyTo(larger);
            SecretBytes.Wipe(buffer);
            buffer = larger;
        }
        return buffer.AsSpan(length);
    }
}
