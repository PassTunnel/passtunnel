using System.Buffers.Binary;
using System.Security.Cryptography;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// <param name="detail">What Windows said, for somebody who looks into it.</param>
public sealed class NotConfirmed(Refusal why, string? detail = null) : Exception
{
    public Refusal Why => why;
    public string? Detail => detail;
}

/// `protected` in the file of a profile. It alone says that the password and the code secret can only be decrypted after the user has confirmed.
/// <param name="KeyHash">SHA-256 of the public key of Windows Hello.</param>
/// <param name="Challenge">What Windows Hello signs. By chance, and no secret.</param>
public sealed record Protection(byte[] KeyHash, byte[] Challenge)
{
    public const int Format = 1, Length = 32;

    public bool IsSame(Protection? other) => other != null && KeyHash.AsSpan().SequenceEqual(other.KeyHash) && Challenge.AsSpan().SequenceEqual(other.Challenge);
}

/// The two keys that a signature of Windows Hello gives, one for the password and one for the code secret. They are never written anywhere.
///
/// An RSA signature as in PKCS#1 v1.5 is always the same for the same challenge, and nobody can make it without the user. Any other kind is refused: what was
/// encrypted with it could never be decrypted again.
public sealed class HelloKeys : IDisposable
{
    private const int NonceLength = 12, TagLength = 16;
    private readonly byte[] password = SecretBytes.New(32), codeSecret = SecretBytes.New(32);

    public Protection Protection { get; }

    private HelloKeys(Protection protection, byte[] signature)
    {
        Protection = protection;
        HKDF.DeriveKey(HashAlgorithmName.SHA256, signature, password, protection.Challenge, "PassTunnel password"u8);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, signature, codeSecret, protection.Challenge, "PassTunnel code secret"u8);
    }

    /// <exception cref="NotConfirmed"/>
    public static HelloKeys From(HelloAnswer answer, byte[] challenge)
    {
        if (answer is not { Outcome: HelloOutcome.Confirmed, PublicKey: { } key, Signature: { } signature }) throw Refused(answer);
        if (!IsUsable(key, challenge, signature)) throw new NotConfirmed(Refusal.Unusable);
        return new(new(SHA256.HashData(key), challenge), signature);
    }

    internal static NotConfirmed Refused(HelloAnswer answer) => new(answer.Outcome switch
    {
        HelloOutcome.Cancelled => Refusal.Cancelled,
        HelloOutcome.KeyMissing => Refusal.KeyLost,
        _ => Refusal.Unavailable
    }, answer.Detail);

    private static bool IsUsable(byte[] key, byte[] challenge, byte[] signature)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(key, out _);
            return rsa.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException) { return false; }
    }

    /// <param name="context">What it belongs to. Whoever changes that cannot decrypt it any more.</param>
    public byte[] Encrypt(ReadOnlySpan<byte> secret, bool isPassword, ReadOnlySpan<byte> context)
    {
        var data = new byte[NonceLength + secret.Length + TagLength];
        var nonce = data.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(isPassword ? password : codeSecret, TagLength);
        cipher.Encrypt(nonce, secret, data.AsSpan(NonceLength, secret.Length), data.AsSpan(NonceLength + secret.Length), context);
        return data;
    }

    /// The caller wipes it.
    /// <exception cref="NotConfirmed"/>
    public byte[] Decrypt(ReadOnlySpan<byte> data, bool isPassword, ReadOnlySpan<byte> context)
    {
        if (data.Length < NonceLength + TagLength) throw new NotConfirmed(Refusal.Altered);
        var secret = SecretBytes.New(data.Length - NonceLength - TagLength);
        using var cipher = new AesGcm(isPassword ? password : codeSecret, TagLength);
        try { cipher.Decrypt(data[..NonceLength], data[NonceLength..^TagLength], data[^TagLength..], secret, context); }
        catch (AuthenticationTagMismatchException) { throw new NotConfirmed(Refusal.Altered); }
        return secret;
    }

    public void Dispose()
    {
        SecretBytes.Wipe(password);
        SecretBytes.Wipe(codeSecret);
    }
}

/// The password and the code secret of a profile, in the clear. Whoever has it wipes it.
public sealed record OpenedSecrets(byte[]? Password, byte[]? CodeSecret) : IDisposable
{
    public void Dispose()
    {
        SecretBytes.Wipe(Password);
        SecretBytes.Wipe(CodeSecret);
    }
}

/// The same, for longer than a moment: encrypted in memory, so that it does not get into the page file as it is. A program of the same user that wants to
/// read it still can.
public sealed class KeptSecrets : IDisposable
{
    private readonly IProtector protector;
    private readonly byte[]? password, codeSecret;
    private readonly StoredProfile from;

    public KeptSecrets(IProtector protector, StoredProfile from, OpenedSecrets secrets)
    {
        (this.protector, this.from) = (protector, from);
        try
        {
            password = Seal(secrets.Password);
            codeSecret = Seal(secrets.CodeSecret);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// Whether the profile still has the configuration and the secrets that these are from. Its name does not matter.
    public bool IsOf(StoredProfile? profile) =>
        profile != null && profile.Mark == from.Mark && profile.Protection is { } now && now.IsSame(from.Protection)
        && Same(profile.Config, from.Config) && Same(profile.Password, from.Password) && Same(profile.CodeSecret, from.CodeSecret);

    private static bool Same(byte[]? one, byte[]? other) => (one == null) == (other == null) && one.AsSpan().SequenceEqual(other);

    /// The caller wipes it.
    /// <exception cref="CryptographicException"/>
    public OpenedSecrets Open()
    {
        var first = Unseal(password);
        try { return new(first, Unseal(codeSecret)); }
        catch
        {
            SecretBytes.Wipe(first);
            throw;
        }
    }

    private byte[]? Seal(byte[]? secret)
    {
        if (secret == null) return null;
        var data = SecretBytes.New((4 + secret.Length + IProtector.Block - 1) / IProtector.Block * IProtector.Block);
        BinaryPrimitives.WriteInt32LittleEndian(data, secret.Length);
        secret.CopyTo(data, 4);
        try { protector.Seal(data); }
        catch
        {
            SecretBytes.Wipe(data);
            throw;
        }
        return data;
    }

    private byte[]? Unseal(byte[]? data)
    {
        if (data == null) return null;
        var copy = SecretBytes.Copy(data);
        try
        {
            protector.Unseal(copy);
            return SecretBytes.Copy(copy.AsSpan(4, BinaryPrimitives.ReadInt32LittleEndian(copy)));
        }
        finally { SecretBytes.Wipe(copy); }
    }

    public void Dispose()
    {
        SecretBytes.Wipe(password);
        SecretBytes.Wipe(codeSecret);
    }
}

/// Asks the user with Windows Hello before something protected is used or changed. An answer only counts for what the profile was when it was asked: when
/// it was changed or deleted since, or nobody waits for the answer any more, nothing comes of it.
///
/// Nobody holds the files (`IFiles.Alone`) while a question is open: it can be there for minutes, and others wait for the files for seconds only.
public sealed class Confirmation(IHello hello, ProfileStore store)
{
    /// What is saved for the profile. The caller wipes it. Asks once for a protected profile, and not at all for others.
    /// <exception cref="NotConfirmed"/>
    /// <exception cref="CryptographicException"/>
    public async Task<OpenedSecrets> Open(StoredProfile profile, CancellationToken cancel)
    {
        if (profile.Protection is not { } protection) return store.Open(profile, null);
        using var keys = await Ask(protection, cancel);
        if (cancel.IsCancellationRequested) throw new NotConfirmed(Refusal.Cancelled);
        if (store.IsAsRead(profile) != true) throw new NotConfirmed(Refusal.Changed);
        return store.Open(profile, keys);
    }

    /// Saves a change, and asks before if that is needed.
    /// <exception cref="NotConfirmed"/>
    /// <exception cref="ProfileGone"/>
    public async Task<StoredProfile> Change(StoredProfile meant, ProfileChange change, CancellationToken cancel)
    {
        // If it is protected by now, the store says so.
        if (!meant.IsProtected && change.Protects != true) return store.Change(meant, change);
        var now = store.Current(meant);
        var plan = ProfileStore.PlanOf(now, change);
        HelloKeys? keys = null;
        // Whoever gave it can wipe it while Windows asks.
        using var report = change.Report is { Stored: { } stored } given ? given with { Stored = SecretBytes.Copy(stored) } : null;
        using var codeKey = change.CodeKey is { } key ? key with { Hex = SecretBytes.Copy(key.Hex) } : null;
        change = change with { Report = report, CodeKey = codeKey };
        try
        {
            if (plan.NeedsOld)
            {
                try { keys = await Ask(now.Protection!, cancel); }
                // Everything that is saved is replaced, so nobody needs the key that is gone.
                catch (NotConfirmed e) when (e.Why == Refusal.KeyLost && plan.IsComplete) { }
            }
            if (keys == null && plan.NeedsKeys) keys = await Make(cancel);
            // The form can have wiped by now what was typed.
            if (cancel.IsCancellationRequested) throw new NotConfirmed(Refusal.Cancelled);
            return keys == null && !plan.NeedsOld ? store.Change(now, change) : store.Change(now, change, keys);
        }
        finally { keys?.Dispose(); }
    }

    private async Task<HelloKeys> Ask(Protection protection, CancellationToken cancel)
    {
        var keys = await Sign(protection.Challenge, cancel);
        if (keys.Protection.IsSame(protection)) return keys;
        keys.Dispose();
        throw new NotConfirmed(Refusal.KeyLost);
    }

    /// For a profile that gets protected, or whose key is lost. Nobody has tried Windows Hello of this PC before, so it has to show that it does what this
    /// relies on: what one answer encrypts, a second one decrypts.
    private async Task<HelloKeys> Make(CancellationToken cancel)
    {
        var ready = await Answer(hello.Prepare(cancel), cancel);
        if (ready is not { Outcome: HelloOutcome.Confirmed, PublicKey: { } key }) throw Instead(HelloKeys.Refused(ready));
        var challenge = RandomNumberGenerator.GetBytes(Protection.Length);
        var keys = await SignNew();
        try
        {
            using var again = await SignNew();
            var sample = RandomNumberGenerator.GetBytes(Protection.Length);
            foreach (var isPassword in new[] { true, false })
            {
                var back = again.Decrypt(keys.Encrypt(sample, isPassword, challenge), isPassword, challenge);
                var isSame = back.AsSpan().SequenceEqual(sample);
                SecretBytes.Wipe(back);
                if (!isSame) throw new NotConfirmed(Refusal.Unusable);
            }
            return keys;
        }
        catch (Exception e)
        {
            keys.Dispose();
            if (e is NotConfirmed { Why: Refusal.Altered }) throw new NotConfirmed(Refusal.Unusable);
            throw;
        }

        async Task<HelloKeys> SignNew()
        {
            HelloKeys signed;
            try { signed = await Sign(challenge, cancel); }
            catch (NotConfirmed e) { throw Instead(e); }
            if (signed.Protection.KeyHash.AsSpan().SequenceEqual(SHA256.HashData(key))) return signed;
            signed.Dispose();
            throw new NotConfirmed(Refusal.Unusable);
        }

        // Nothing was lost: there is nothing yet.
        static NotConfirmed Instead(NotConfirmed e) => e.Why == Refusal.KeyLost ? new(Refusal.Unusable, e.Detail) : e;
    }

    private async Task<HelloKeys> Sign(byte[] challenge, CancellationToken cancel)
    {
        var answer = await Answer(hello.Sign(challenge, cancel), cancel);
        try { return HelloKeys.From(answer, challenge); }
        finally { SecretBytes.Wipe(answer.Signature); }
    }

    /// Whoever no longer wants to know does not wait until Windows has closed its window. What comes after that is wiped.
    private static async Task<HelloAnswer> Answer(Task<HelloAnswer> asking, CancellationToken cancel)
    {
        try
        {
            var answer = await asking.WaitAsync(cancel);
            if (!cancel.IsCancellationRequested) return answer;
            SecretBytes.Wipe(answer.Signature);
        }
        catch (OperationCanceledException) { _ = asking.ContinueWith(late => SecretBytes.Wipe(late.Result.Signature), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); }
        return new(HelloOutcome.Cancelled);
    }
}
