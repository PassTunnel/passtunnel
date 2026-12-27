using System.Buffers.Text;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// A server can say anything when it refuses a sign-in, also what it was sent. That must not come onto the screen or into a copied text.
public static partial class Echo
{
    /// A text can be cut anywhere. So much of the start of a secret at its end counts as the secret.
    private const int LeastStart = 4;

    /// Without its words if the password, the code or both together are in them, in any encoding that is likely.
    /// <param name="secret">What was sent as the password.</param>
    public static Reply Without(Reply reply, byte[]? password, string? code, byte[]? secret)
    {
        if (reply.Detail == null && reply.LeftOut == null) return reply;
        var forms = new List<char[]>();
        var codeBytes = code == null ? null : SecretBytes.From(code);
        // People read a code in groups: "123 456", "123-456" or "12.34.56".
        var bare = code == null ? [] : Bare(code);
        try
        {
            foreach (var value in new[] { password, codeBytes, secret })
                if (value is { Length: > 0 }) AddForms(forms, value);
            return reply with
            {
                Detail = reply.Detail is { } detail && Has(detail, forms, bare) ? null : reply.Detail,
                LeftOut = reply.LeftOut?.Select(line => Has(line, forms, bare) ? "•••" : line).ToArray()
            };
        }
        finally
        {
            SecretBytes.Wipe(codeBytes);
            Array.Clear(bare);
            foreach (var form in forms) Array.Clear(form);
        }
    }

    /// For a reply that comes when what was sent is forgotten: only what OpenVPN and Windows say themselves.
    public static Reply WithoutServer(Reply reply) =>
        reply.Code is "disconnected" or "connect_failed" or "internal_error" ? reply : reply with { Detail = null };

    private static bool Has(string text, List<char[]> forms, char[] bare)
    {
        var views = new[]
        {
            text, Uri.UnescapeDataString(text), WebUtility.UrlDecode(text), WebUtility.HtmlDecode(text),
            Escape().Replace(text, match => match.Groups[1].Success ? $"{(char)Convert.ToInt32(match.Groups[1].Value, 16)}" : match.Groups[2].Value)
        };
        return views.Any(view => Has(Bare(view), bare)) || views.Select(view => Plain(view)).Any(view => forms.Any(form => Has(view, form)));
    }

    private static bool Has(ReadOnlySpan<char> view, ReadOnlySpan<char> form)
    {
        if (form.Length == 0) return false;
        if (view.IndexOf(form) >= 0) return true;
        for (var length = Math.Min(form.Length - 1, view.Length); length >= LeastStart; length--)
            if (view.EndsWith(form[..length])) return true;
        return false;
    }

    private static void AddForms(List<char[]> forms, byte[] value)
    {
        Add(forms, value);
        var hex = GC.AllocateArray<char>(value.Length * 2, pinned: true);
        Convert.TryToHexString(value, hex, out _);
        forms.Add(Plain(hex));
        Array.Clear(hex);

        // Three times, because in Base64 a text looks different with one or two letters before it. What depends on its neighbours is left out.
        for (var before = 0; before < 3; before++)
        {
            var bytes = SecretBytes.New(before + value.Length);
            value.CopyTo(bytes, before);
            var encoded = SecretBytes.New(Base64.GetMaxEncodedToUtf8Length(bytes.Length));
            Base64.EncodeToUtf8(bytes, encoded, out _, out _);
            var (start, end) = ((before * 8 + 5) / 6, bytes.Length * 8 / 6);
            if (end - start >= LeastStart) Add(forms, encoded.AsSpan(start..end));
            SecretBytes.Wipe(bytes);
            SecretBytes.Wipe(encoded);
        }
    }

    private static void Add(List<char[]> forms, ReadOnlySpan<byte> value)
    {
        var letters = GC.AllocateArray<char>(Encoding.UTF8.GetCharCount(value), pinned: true);
        Encoding.UTF8.GetChars(value, letters);
        forms.Add(Plain(letters));
        Array.Clear(letters);
    }

    /// Without what an encoding, a server or the service (`OpenVpnControl.Clean`) may change: capitals, spaces, the two signs that Base64 has for
    /// addresses, and what the service cannot show.
    private static char[] Plain(ReadOnlySpan<char> text)
    {
        var plain = GC.AllocateArray<char>(text.Length, pinned: true);
        var length = 0;
        foreach (var letter in text)
            if (!char.IsWhiteSpace(letter) && !char.IsControl(letter) && !char.IsSurrogate(letter) && letter != '?')
                plain[length++] = letter switch { '-' or '+' => '+', '_' or '/' => '/', _ => char.ToLowerInvariant(letter) };
        var result = GC.AllocateArray<char>(length, pinned: true);
        plain.AsSpan(0, length).CopyTo(result);
        Array.Clear(plain);
        return result;
    }

    /// The letters and digits alone.
    private static char[] Bare(ReadOnlySpan<char> text)
    {
        var plain = Plain(text);
        var bare = GC.AllocateArray<char>(plain.Count(char.IsLetterOrDigit), pinned: true);
        var length = 0;
        foreach (var letter in plain)
            if (char.IsLetterOrDigit(letter)) bare[length++] = letter;
        Array.Clear(plain);
        return bare;
    }

    /// `\u00e9`, and any other sign after a backslash.
    [GeneratedRegex(@"\\(?:u([0-9a-fA-F]{4})|(.))")]
    private static partial Regex Escape();
}
