using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PassTunnel.Shared;

/// What a release says about its installer, signed with a key that only the release has (scripts/sign-windows-update.sh). It binds the version, the
/// platform and the file, so that neither an older installer nor another genuine file passes for the update.
public sealed record UpdateStatement(ReleaseVersion Version, string File, long Size, string Sha256)
{
    public const string Platform = "windows-x64";
    public const int MaxBytes = 4096;

    /// The installer is about 60 MB. More than this is no installer, whoever has signed it.
    public const long MaxInstaller = 512L * 1024 * 1024;

    public static string InstallerOf(ReleaseVersion version) => $"PassTunnel-{version}-Windows-x64.exe";
    public static string NameOf(ReleaseVersion version) => $"PassTunnel-{version}-Windows-x64.update";

    /// <param name="key">The public key, as PEM.</param>
    /// <returns>Null for everything that is not exactly what the script writes, or that this key has not signed.</returns>
    public static UpdateStatement? Read(ReadOnlySpan<byte> content, string key)
    {
        if (content.Length > MaxBytes || content.ContainsAnyExceptInRange((byte)'\n', (byte)'~')) return null;
        var text = Encoding.ASCII.GetString(content);
        if (text.Split('\n') is not ["PassTunnel update 1", var version, var platform, var file, var size, var hash, var signature, ""]) return null;
        // Before anything it says is believed.
        if (Value(signature, "signature") is not { } proof || !IsSigned(content[..^(signature.Length + 1)], proof, key)) return null;
        if (ReleaseVersion.Parse(Value(version, "version")) is not { } number || Value(platform, "platform") != Platform || Value(file, "file") != InstallerOf(number)
            || !long.TryParse(Value(size, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes is <= 0 or > MaxInstaller
            || Value(hash, "sha256") is not { } sha256 || !IsHash(sha256)) return null;
        return new(number, InstallerOf(number), bytes, sha256);
    }

    private static string? Value(string line, string name) => line.StartsWith(name + " ", StringComparison.Ordinal) ? line[(name.Length + 1)..] : null;

    private static bool IsSigned(ReadOnlySpan<byte> content, string signature, string key)
    {
        var bytes = new byte[signature.Length];
        // The last letter has bits that count for nothing. One text for one signature.
        if (!Convert.TryFromBase64String(signature, bytes, out var length) || Convert.ToBase64String(bytes, 0, length) != signature) return false;
        try
        {
            using var signer = ECDsa.Create();
            signer.ImportFromPem(key);
            return signer.VerifyData(content, bytes.AsSpan(0, length), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException) { return false; }
    }

    public static bool IsHash(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);

    /// Whether this is the installer that is meant. Reads no more than it should have.
    public bool IsFile(Stream file) => Copy(file, Stream.Null);

    /// <returns>Whether it is the installer that is meant. Never writes more than that one has.</returns>
    public bool Copy(Stream from, Stream to)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        for (int read; (read = from.Read(buffer)) > 0;)
        {
            if ((total += read) > Size) return false;
            hash.AppendData(buffer, 0, read);
            to.Write(buffer, 0, read);
        }
        return total == Size && IsHash(hash.GetHashAndReset());
    }

    public bool IsHash(byte[] hash) => Convert.ToHexStringLower(hash) == Sha256;
}

/// The public half of the key, which the build puts into the program. Null: the build has none, and cannot install updates.
public static class UpdateKey
{
    public static string? Built { get; } = Read();

    private static string? Read()
    {
        using var file = typeof(UpdateKey).Assembly.GetManifestResourceStream("update-key.pem");
        if (file == null) return null;
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }
}
