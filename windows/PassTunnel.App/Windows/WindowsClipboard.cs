using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// The clipboard with what Avalonia's does not have: marks that keep a code out of the history (Windows key + V) and out of the cloud, and a
/// look at whether it still holds what the app put there.
public sealed unsafe class WindowsClipboard : IClipboard
{
    private const uint UnicodeText = 13, Movable = 0x2;

    internal static readonly string[] SecretMarks =
        ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    /// Of the text a hash is enough to know it again.
    private sealed record Written(uint Sequence, byte[] Hash);

    public string? Text
    {
        get
        {
            if (!Open()) return null;
            try { return Read(); }
            finally { CloseClipboard(); }
        }
    }

    public object? Put(string text, bool isSecret)
    {
        if (!Open()) return null;
        try
        {
            if (!EmptyClipboard()) return null;
            // The marks first: without one of them, a secret would be in the history or in the cloud.
            if (isSecret && !SecretMarks.All(mark => RegisterClipboardFormatW(mark) is not 0 and var format && Set(format, [0, 0, 0, 0]))
                || !Set(UnicodeText, MemoryMarshal.AsBytes((text + "\0").AsSpan())))
            {
                EmptyClipboard();
                return null;
            }
        }
        finally { CloseClipboard(); }
        return new Written(GetClipboardSequenceNumber(), Hash(text));
    }

    public bool Clear(object put)
    {
        if (put is not Written written) return true;
        // Held open, so that nothing can come between the look and the clearing.
        if (!Open()) return false;
        try
        {
            // The number also changes when Windows adds the text in another format.
            if (GetClipboardSequenceNumber() == written.Sequence) return EmptyClipboard();
            if (!IsClipboardFormatAvailable(UnicodeText)) return true;
            return Read() is { } text && (!Hash(text).AsSpan().SequenceEqual(written.Hash) || EmptyClipboard());
        }
        finally { CloseClipboard(); }
    }

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    /// Another program may have it open for a moment.
    private static bool Open()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(Owner.Handle)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    private static string? Read()
    {
        var memory = GetClipboardData(UnicodeText);
        if (memory == 0) return null;
        var start = (char*)GlobalLock(memory);
        if (start == null) return null;
        try
        {
            // Whoever wrote it may have left out the final NUL.
            var text = new ReadOnlySpan<char>(start, (int)Math.Min(GlobalSize(memory) / 2, 1 << 20));
            var end = text.IndexOf('\0');
            return new string(end < 0 ? text : text[..end]);
        }
        finally { GlobalUnlock(memory); }
    }

    private static bool Set(uint format, ReadOnlySpan<byte> content)
    {
        var memory = GlobalAlloc(Movable, (nuint)content.Length);
        if (memory == 0) return false;
        content.CopyTo(new Span<byte>(GlobalLock(memory), content.Length));
        GlobalUnlock(memory);
        // From here on it belongs to Windows, unless it refused.
        if (SetClipboardData(format, memory) != 0) return true;
        GlobalFree(memory);
        return false;
    }

    /// `EmptyClipboard` makes the window that opened the clipboard its owner; without one, `SetClipboardData` fails.
    private static class Owner
    {
        private const nint MessageOnly = -3;
        public static readonly nint Handle = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint exStyle, string className, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint length);
    [DllImport("kernel32")] private static extern void* GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint memory);
}
