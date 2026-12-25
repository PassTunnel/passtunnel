using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.State;

namespace PassTunnel.App.Live;

/// A profile as it is on disk. What is secret is only here in its encrypted form.
/// <param name="Data">`profile.json` as the Mac app has it.</param>
/// <param name="Config">Encrypted: it has the private key. Null for an account, which has no VPN, and for Cisco AnyConnect, which has only what is in `Data`.</param>
/// <param name="LeftOut">Its lines that the service leaves out, to show them without decrypting it.</param>
public sealed record StoredProfile(
    string Id, JsonObject Data, string Server, string Transport, byte[]? Config, byte[]? Password, byte[]? CodeSecret,
    IReadOnlyList<ProfileLine> LeftOut)
{
    public string Name => (string)Data["name"]!;
    public string UserName => (string?)Data["username"] ?? "";
    public string FileName => (string?)Data["config_source_name"] ?? "";
    public int Order => (int?)Data["order"] ?? 0;

    /// `VPNType.code` of the library: a user name, a password and a code, any of them, and nothing to connect.
    public bool IsAccount => (string?)Data["type"] == "code";
    public bool IsAnyConnect => (string?)Data["type"] == "anyconnect";

    // Of Cisco AnyConnect alone, as on the Mac.
    public string Host => (string?)Data["host"] ?? "";
    public int Port => (int?)Data["port"] ?? 443;
    public string UserGroup => (string?)Data["usergroup"] ?? "";
    public string Group => (string?)Data["authgroup"] ?? "";

    /// The key of the server that is trusted, `pin-sha256:` and 44 characters, or empty.
    public string Pin => (string?)Data["server_cert"] ?? "";
    public bool TlsOnly => (bool?)Data["tls_only"] == true;
    public SignInTarget Target => new(Host, Port, UserGroup, Group, UserName, Pin);

    // A Mac has them, and this version does not follow them. They stay as they are.
    public bool HasClientCertificate => Data["client_identity"] != null;
    public bool SetsDns => (bool?)Data["set_dns"] != false;
    public bool SetsRoutes => (bool?)Data["set_routes"] != false;

    public bool HasCodes => (string?)Data["otp_mode"] == "totp";
    public bool SignsIn => !IsAccount && (string?)Data["password_mode"] != "none";

    /// The user types it at each connect, and it is never stored.
    public bool AsksPassword => !IsAccount && (string?)Data["password_mode"] == "ask";
    public bool AsksCode => SignsIn && (string?)Data["otp_mode"] == "ask";

    /// The server of an AnyConnect profile asks for the code itself, and it is made or typed only then.
    public bool AnswersWithCode => IsAnyConnect && SendsCodeSeparately;

    /// `autoReconnect` of the Mac. Only for a profile that asks for nothing: what the user typed is not kept for it.
    public bool Reconnects => !IsAccount && !AsksPassword && !AsksCode && (bool?)Data["auto_reconnect"] == true;
    public string Delivery => (string?)Data["otp_delivery"] ?? "combined";
    public bool SendsCodeSeparately => Delivery == "separate";
    public string Template => (string?)Data["otp_template"] ?? "";
    public CodeSettings Codes => Data["totp"] is { } totp
        ? new((int)totp["digits"]!, (int)totp["period"]!, (string)totp["algorithm"]!) : new();
}

/// What the editor or the import wants to be saved. Null keeps what there is.
public sealed record ProfileChange
{
    /// For a new one. What a profile is does not change.
    public bool IsAccount { get; init; }
    public required string Name { get; init; }
    public required string UserName { get; init; }

    /// Not `Custom`: that is the one that is there, and it stays.
    public CodeFormat? Format { get; init; }

    /// A new file, with where it came from.
    public ImportReport? Report { get; init; }
    public string? FileName { get; init; }
    public string? Password { get; init; }
    public CodeKey? CodeKey { get; init; }

    /// Other than those of `CodeKey`, or for the secret that is saved: it stays encrypted as it is.
    public CodeSettings? Codes { get; init; }
    public bool RemovesCode { get; init; }

    /// What is asked at each connect is not kept, even if it is given here or was saved before.
    public bool? AsksPassword { get; init; }
    public bool? AsksCode { get; init; }

    /// `StoredProfile.Reconnects`. A profile that asks for something never does.
    public bool? Reconnects { get; init; }

    /// For Cisco AnyConnect.
    public AnyConnectChange? AnyConnect { get; init; }

    /// Of an account, which can be without one.
    public bool RemovesPassword { get; init; }
}

/// <param name="Shared">What a shared file has beside that, to keep it. For a new profile alone.</param>
public sealed record AnyConnectChange(string Host, int Port, string UserGroup, string Group, string Pin, bool TlsOnly, bool SendsCodeSeparately, JsonObject? Shared = null);

/// The profiles, one file for each. So a save is one write, and a damaged file takes nothing else with it.
public sealed class ProfileStore(IFiles files, IProtector protector, Library library)
{
    private const string Folder = "profiles", Extension = ".json";

    /// 2 has what version 0.9.2 of the app does not know. It would read a profile that asks for the code, and send the password without one, to a
    /// server that wants both. So it is to take such a file for a damaged one, and leave it alone. All others stay as they are for it.
    private const int Version = 1, VersionThatAsks = 2;
    private const string ConfigPurpose = "configuration", PasswordPurpose = "password", CodePurpose = "code secret";

    private readonly Dictionary<string, StoredProfile> profiles = [];

    /// Files that could not be read. They stay as they are, for somebody who can repair them, and their names are not used again.
    public IReadOnlyList<string> Damaged { get; private set; } = [];

    public IReadOnlyList<StoredProfile> All =>
        [.. profiles.Values.OrderBy(profile => profile.Order).ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)];

    public StoredProfile? Find(string id) => profiles.GetValueOrDefault(id);

    public void Load()
    {
        var damaged = new List<string>();
        foreach (var name in files.List(Folder))
        {
            var id = Path.GetFileNameWithoutExtension(name);
            try
            {
                if (!name.EndsWith(Extension) || !library.IsId(id)) throw new InvalidDataException("not a profile");
                profiles[id] = Read(id, files.Read(name) ?? throw new InvalidDataException("gone"));
            }
            catch (Exception e) when (IsDamage(e)) { damaged.Add(Path.GetFileName(name)); }
        }
        Damaged = damaged;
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
        if ((string?)data["type"] is not ("openvpn" or "code" or "anyconnect") || (string?)data["id"] != id || string.IsNullOrEmpty((string?)data["name"]))
            throw new InvalidDataException("another profile");
        var profile = new StoredProfile(
            id, data, (string)file["server"]!, (string)file["transport"]!, Bytes("config"),
            Bytes("password"), Bytes("code_secret"),
            [.. (file["left_out"]?.AsArray() ?? []).Select(line => new ProfileLine((int)line!["line"]!, (string)line["text"]!))]);
        if ((profile.IsAccount || profile.IsAnyConnect) != (profile.Config == null)) throw new InvalidDataException("a VPN without a configuration, or an account with one");
        if (profile.IsAnyConnect)
        {
            library.CheckProfile(data);
            if (profile.Host.Length == 0 || profile.UserName.Length == 0) throw new InvalidDataException("no server or no user name");
            _ = (profile.Port, profile.UserGroup, profile.Group, profile.Pin, profile.TlsOnly, profile.HasClientCertificate, profile.SetsDns, profile.SetsRoutes);
            // What the page shows is where the sign-in goes, whatever else the file says.
            profile = profile with { Server = Library.Address(profile.Host, profile.Port) };
        }
        // Everything is read from `Data` once here, where what is wrong with it is this file's damage, and not later in the middle of something.
        _ = (profile.Name, profile.UserName, profile.FileName, profile.Order, profile.SignsIn, profile.Reconnects, profile.Delivery, profile.Template);
        library.Codes("00"u8.ToArray(), profile.Codes, DateTimeOffset.UnixEpoch);
        // Without this it would send the password alone, to a server that wants a code with it.
        if (profile.HasCodes && profile.CodeSecret == null) throw new InvalidDataException("no code secret");
        return profile;
    }

    public StoredProfile Add(ProfileChange change)
    {
        // What is said of a sign-in is said of the name. If it cannot be taken away from a profile that was deleted, the new one gets another name.
        var id = library.NewId(change.Name, id => IsTaken(id) || change.AnyConnect != null && !SignInRecord.Forget(files, id));
        var last = profiles.Values.Select(profile => profile.Order).DefaultIfEmpty(-1).Max();
        var order = last == int.MaxValue ? last : last + 1;
        var data = change.AnyConnect?.Shared is { } shared ? Library.Kept(shared) : [];
        (data["id"], data["name"], data["order"]) = (id, change.Name, order);
        data["type"] = change.IsAccount ? "code" : change.AnyConnect != null ? "anyconnect" : "openvpn";
        return Save(new StoredProfile(id, data, "", "", null, null, null, []), change);
    }

    public StoredProfile Change(string id, ProfileChange change) => Save(profiles[id], change);

    public void Delete(string id)
    {
        files.Delete(FileOf(id));
        profiles.Remove(id);
    }

    private StoredProfile Save(StoredProfile old, ProfileChange change)
    {
        var data = old.Data.DeepClone().AsObject();
        var fields = new List<(string, string)> { ("name", change.Name), ("username", change.UserName) };
        if (change.Format is { } format) fields.Add(("otp_template", library.Template(format)));
        var profile = old;
        if (change.Report is { Stored: { } stored } report)
        {
            data["config_source_name"] = change.FileName;
            fields.Add(("otp_delivery", report.OtpDelivery));
            profile = profile with
            {
                Server = report.Server, Transport = report.Transport, Config = protector.Protect(stored, ConfigPurpose),
                LeftOut = [.. report.LeftOut.Select(line => new ProfileLine(line.Line, line.Text))]
            };
        }
        if (change.AnyConnect is { } server)
        {
            fields.AddRange([
                ("host", server.Host), ("port", $"{server.Port}"), ("usergroup", server.UserGroup), ("authgroup", server.Group), ("server_cert", server.Pin),
                ("tls_only", server.TlsOnly ? "true" : "false"), ("otp_delivery", server.SendsCodeSeparately ? "separate" : "combined")
            ]);
            profile = profile with { Server = Library.Address(server.Host, server.Port), Transport = "TLS" };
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
        if ((change.Codes ?? change.CodeKey?.Settings) is { } codes)
            fields.AddRange([("digits", $"{codes.Digits}"), ("period", $"{codes.Period}"), ("algorithm", codes.Algorithm)]);
        if (asksCode) profile = profile with { CodeSecret = null };
        else if (change.CodeKey is { } key) profile = profile with { CodeSecret = protector.Protect(key.Hex, CodePurpose) };
        else if (change.RemovesCode) profile = profile with { CodeSecret = null };
        if (!old.IsAccount && !signsIn) profile = profile with { Password = null, CodeSecret = null };
        fields.Add(("password_mode", asksPassword ? "ask" : signsIn || old.IsAccount && profile.Password != null ? "keychain" : "none"));
        fields.Add(("otp_mode", asksCode ? "ask" : profile.CodeSecret != null ? "totp" : "none"));
        if (!old.IsAccount) fields.Add(("auto_reconnect", (change.Reconnects ?? old.Reconnects) && !asksPassword && !asksCode ? "true" : "false"));
        profile = profile with { Data = library.SaveProfile(data, [.. fields]) };
        if (profile.IsAnyConnect) library.CheckProfile(profile.Data);
        var file = new JsonObject
        {
            ["version"] = profile.AsksPassword || profile.AsksCode ? VersionThatAsks : Version, ["profile"] = profile.Data.DeepClone(), ["server"] = profile.Server, ["transport"] = profile.Transport,
            ["left_out"] = new JsonArray([.. profile.LeftOut.Select(line => new JsonObject { ["line"] = line.Number, ["text"] = line.Text })]),
            ["config"] = profile.Config is { } config ? Convert.ToBase64String(config) : null,
            ["password"] = profile.Password is { } p ? Convert.ToBase64String(p) : null,
            ["code_secret"] = profile.CodeSecret is { } c ? Convert.ToBase64String(c) : null
        };
        files.Write(FileOf(old.Id), Encoding.UTF8.GetBytes(file.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        return profiles[old.Id] = profile;
    }

    /// The caller wipes them.
    public byte[] Config(StoredProfile profile) =>
        protector.Unprotect(profile.Config ?? throw new InvalidOperationException("only an OpenVPN profile has one"), ConfigPurpose);

    /// What tells which server a profile has, for the question what goes past a tunnel (`Library.Overlap`).
    public byte[] ServerLines(StoredProfile profile) => profile.IsAnyConnect ? SecretBytes.From($"remote {profile.Host} {profile.Port}\n") : Config(profile);
    public byte[]? Password(StoredProfile profile) => profile.Password is { } data ? protector.Unprotect(data, PasswordPurpose) : null;
    public byte[]? CodeSecret(StoredProfile profile) => profile.CodeSecret is { } data ? protector.Unprotect(data, CodePurpose) : null;

    /// A profile whose secrets come from another PC or another user cannot be used, but can be repaired with the editor.
    public bool CanReadSecrets(StoredProfile profile)
    {
        try
        {
            if (profile.Config != null) SecretBytes.Wipe(Config(profile));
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

    private static string FileOf(string id) => $"{Folder}/{id}{Extension}";
}
