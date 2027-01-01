using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// Windows encrypts with a key that belongs to this user's sign-in. Other users cannot read it, and neither can this user on another PC.
/// Another program of the same user can: Windows has no boundary there.
public sealed unsafe class Dpapi : IProtector
{
    private const uint NoWindows = 0x1;

    private struct Blob
    {
        public uint Length;
        public byte* Data;
    }

    public byte[] Protect(ReadOnlySpan<byte> secret, string purpose) => Run(secret, purpose, isProtecting: true);
    public byte[] Unprotect(ReadOnlySpan<byte> data, string purpose) => Run(data, purpose, isProtecting: false);

    public void Seal(Span<byte> memory)
    {
        fixed (byte* start = memory)
            if (CryptProtectMemory(start, (uint)memory.Length, 0) == 0) throw new CryptographicException(Marshal.GetLastPInvokeError());
    }

    public void Unseal(Span<byte> memory)
    {
        fixed (byte* start = memory)
            if (CryptUnprotectMemory(start, (uint)memory.Length, 0) == 0) throw new CryptographicException(Marshal.GetLastPInvokeError());
    }

    private static byte[] Run(ReadOnlySpan<byte> input, string purpose, bool isProtecting)
    {
        // Not a secret: it keeps what was encrypted for one purpose from being taken for another.
        var entropy = Encoding.UTF8.GetBytes("PassTunnel " + purpose);
        Blob output = default;
        // Of an empty span the pointer would be null, which Windows refuses.
        fixed (byte* start = input.IsEmpty ? [0] : input, extra = entropy)
        {
            var from = new Blob { Length = (uint)input.Length, Data = start };
            var with = new Blob { Length = (uint)entropy.Length, Data = extra };
            var isDone = isProtecting
                ? CryptProtectData(&from, null, &with, 0, 0, NoWindows, &output)
                : CryptUnprotectData(&from, null, &with, 0, 0, NoWindows, &output);
            if (isDone == 0) throw new CryptographicException(Marshal.GetLastPInvokeError());
        }
        try { return SecretBytes.Copy(new ReadOnlySpan<byte>(output.Data, (int)output.Length)); }
        finally
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(output.Data, (int)output.Length));
            LocalFree((nint)output.Data);
        }
    }

    [DllImport("crypt32", SetLastError = true)]
    private static extern int CryptProtectData(Blob* input, char* description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* output);

    [DllImport("crypt32", SetLastError = true)]
    private static extern int CryptUnprotectData(Blob* input, char** description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* output);

    /// 0: only this process can decrypt it.
    [DllImport("crypt32", SetLastError = true)]
    private static extern int CryptProtectMemory(byte* data, uint length, uint flags);

    [DllImport("crypt32", SetLastError = true)]
    private static extern int CryptUnprotectMemory(byte* data, uint length, uint flags);

    [DllImport("kernel32")]
    private static extern nint LocalFree(nint memory);
}
