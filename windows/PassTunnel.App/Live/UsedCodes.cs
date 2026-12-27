using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PassTunnel.App.Live;

/// Which codes went to a server, or may have. On disk before a code is sent, so that it also counts after a restart of the app. It belongs
/// to the secret and not to the profile: two profiles for the same account have the same codes. With another period a secret has other codes,
/// so a period that is put right does not make the user wait for a code that was never sent.
///
/// The app and the command line both send codes, perhaps at the same moment. So what counts is on the disk, and is read again each time.
public sealed class UsedCodes
{
    private const string FileName = "used-codes", Purpose = "used codes";

    /// So many are kept for each secret, and all of the last days. A clock that was wrong is set back by less than that.
    private const int KeptForEach = 32, KeptSeconds = 3 * 24 * 60 * 60;

    /// <param name="DoubtUntil">When the file could not be read. Every code up to then may have been sent.</param>
    /// <param name="Used">For each secret and period, when the codes ended.</param>
    private sealed record Content(long DoubtUntil, Dictionary<string, List<long>> Used);

    private readonly IFiles files;
    private readonly IProtector protector;
    private readonly TimeProvider time;
    private Content content = new(long.MinValue, []);

    /// It could not be read, and that has already put every code up to then in doubt. Until it can be read again. Only `Add` puts more in doubt meanwhile.
    private bool isDamaged;

    public UsedCodes(IFiles files, IProtector protector, TimeProvider time)
    {
        (this.files, this.protector, this.time) = (files, protector, time);
        Read();
    }

    private void Read()
    {
        // Once: one that stays damaged must not move the doubt on and on, or no code could ever be sent.
        if (IsRead() || isDamaged) return;
        // At once, because the clock could be another one at the next start.
        try
        {
            using var alone = files.Alone();
            // Somebody else can have written a good one by now, with a code that is about to be sent, and that one stays.
            if (!IsRead()) Repair();
        }
        // Then the file is as it was.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Doubt(); }
    }

    /// For whoever holds the files and cannot read this one.
    private void Repair()
    {
        Doubt();
        try
        {
            Save(content);
            // If this works, the next one that cannot be read is a new doubt.
            IsRead();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    private bool IsRead()
    {
        try
        {
            // If it is gone, what this process knows still counts.
            if (files.Read(FileName) is { } data)
                content = JsonSerializer.Deserialize<Content>(protector.Unprotect(data, Purpose), Strict) ?? throw new InvalidDataException("empty");
            isDamaged = false;
            return true;
        }
        catch (Exception e) when (ProfileStore.IsDamage(e)) { return false; }
    }

    private void Doubt()
    {
        isDamaged = true;
        content = content with { DoubtUntil = time.GetUtcNow().ToUnixTimeSeconds() };
    }

    private static readonly JsonSerializerOptions Strict = new()
    {
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// Names a secret without telling it. Only ever stored encrypted, because a short secret could be found from it.
    public static string NameOf(byte[] secret) => Convert.ToHexStringLower(SHA256.HashData(secret));

    private static string Key(string secret, CodeMoment code) => $"{secret} {code.Period}";

    public bool IsUsed(string secret, CodeMoment code)
    {
        Read();
        return IsKnown(secret, code);
    }

    private bool IsKnown(string secret, CodeMoment code) => IsInDoubt(code) || (content.Used.GetValueOrDefault(Key(secret, code))?.Contains(code.End) ?? false);

    /// Only back to a few days before, or a file that was damaged while the clock was years ahead would keep every code from being sent.
    private bool IsInDoubt(CodeMoment code) => code.End - code.Period <= content.DoubtUntil && code.End > content.DoubtUntil - KeptSeconds;

    /// Whether codes of this time can have been sent although nothing says so: the file could not be read, and the clock may have been ahead before that.
    /// A user who connects takes that risk once, and sees what comes of it. Nothing does it by itself.
    public bool IsInDoubt(DateTimeOffset now)
    {
        Read();
        return IsNear(now);
    }

    private bool IsNear(DateTimeOffset now) => content.DoubtUntil != long.MinValue && Math.Abs(now.ToUnixTimeSeconds() - content.DoubtUntil) <= KeptSeconds;

    /// <param name="isAutomatic">Nobody wants this very sign-in, so it takes no risk (`IsInDoubt`).</param>
    /// <returns>False when it was used by now: the app, or the command line, has been faster. Then this one must not be sent.</returns>
    /// <exception cref="IOException">It could not be written down. Then the code must not be sent either.</exception>
    public bool Add(string secret, CodeMoment code, bool isAutomatic = false)
    {
        using var alone = files.Alone();
        // Somebody else can have written this very code into what cannot be read. So it is the next one at the earliest. If that cannot be read either, what is
        // known here has to do, for this one code: otherwise a file that nobody can ever read would keep every code from being sent.
        if (!IsRead() && content.DoubtUntil < code.End - 2 * code.Period) Repair();
        if (IsKnown(secret, code) || isAutomatic && IsNear(time.GetUtcNow())) return false;
        Change(Key(secret, code), ends => [.. ends.Where((end, i) => i > ends.Count - KeptForEach || end > code.End - KeptSeconds), code.End]);
        return true;
    }

    /// The service says that this one was not sent.
    public void Remove(string secret, CodeMoment code)
    {
        using var alone = files.Alone();
        // Then it counts as sent, and what somebody else has written stays.
        if (IsRead()) Change(Key(secret, code), ends => [.. ends.Where(end => end != code.End)]);
    }

    private void Change(string key, Func<List<long>, List<long>> change) =>
        Save(content with { Used = new(content.Used) { [key] = change(content.Used.GetValueOrDefault(key) ?? []) } });

    private void Save(Content next)
    {
        files.Write(FileName, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(next), Purpose));
        content = next;
    }
}
