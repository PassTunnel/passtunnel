using System.Security.Cryptography;
using System.Text.Json;

namespace PassTunnel.App.Live;

/// Which codes went to a server, or may have. On disk before a code is sent, so that it also counts after a restart of the app. It belongs
/// to the secret and not to the profile: two profiles for the same account have the same codes.
public sealed class UsedCodes
{
    private const string FileName = "used-codes", Purpose = "used codes";

    /// More than the clock is ever set back by a few codes' time.
    private const int KeptForEach = 32;

    private readonly IFiles files;
    private readonly IProtector protector;
    private Dictionary<string, List<long>> used = [];

    /// When what was remembered could not be read. Every code up to then may have been sent.
    private readonly long doubtUntil = long.MinValue;

    public UsedCodes(IFiles files, IProtector protector, DateTimeOffset now)
    {
        (this.files, this.protector) = (files, protector);
        try
        {
            if (files.Read(FileName) is { } data)
                used = JsonSerializer.Deserialize<Dictionary<string, List<long>>>(protector.Unprotect(data, Purpose))
                    ?? throw new InvalidDataException("empty");
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { doubtUntil = now.ToUnixTimeSeconds(); }
    }

    /// Names a secret without telling it. Only ever stored encrypted, because a short secret could be found from it.
    public static string NameOf(byte[] secret) => Convert.ToHexStringLower(SHA256.HashData(secret));

    public bool IsUsed(string secret, CodeMoment code) =>
        code.End - code.Period <= doubtUntil || (used.GetValueOrDefault(secret)?.Contains(code.End) ?? false);

    /// <exception cref="IOException">It could not be written down. Then the code must not be sent.</exception>
    public void Add(string secret, CodeMoment code) => Change(secret, ends => [.. ends.TakeLast(KeptForEach - 1), code.End]);

    /// The service says that this one was not sent.
    public void Remove(string secret, CodeMoment code) => Change(secret, ends => [.. ends.Where(end => end != code.End)]);

    private void Change(string secret, Func<List<long>, List<long>> change)
    {
        var next = new Dictionary<string, List<long>>(used) { [secret] = change(used.GetValueOrDefault(secret) ?? []) };
        files.Write(FileName, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next), Purpose));
        used = next;
    }
}
