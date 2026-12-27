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
    private const int Version = 1, VersionThatAsks = 2;
    private const string ConfigPurpose = "configuration", PasswordPurpose = "password", CodePurpose = "code secret";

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
        try { return (string?)JsonNode.Parse(now)!["mark"] == profile.Mark; }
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
        if ((int)file["version"]! is not (Version or VersionThatAsks)) throw new InvalidDataException("another version");
        byte[]? Bytes(string key) => (string?)file[key] is { } text ? Convert.FromBase64String(text) : null;
        // The library reads it too, so that one that it would not take is noticed here and not in the middle of a connect.
        var data = library.SaveProfile(file["profile"]!.AsObject());
        if ((string?)data["type"] is not ("openvpn" or "code") || (string?)data["id"] != id || string.IsNullOrEmpty((string?)data["name"]))
            throw new InvalidDataException("another profile");
        var profile = new StoredProfile(
            id, data, (string)file["server"]!, (string)file["transport"]!, Bytes("config"),
            Bytes("password"), Bytes("code_secret"),
            [.. (file["left_out"]?.AsArray() ?? []).Select(line => new ProfileLine((int)line!["line"]!, (string)line["text"]!))]) { Mark = (string?)file["mark"] };
        if (profile.IsAccount != (profile.Config == null)) throw new InvalidDataException("a VPN without a configuration, or an account with one");
        // Everything is read from `Data` once here, where what is wrong with it is this file's damage, and not later in the middle of something.
        _ = (profile.Name, profile.UserName, profile.FileName, profile.Order, profile.SignsIn, profile.Reconnects, profile.Delivery, profile.Template);
        library.Codes("00"u8.ToArray(), profile.Codes, DateTimeOffset.UnixEpoch);
        // Without this it would send the password alone, to a server that wants a code with it.
        if (profile.HasCodes && profile.CodeSecret == null) throw new InvalidDataException("no code secret");
        return profile;
    }

    public StoredProfile Add(ProfileChange change)
    {
        using var alone = files.Alone();
        Load();
        var id = library.NewId(change.Name!, IsTaken);
        var last = profiles.Values.Select(profile => profile.Order).DefaultIfEmpty(-1).Max();
        var order = last == int.MaxValue ? last : last + 1;
        var data = new JsonObject { ["id"] = id, ["name"] = change.Name, ["type"] = change.IsAccount ? "code" : "openvpn", ["order"] = order };
        var mark = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return Save(new StoredProfile(id, data, "", "", null, null, null, []) { Mark = mark }, change);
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
        if (now == null || now.Mark != meant.Mark) throw new ProfileGone(isReplaced: now != null);
        return Save(now, change(now));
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

    private StoredProfile Save(StoredProfile old, ProfileChange change)
    {
        var data = old.Data.DeepClone().AsObject();
        var fields = change.Fields.ToList();
        if (change.Name != null) fields.Add(("name", change.Name));
        if (change.UserName != null) fields.Add(("username", change.UserName));
        if (change.Format is { } format) fields.Add(("otp_template", library.Template(format)));
        var profile = old;
        if (change.Report is { Stored: { } stored } report)
        {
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
        // Not only no longer used: what the user does not want saved is not in the new file.
        if (asksPassword || change.RemovesPassword) profile = profile with { Password = null };
        else if (change.Password is { Length: > 0 } password)
        {
            var bytes = SecretBytes.From(password);
            profile = profile with { Password = protector.Protect(bytes, PasswordPurpose) };
            SecretBytes.Wipe(bytes);
        }
        if ((change.Codes ?? CodeChange.All(change.CodeKey?.Settings)) is { } codes)
        {
            if (codes.Digits is { } digits) fields.Add(("digits", $"{digits}"));
            if (codes.Period is { } period) fields.Add(("period", $"{period}"));
            if (codes.Algorithm is { } algorithm) fields.Add(("algorithm", algorithm));
        }
        if (asksCode) profile = profile with { CodeSecret = null };
        else if (change.CodeKey is { } key) profile = profile with { CodeSecret = protector.Protect(key.Hex, CodePurpose) };
        else if (change.RemovesCode) profile = profile with { CodeSecret = null };
        if (!old.IsAccount && !signsIn) profile = profile with { Password = null, CodeSecret = null };
        fields.Add(("password_mode", asksPassword ? "ask" : signsIn || old.IsAccount && profile.Password != null ? "keychain" : "none"));
        fields.Add(("otp_mode", asksCode ? "ask" : profile.CodeSecret != null ? "totp" : "none"));
        if (!old.IsAccount) fields.Add(("auto_reconnect", (change.Reconnects ?? old.Reconnects) && !asksPassword && !asksCode ? "true" : "false"));
        profile = profile with { Data = library.SaveProfile(data, [.. fields]) };
        var file = new JsonObject
        {
            ["version"] = profile.AsksPassword || profile.AsksCode ? VersionThatAsks : Version, ["profile"] = profile.Data.DeepClone(), ["server"] = profile.Server, ["transport"] = profile.Transport,
            ["left_out"] = new JsonArray([.. profile.LeftOut.Select(line => new JsonObject { ["line"] = line.Number, ["text"] = line.Text })]),
            ["config"] = profile.Config is { } config ? Convert.ToBase64String(config) : null,
            ["password"] = profile.Password is { } p ? Convert.ToBase64String(p) : null,
            ["code_secret"] = profile.CodeSecret is { } c ? Convert.ToBase64String(c) : null, ["mark"] = profile.Mark
        };
        var content = Encoding.UTF8.GetBytes(file.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        // Whatever the library takes and this cannot read would be a damaged file from now on, and nobody could put it right with a command.
        try { profile = Read(old.Id, content); }
        catch (Exception e) when (IsDamage(e)) { throw new RefusedInput("unreadable_profile"); }
        files.Write(FileOf(old.Id), content);
        read[old.Id] = content;
        return profiles[old.Id] = profile;
    }

    /// The caller wipes them.
    public byte[] Config(StoredProfile profile) =>
        protector.Unprotect(profile.Config ?? throw new InvalidOperationException("an account has none"), ConfigPurpose);
    public byte[]? Password(StoredProfile profile) => profile.Password is { } data ? protector.Unprotect(data, PasswordPurpose) : null;
    public byte[]? CodeSecret(StoredProfile profile) => profile.CodeSecret is { } data ? protector.Unprotect(data, CodePurpose) : null;

    /// A profile whose secrets come from another PC or another user cannot be used, but can be repaired with the editor.
    public bool CanReadSecrets(StoredProfile profile)
    {
        try
        {
            if (!profile.IsAccount) SecretBytes.Wipe(Config(profile));
            SecretBytes.Wipe(Password(profile));
            SecretBytes.Wipe(CodeSecret(profile));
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
