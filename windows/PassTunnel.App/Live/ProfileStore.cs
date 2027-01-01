using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// A profile as it is on disk. What is secret is only here in its encrypted form.
/// <param name="Data">`profile.json` as the Mac app has it.</param>
/// <param name="Config">Encrypted: it has the private key. Null for an account, which has no VPN.</param>
/// <param name="LeftOut">Its lines that the service leaves out, to show them without decrypting it.</param>
public sealed record StoredProfile(
    string Id, JsonObject Data, string Server, string Transport, byte[]? Config, byte[]? Password, byte[]? CodeSecret,
    IReadOnlyList<ProfileLine> LeftOut)
{
    /// Tells it from another one that gets the same id after it is gone. By chance, once, and the same through every change. Null for one that version
    /// 1.9.2-beta.4 or an earlier one has made.
    public string? Mark { get; init; }

    /// Of one that got its mark later than its file.
    internal const string Later = "later ";

    /// Whether `mark` is what became of its own. One that has none can get one. A new profile always has one from the beginning, and without this word.
    public bool IsStill(string? mark) => mark == Mark || Mark == null && mark!.StartsWith(Later, StringComparison.Ordinal);

    /// Null: Windows alone encrypts what is secret, for this user.
    public Protection? Protection { get; init; }

    /// The password and the code secret can only be used after the user has confirmed with Windows Hello. What `require_auth` in `Data` says does not count.
    public bool IsProtected => Protection != null;

    public string Name => (string)Data["name"]!;
    public string UserName => (string?)Data["username"] ?? "";
    public string FileName => (string?)Data["config_source_name"] ?? "";
    public int Order => (int?)Data["order"] ?? 0;

    /// `VPNType.code` of the library: a user name, a password and a code, any of them, and nothing to connect.
    public bool IsAccount => (string?)Data["type"] == "code";
    public bool HasCodes => (string?)Data["otp_mode"] == "totp";
    public bool SignsIn => !IsAccount && (string?)Data["password_mode"] != "none";

    /// The user types it at each connect, and it is never stored.
    public bool AsksPassword => !IsAccount && (string?)Data["password_mode"] == "ask";
    public bool AsksCode => SignsIn && (string?)Data["otp_mode"] == "ask";
    public bool Asks => AsksPassword || AsksCode;

    /// `passtunnel import` does not ask for it.
    public bool IsUserNameMissing => SignsIn && UserName.Length == 0;

    /// `autoReconnect` of the Mac. Only for a profile that asks for nothing: what the user typed is not kept for it.
    public bool Reconnects => !IsAccount && !Asks && (bool?)Data["auto_reconnect"] == true;
    public string Delivery => (string?)Data["otp_delivery"] ?? "combined";
    public bool SendsCodeSeparately => Delivery == "separate";
    public string Template => (string?)Data["otp_template"] ?? "";
    public CodeSettings Codes => Data["totp"] is { } totp
        ? new((int)totp["digits"]!, (int)totp["period"]!, (string)totp["algorithm"]!) : new();
}

/// What somebody wants to be saved: the editor, the import or a command. Null keeps what there is, which can be from somebody else by now. So only what was
/// really changed belongs here.
public sealed record ProfileChange
{
    /// For a new one. What a profile is does not change.
    public bool IsAccount { get; init; }
    public string? Name { get; init; }
    public string? UserName { get; init; }
    public CodeFormat? Format { get; init; }

    /// Other settings, with the keys and values of `passtunnel set`.
    public IReadOnlyList<(string Key, string Value)> Fields { get; init; } = [];

    /// A new file, with where it came from.
    public ImportReport? Report { get; init; }
    public string? FileName { get; init; }
    public string? Password { get; init; }
    public CodeKey? CodeKey { get; init; }

    /// Other than those of `CodeKey`, or for the secret that is saved: it stays encrypted as it is.
    public CodeChange? Codes { get; init; }
    public bool RemovesCode { get; init; }

    /// What is asked at each connect is not kept, even if it is given here or was saved before.
    public bool? AsksPassword { get; init; }
    public bool? AsksCode { get; init; }

    /// `StoredProfile.Reconnects`. A profile that asks for something never does.
    public bool? Reconnects { get; init; }

    /// Of an account, which can be without one.
    public bool RemovesPassword { get; init; }

    /// `StoredProfile.IsProtected`. Only for a profile that has a password or a code secret saved. When neither is left, it ends by itself.
    public bool? Protects { get; init; }

    /// `StoredProfile.IsProtected` as the user saw it in a form. If that is not so any more, no secret is saved: it could be without what the form shows.
    public bool? SeenProtected { get; init; }
}

/// What a change makes of the two secrets, before it is made.
/// <param name="HasPassword">Afterwards. <c>GivesPassword</c>: a new one. The same for the code secret.</param>
/// <param name="IsProtected">Afterwards.</param>
/// <param name="NeedsOld">Only whoever confirms with the key that there is may make it, also when nothing stays that it protects.</param>
/// <param name="NeedsKeys">It encrypts something, so without those there has to be a new key.</param>
public sealed record ChangePlan(bool HasPassword, bool GivesPassword, bool HasCodeSecret, bool GivesCodeSecret, bool IsProtected, bool NeedsOld, bool NeedsKeys)
{
    /// Nothing of what is saved stays.
    public bool IsComplete => HasPassword == GivesPassword && HasCodeSecret == GivesCodeSecret;
}

/// The profile that somebody has read is not there any more.
/// <param name="isReplaced">There is another one with its id.</param>
public sealed class ProfileGone(bool isReplaced) : Exception
{
    public bool IsReplaced => isReplaced;
}

/// The profiles, one file for each. So a save is one write, and a damaged file takes nothing else with it. The app and the command line both change them,
/// one at a time, and each on top of what is there then.
public sealed class ProfileStore(IFiles files, IProtector protector, Library library)
{
    private const string Folder = "profiles", Extension = ".json";

    /// 2 has what version 0.9.2 of the app does not know. It would read a profile that asks for the code, and send the password without one, to a
    /// server that wants both. So it is to take such a file for a damaged one, and leave it alone. All others stay as they are for it.
    ///
    /// 3 is protected with Windows Hello. Version 1.9.2 would leave `protected` out when it writes the file, and nobody could decrypt the rest any more.
    private const int Version = 1, VersionThatAsks = 2, VersionProtected = 3;

    /// With a name of its own for what Windows Hello protects: so Windows itself refuses one in the place of the other.
    private const string ConfigPurpose = "configuration", PasswordPurpose = "password", CodePurpose = "code secret", Protected = "protected ";

    private readonly Dictionary<string, StoredProfile> profiles = [];

    /// The files that they were read from.
    private readonly Dictionary<string, byte[]> read = [];

    /// Files that could not be read. They stay as they are, for somebody who can repair them, and their names are not used again.
    public IReadOnlyList<string> Damaged { get; private set; } = [];

    public IReadOnlyList<StoredProfile> All =>
        [.. profiles.Values.OrderBy(profile => profile.Order).ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)];

    public StoredProfile? Find(string id) => profiles.GetValueOrDefault(id);

    /// What there is now. A profile whose file has not changed is the same object as before, and one whose file cannot be read any more stays as it was.
    public void Load()
    {
        var damaged = new List<string>();
        var gone = profiles.Keys.ToHashSet();
        foreach (var name in files.List(Folder))
        {
            var id = Path.GetFileNameWithoutExtension(name);
            try
            {
                if (!name.EndsWith(Extension) || !library.IsId(id)) throw new InvalidDataException("not a profile");
                // Deleted just now.
                if (files.Read(name) is not { } content) continue;
                gone.Remove(id);
                if (read.TryGetValue(id, out var before) && content.AsSpan().SequenceEqual(before)) continue;
                profiles[id] = Read(id, content);
                read[id] = content;
            }
            catch (Exception e) when (IsDamage(e))
            {
                gone.Remove(id);
                damaged.Add(Path.GetFileName(name));
            }
        }
        foreach (var id in gone) Forget(id);
        Damaged = damaged;
    }

    private void Forget(string id)
    {
        profiles.Remove(id);
        read.Remove(id);
    }

    /// Whoever connects can wait for minutes after he has read it: whether it is still as it was, or somebody else has changed it since. Null: it is gone.
    public bool? IsAsRead(StoredProfile profile)
    {
        try
        {
            return files.Read(FileOf(profile.Id)) is not { } now || !IsStill(profile, now) ? null
                : ReferenceEquals(Find(profile.Id), profile) && read.TryGetValue(profile.Id, out var before) && now.AsSpan().SequenceEqual(before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Whether its file is still the one that it was read from, byte for byte. On any thread, and with what this one has read by now.
    public Func<bool> Watch(StoredProfile profile)
    {
        var before = ReferenceEquals(Find(profile.Id), profile) ? read.GetValueOrDefault(profile.Id) : null;
        return () =>
        {
            try { return before != null && files.Read(FileOf(profile.Id)) is { } now && now.AsSpan().SequenceEqual(before); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        };
    }

    /// Whether it was deleted since somebody has read it, also if another one has its id by now. A file that cannot be read says nothing. On any thread.
    public bool IsGone(StoredProfile profile) => Is(profile, now => now == null || !IsStill(profile, now));

    /// Whether another one has its id by now.
    public bool IsReplaced(StoredProfile profile) => Is(profile, now => now != null && !IsStill(profile, now));

    private bool Is(StoredProfile profile, Func<byte[]?, bool> look)
    {
        try { return look(files.Read(FileOf(profile.Id))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Whether this is what became of it, and not another one with its id.
    private static bool IsStill(StoredProfile profile, byte[] now)
    {
        try { return profile.IsStill((string?)JsonNode.Parse(now)!["mark"]); }
        // It was damaged. No new one is.
        catch (Exception e) when (IsDamage(e)) { return true; }
    }

    /// What reading a file with any content can throw.
    internal static bool IsDamage(Exception e) =>
        e is InvalidDataException or JsonException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException
            or KeyNotFoundException or NullReferenceException or ArgumentException or CryptographicException or OverflowException or RefusedInput or CoreInterface.CoreException;

    private StoredProfile Read(string id, byte[] content)
    {
        var file = JsonNode.Parse(content)!.AsObject();
        var version = (int)file["version"]!;
        if (version is not (Version or VersionThatAsks or VersionProtected)) throw new InvalidDataException("another version");
        byte[]? Bytes(string key) => (string?)file[key] is { } text ? Convert.FromBase64String(text) : null;
        // The library reads it too, so that one that it would not take is noticed here and not in the middle of a connect.
        var data = library.SaveProfile(file["profile"]!.AsObject());
        if ((string?)data["type"] is not ("openvpn" or "code") || (string?)data["id"] != id || string.IsNullOrEmpty((string?)data["name"]))
            throw new InvalidDataException("another profile");
        var profile = new StoredProfile(
            id, data, (string)file["server"]!, (string)file["transport"]!, Bytes("config"),
            Bytes("password"), Bytes("code_secret"),
            [.. (file["left_out"]?.AsArray() ?? []).Select(line => new ProfileLine((int)line!["line"]!, (string)line["text"]!))])
            { Mark = (string?)file["mark"], Protection = ReadProtection(file["protected"]) };
        if (profile.IsProtected != (version == VersionProtected)) throw new InvalidDataException("protected, or not?");
        if (profile.IsProtected && (profile.Mark == null || profile is { Password: null, CodeSecret: null } || IsPlain(profile.Password, PasswordPurpose) || IsPlain(profile.CodeSecret, CodePurpose)))
            throw new InvalidDataException("protected, and a secret that is not");
        if (profile.IsAccount != (profile.Config == null)) throw new InvalidDataException("a VPN without a configuration, or an account with one");
        // Everything is read from `Data` once here, where what is wrong with it is this file's damage, and not later in the middle of something.
        _ = (profile.Name, profile.UserName, profile.FileName, profile.Order, profile.SignsIn, profile.Reconnects, profile.Delivery, profile.Template);
        library.Codes("00"u8.ToArray(), profile.Codes, DateTimeOffset.UnixEpoch);
        // Without this it would send the password alone, to a server that wants a code with it.
        if (profile.HasCodes && profile.CodeSecret == null) throw new InvalidDataException("no code secret");
        return profile;
    }

    private static Protection? ReadProtection(JsonNode? node)
    {
        if (node == null) return null;
        var protection = new Protection(Convert.FromBase64String((string)node["key"]!), Convert.FromBase64String((string)node["challenge"]!));
        return (int)node["format"]! == Protection.Format && protection is { KeyHash.Length: Protection.Length, Challenge.Length: Protection.Length }
            ? protection : throw new InvalidDataException("another protection");
    }

    /// Whether somebody has put a secret there that only Windows encrypts. One of another PC cannot be read at all, and says nothing.
    private bool IsPlain(byte[]? data, string purpose)
    {
        if (data == null) return false;
        try
        {
            SecretBytes.Wipe(protector.Unprotect(data, purpose));
            return true;
        }
        catch (CryptographicException) { return false; }
    }

    public StoredProfile Add(ProfileChange change)
    {
        using var alone = files.Alone();
        Load();
        var id = library.NewId(change.Name!, IsTaken);
        var last = profiles.Values.Select(profile => profile.Order).DefaultIfEmpty(-1).Max();
        var order = last == int.MaxValue ? last : last + 1;
        var data = new JsonObject { ["id"] = id, ["name"] = change.Name, ["type"] = change.IsAccount ? "code" : "openvpn", ["order"] = order };
        return Save(new StoredProfile(id, data, "", "", null, null, null, []) { Mark = NewMark() }, change, null);
    }

    public StoredProfile Change(StoredProfile meant, ProfileChange change) => Change(meant, _ => change);

    /// <param name="meant">As somebody has read it, perhaps long ago. It can have been changed since, but another one with its id is not meant.</param>
    /// <param name="change">Gets the profile as it is now, and nobody else changes it meanwhile.</param>
    /// <exception cref="ProfileGone"/>
    public StoredProfile Change(StoredProfile meant, Func<StoredProfile, ProfileChange> change)
    {
        using var alone = files.Alone();
        Load();
        // It would be written over.
        if (Damaged.Contains(meant.Id + Extension)) throw new IOException("The file cannot be read.");
        var now = Find(meant.Id);
        if (now == null || !meant.IsStill(now.Mark)) throw new ProfileGone(isReplaced: now != null);
        return Save(now, change(now), null);
    }

    /// The profile as it is now.
    /// <exception cref="ProfileGone"/>
    public StoredProfile Current(StoredProfile meant)
    {
        Load();
        var now = Find(meant.Id);
        return now != null && meant.IsStill(now.Mark) ? now : throw new ProfileGone(isReplaced: now != null);
    }

    /// <param name="read">As it was when the user was asked. If one byte of the file is another one by now, nothing is saved.</param>
    /// <param name="keys">From what the user has confirmed. Null when the key is lost, and nothing stays that it would be needed for.</param>
    /// <exception cref="NotConfirmed"/>
    public StoredProfile Change(StoredProfile read, ProfileChange change, HelloKeys? keys)
    {
        using var alone = files.Alone();
        return IsAsRead(read) == true ? Save(read, change, keys, wasAsked: true) : throw new NotConfirmed(Refusal.Changed);
    }

    /// <exception cref="NotConfirmed">A form has shown something else (`ProfileChange.SeenProtected`).</exception>
    public static ChangePlan PlanOf(StoredProfile old, ProfileChange change)
    {
        var signsIn = old.IsAccount || (change.Report?.SignsIn ?? old.SignsIn);
        var asksPassword = !old.IsAccount && (change.AsksPassword ?? old.AsksPassword);
        var asksCode = !old.IsAccount && (change.AsksCode ?? old.AsksCode);
        var givesPassword = signsIn && !asksPassword && !change.RemovesPassword && change.Password is { Length: > 0 };
        var hasPassword = givesPassword || signsIn && !asksPassword && !change.RemovesPassword && old.Password != null;
        var givesCode = signsIn && !asksCode && change.CodeKey != null;
        var hasCode = givesCode || signsIn && !asksCode && !change.RemovesCode && old.CodeSecret != null;
        var isProtected = (hasPassword || hasCode) && (change.Protects ?? old.IsProtected);
        var touches = givesPassword || givesCode || hasPassword != (old.Password != null) || hasCode != (old.CodeSecret != null) || change.Report != null
            || isProtected != old.IsProtected;
        if (touches && change.SeenProtected is { } seen && seen != old.IsProtected) throw new NotConfirmed(Refusal.Changed);
        return new(hasPassword, givesPassword, hasCode, givesCode, isProtected, old.IsProtected && touches, isProtected && touches);
    }

    /// With everything that is kept about it: a new profile can get the same id. That one is made only when all of this is gone.
    /// <param name="meant">As in `Change`.</param>
    /// <exception cref="ProfileGone">There is another one with its id. Nothing was deleted.</exception>
    public void Delete(StoredProfile meant, Networks networks, ActivityLog log)
    {
        var name = FileOf(meant.Id);
        using var alone = files.Alone();
        if (files.Read(name) is { } now && !IsStill(meant, now)) throw new ProfileGone(isReplaced: true);
        files.Delete(name);
        Forget(meant.Id);
        networks.Forget(meant.Id, isHeld: true);
        log.Delete(meant.Id);
        DefaultProfile.Forget(files, meant.Id);
    }

    /// <param name="keys">Those of the old protection, or new ones. Null if nothing protected is opened or encrypted.</param>
    private StoredProfile Save(StoredProfile old, ProfileChange change, HelloKeys? keys, bool wasAsked = false)
    {
        var plan = PlanOf(old, change);
        // It was not protected when somebody has read it.
        if (plan.NeedsOld && !wasAsked) throw new NotConfirmed(Refusal.Changed);
        if (change.Protects == true && !plan.IsProtected) throw new RefusedInput("nothing_to_protect");
        var data = old.Data.DeepClone().AsObject();
        var fields = change.Fields.ToList();
        if (change.Name != null) fields.Add(("name", change.Name));
        if (change.UserName != null) fields.Add(("username", change.UserName));
        if (change.Format is { } format) fields.Add(("otp_template", library.Template(format)));
        var profile = old;
        if (change.Report is { Stored: { } stored } report)
        {
            // Nobody could connect with anything else, and it takes the place of one that is good.
            if (!IsConfiguration(stored)) throw new RefusedInput("not_a_configuration");
            data["config_source_name"] = change.FileName;
            fields.Insert(0, ("otp_delivery", report.OtpDelivery));
            profile = profile with
            {
                Server = report.Server, Transport = report.Transport, Config = protector.Protect(stored, ConfigPurpose),
                LeftOut = [.. report.LeftOut.Select(line => new ProfileLine(line.Line, line.Text))]
            };
        }
        var signsIn = !old.IsAccount && (change.Report?.SignsIn ?? old.SignsIn);
        var asksPassword = signsIn && (change.AsksPassword ?? old.AsksPassword);
        var asksCode = signsIn && (change.AsksCode ?? old.AsksCode);
        if ((change.Codes ?? CodeChange.All(change.CodeKey?.Settings)) is { } codes)
        {
            if (codes.Digits is { } digits) fields.Add(("digits", $"{digits}"));
            if (codes.Period is { } period) fields.Add(("period", $"{period}"));
            if (codes.Algorithm is { } algorithm) fields.Add(("algorithm", algorithm));
        }
        // An old one has none, and its secrets are to belong to it.
        if (plan.IsProtected) profile = profile with { Mark = profile.Mark ?? StoredProfile.Later + NewMark() };
        profile = profile with { Protection = !plan.IsProtected ? null : plan.NeedsKeys ? keys?.Protection ?? throw new NotConfirmed(Refusal.Changed) : old.Protection };
        // What is new would belong to the configuration that is there now. So somebody else must not have changed that.
        if (keys != null && change.Report == null && (plan.HasPassword || plan.HasCodeSecret) && keys.Protection.IsSame(old.Protection)) Open(old, keys).Dispose();
        // Not only no longer used: what the user does not want saved is not in the new file.
        var password = plan.GivesPassword ? SecretBytes.From(change.Password!) : null;
        try
        {
            profile = profile with
            {
                Password = plan.HasPassword ? Secret(old, profile, password, isPassword: true, keys) : null,
                CodeSecret = plan.HasCodeSecret ? Secret(old, profile, plan.GivesCodeSecret ? change.CodeKey!.Hex : null, isPassword: false, keys) : null
            };
        }
        finally { SecretBytes.Wipe(password); }
        fields.Add(("password_mode", asksPassword ? "ask" : signsIn || old.IsAccount && profile.Password != null ? "keychain" : "none"));
        fields.Add(("otp_mode", asksCode ? "ask" : profile.CodeSecret != null ? "totp" : "none"));
        if (old.IsProtected || profile.IsProtected) fields.Add(("require_auth", profile.IsProtected ? "always" : "off"));
        if (!old.IsAccount) fields.Add(("auto_reconnect", (change.Reconnects ?? old.Reconnects) && !asksPassword && !asksCode ? "true" : "false"));
        profile = profile with { Data = library.SaveProfile(data, [.. fields]) };
        var file = new JsonObject
        {
            ["version"] = profile.IsProtected ? VersionProtected : profile.AsksPassword || profile.AsksCode ? VersionThatAsks : Version, ["profile"] = profile.Data.DeepClone(), ["server"] = profile.Server, ["transport"] = profile.Transport,
            ["left_out"] = new JsonArray([.. profile.LeftOut.Select(line => new JsonObject { ["line"] = line.Number, ["text"] = line.Text })]),
            ["config"] = profile.Config is { } config ? Convert.ToBase64String(config) : null,
            ["password"] = profile.Password is { } p ? Convert.ToBase64String(p) : null,
            ["code_secret"] = profile.CodeSecret is { } c ? Convert.ToBase64String(c) : null, ["mark"] = profile.Mark
        };
        if (profile.Protection is { } protection)
            file["protected"] = new JsonObject
            {
                ["format"] = Protection.Format, ["key"] = Convert.ToBase64String(protection.KeyHash), ["challenge"] = Convert.ToBase64String(protection.Challenge)
            };
        var content = Encoding.UTF8.GetBytes(file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // Whatever the library takes and this cannot read would be a damaged file from now on, and nobody could put it right with a command.
        try { profile = Read(old.Id, content); }
        catch (Exception e) when (IsDamage(e)) { throw new RefusedInput("unreadable_profile"); }
        files.Write(FileOf(old.Id), content);
        read[old.Id] = content;
        return profiles[old.Id] = profile;
    }

    private bool IsConfiguration(byte[] stored)
    {
        using var again = library.Review(stored, null);
        return again is { Servers.Count: > 0, Blocking.Count: 0, Stored: not null };
    }

    private static string NewMark() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// One of the two secrets, encrypted for the new file.
    /// <param name="given">Null keeps the old one.</param>
    private byte[] Secret(StoredProfile old, StoredProfile next, byte[]? given, bool isPassword, HelloKeys? keys)
    {
        var kept = isPassword ? old.Password : old.CodeSecret;
        var isSame = old.Protection == null ? next.Protection == null : old.Protection.IsSame(next.Protection) && ReferenceEquals(old.Config, next.Config);
        if (given == null && isSame) return kept!;
        var secret = given ?? Open(old, kept!, isPassword, keys);
        byte[]? check = null;
        try
        {
            var purpose = isPassword ? PasswordPurpose : CodePurpose;
            if (next.Protection == null) return protector.Protect(secret, purpose);
            var data = protector.Protect(keys!.Encrypt(secret, isPassword, Context(next, isPassword)), Protected + purpose);
            // Before it takes the place of the one that there is.
            check = Open(next, data, isPassword, keys);
            return check.AsSpan().SequenceEqual(secret) ? data : throw new NotConfirmed(Refusal.Unusable);
        }
        finally
        {
            SecretBytes.Wipe(check);
            if (given == null) SecretBytes.Wipe(secret);
        }
    }

    private byte[] Open(StoredProfile profile, byte[] data, bool isPassword, HelloKeys? keys)
    {
        var purpose = isPassword ? PasswordPurpose : CodePurpose;
        if (profile.Protection is not { } protection) return protector.Unprotect(data, purpose);
        // Of what somebody else has changed since.
        if (keys == null || !keys.Protection.IsSame(protection)) throw new NotConfirmed(Refusal.Changed);
        var encrypted = protector.Unprotect(data, Protected + purpose);
        try { return keys.Decrypt(encrypted, isPassword, Context(profile, isPassword)); }
        finally { SecretBytes.Wipe(encrypted); }
    }

    /// What a protected secret belongs to: this profile, its place there, and the configuration, which has the server. So nobody can have it sent to another
    /// one. In the order and with the lengths of `BinaryWriter`, so that no two contexts look alike.
    private byte[] Context(StoredProfile profile, bool isPassword)
    {
        var config = profile.IsAccount ? null : Config(profile);
        try
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write(Protection.Format);
            writer.Write(profile.Mark!);
            writer.Write(isPassword ? PasswordPurpose : CodePurpose);
            writer.Write(profile.IsAccount);
            if (config != null) writer.Write(SHA256.HashData(config));
            writer.Flush();
            return bytes.ToArray();
        }
        finally { SecretBytes.Wipe(config); }
    }

    /// The caller wipes it.
    /// <param name="keys">For a protected profile.</param>
    public OpenedSecrets Open(StoredProfile profile, HelloKeys? keys)
    {
        var password = profile.Password is { } data ? Open(profile, data, isPassword: true, keys) : null;
        try { return new(password, profile.CodeSecret is { } secret ? Open(profile, secret, isPassword: false, keys) : null); }
        catch
        {
            SecretBytes.Wipe(password);
            throw;
        }
    }

    /// The caller wipes them.
    public byte[] Config(StoredProfile profile) =>
        protector.Unprotect(profile.Config ?? throw new InvalidOperationException("an account has none"), ConfigPurpose);

    /// Of a profile that is not protected.
    public byte[]? Password(StoredProfile profile) => profile.Password is { } data ? Open(profile, data, isPassword: true, null) : null;
    public byte[]? CodeSecret(StoredProfile profile) => profile.CodeSecret is { } data ? Open(profile, data, isPassword: false, null) : null;

    /// A profile whose secrets come from another PC or another user cannot be used, but can be repaired with the editor. Asks nobody: of a protected one it only
    /// says that Windows can decrypt what Windows Hello has to decrypt after that.
    public bool CanReadSecrets(StoredProfile profile)
    {
        var prefix = profile.IsProtected ? Protected : "";
        try
        {
            if (!profile.IsAccount) SecretBytes.Wipe(Config(profile));
            if (profile.Password is { } password) SecretBytes.Wipe(protector.Unprotect(password, prefix + PasswordPurpose));
            if (profile.CodeSecret is { } secret) SecretBytes.Wipe(protector.Unprotect(secret, prefix + CodePurpose));
            return true;
        }
        catch (CryptographicException) { return false; }
    }

    /// Names of devices: up to Windows 10, `aux.json` is one too.
    private static bool IsDevice(string id) =>
        id is "con" or "prn" or "aux" or "nul" || id.Length == 4 && id[..3] is "com" or "lpt" && char.IsAsciiDigit(id[^1]);

    /// Also by a file that could not be read. Windows does not tell `Acme.json` from `acme.json`.
    private bool IsTaken(string id) =>
        IsDevice(id) || profiles.ContainsKey(id) || files.List(Folder).Contains(FileOf(id), StringComparer.OrdinalIgnoreCase);

    internal static string FileOf(string id) => $"{Folder}/{id}{Extension}";
}
