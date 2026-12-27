using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PassTunnel.App.State;
using PassTunnel.CoreInterface;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// The library refuses what it was given: a kind of fixtures/README.md, and what it names.
public sealed class RefusedInput(string kind, string? detail = null) : Exception(kind)
{
    public string Kind => Message;
    public string? Detail => detail;
}

/// A code secret as the library reads it: its bytes in hex, as UTF-8.
/// <param name="Settings">Only a link brings some. Null for the secret alone, which says nothing about them.</param>
public sealed record CodeKey(byte[] Hex, CodeSettings? Settings) : IDisposable
{
    public void Dispose() => SecretBytes.Wipe(Hex);
}

/// <summary>The codes around one moment.</summary>
/// <param name="End">When <paramref name="Next"/> takes over, in seconds since 1970. It names the code's time.</param>
public sealed record CodeMoment(string Current, string Next, long End, int Period)
{
    public double SecondsLeft(DateTimeOffset now) => End - now.ToUnixTimeMilliseconds() / 1000.0;
    public CodeState ToState(DateTimeOffset now) => new(Current, Next, SecondsLeft(now), Period);
}

/// <summary>An .ovpn file as the library read it. <c>Stored</c> holds the private key.</summary>
/// <param name="Skipped">Lines the import leaves out on every system.</param>
/// <param name="LeftOut">Lines that stay in the profile and that the service leaves out on Windows.</param>
/// <param name="Outside">Files it has taken in that are not in its folder: their directive, and as the text the full path.</param>
/// <param name="Blocking">Lines that refuse the file, on every system or only on Windows.</param>
public sealed record ImportReport(
    byte[]? Stored, IReadOnlyList<ReportLine> Skipped, IReadOnlyList<ReportLine> LeftOut, IReadOnlyList<ReportLine> Outside, IReadOnlyList<ReportLine> Blocking,
    IReadOnlyList<ReportServer> Servers,
    IReadOnlyList<ReportCertificate> Certificates, string PasswordMode, string OtpMode, string OtpDelivery,
    string? Username, string? Password, IReadOnlyList<string> Needs) : IDisposable
{
    public bool SignsIn => PasswordMode != "none";
    public bool NeedsCode => Needs.Contains("code_secret");
    public string Server => Servers is [var first, ..] ? $"{first.Host}:{first.Port}" : "";
    public string Transport => Servers is [{ Tcp: true }, ..] ? "TCP" : "UDP";
    public void Dispose() => SecretBytes.Wipe(Stored);
}

/// <summary>What a `.passtunnel` file has. <c>Config</c> has the private key, and is null for an account.</summary>
public sealed record SharedProfile(JsonObject Profile, byte[]? Config) : IDisposable
{
    public void Dispose() => SecretBytes.Wipe(Config);
}

public sealed record ReportLine(int Line, string Directive, string Text, string Reason = "");
public sealed record WindowsLines(ReportLine[] LeftOut, ReportLine[] Refused, ReportLine[] Outside);
public sealed record ReportServer(string Host, string Port, bool Tcp);
public sealed record ReportCertificate(string Name, string? File);

/// <summary>As `tunnel-overlaps` in fixtures/README.md.</summary>
public sealed record TunnelOverlap(
    string[] Routes, string[] Domains, bool EveryName, bool TakesAllTraffic, bool OtherTakesAllTraffic, bool TrafficConflict, string? AddressNetwork, string[] DnsServers, string[] OtherDnsServers)
{
    public Overlap With(ProfileState other, string? held) =>
        new(other, Routes, Domains, EveryName, TakesAllTraffic, OtherTakesAllTraffic, TrafficConflict, AddressNetwork, DnsServers.FirstOrDefault(), OtherDnsServers.FirstOrDefault(), held);
}

/// The operations of PassTunnelAppCore.dll that the app uses (docs/WINDOWS_C_INTERFACE.md). All rules about profiles, codes and
/// secrets are there and nowhere here.
public sealed class Library(PassTunnelCore core)
{
    public const string FileName = "PassTunnelAppCore.dll";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    /// `hex` is a secret as in `CodeKey`.
    public CodeMoment Codes(byte[] hex, CodeSettings settings, DateTimeOffset now)
    {
        var time = now.ToUnixTimeSeconds();
        var end = time + Number("totp/remaining", Request(new { settings.Period, Time = time }), "remaining");
        return new CodeMoment(Code(hex, settings, time), Code(hex, settings, end), end, settings.Period);
    }

    private string Code(byte[] hex, CodeSettings settings, long time)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("secret_hex"u8, hex).Text("algorithm"u8, settings.Algorithm)
            .Raw(Encoding.UTF8.GetBytes($",\"digits\":{settings.Digits},\"period\":{settings.Period},\"time\":{time}}}"));
        return Text("totp/code", request.Written, "code");
    }

    /// What a user typed or pasted: a link, which brings its own settings, or the secret alone.
    public CodeKey ReadSecret(string text)
    {
        text = text.Trim();
        var isLink = text.StartsWith("otpauth", StringComparison.OrdinalIgnoreCase);
        var bytes = SecretBytes.From(text);
        using var request = new SecretJson();
        request.Raw("{"u8).Text(isLink ? "uri"u8 : "input"u8, bytes).Raw("}"u8);
        SecretBytes.Wipe(bytes);
        return Read(isLink ? "otpauth/parse" : "totp/decode_secret", request.Written, reply =>
        {
            byte[]? hex = null;
            int digits = 6, period = 30;
            var algorithm = "sha1";
            Fields(reply, (string name, ref Utf8JsonReader reader) =>
            {
                if (name is "hex" or "secret_hex") hex = Pinned.ReadString(ref reader);
                else if (name == "digits") digits = reader.GetInt32();
                else if (name == "period") period = reader.GetInt32();
                else if (name == "algorithm") algorithm = reader.GetString()!;
            });
            return new CodeKey(hex ?? throw new InvalidDataException("no secret in the reply"), isLink ? new CodeSettings(digits, period, algorithm) : null);
        });
    }

    /// What goes to the server as the password.
    public byte[] Compose(byte[] password, string? code, string delivery, string template)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("password"u8, password).Text("otp"u8, Encoding.UTF8.GetBytes(code ?? ""), isNull: code == null)
            .Text("delivery"u8, delivery).Text("template"u8, template).Text("type"u8, "openvpn").Raw("}"u8);
        return Read("codes/compose", request.Written, reply =>
        {
            byte[]? secret = null;
            Fields(reply, (string name, ref Utf8JsonReader reader) => { if (name == "secret") secret = Pinned.ReadString(ref reader); });
            return secret ?? throw new InvalidDataException("no secret in the reply");
        });
    }

    /// <param name="folder">Of the file, for the files it names. Null: it may name none.</param>
    public ImportReport Review(byte[] config, string? folder)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("config"u8, config);
        if (folder != null) request.Text("base_dir"u8, folder);
        request.Raw("}"u8);
        return Read("ovpn-import/review", request.Written, reply =>
        {
            byte[]? stored = null;
            var others = new Dictionary<string, object?>();
            Fields(reply, (string name, ref Utf8JsonReader reader) =>
            {
                switch (name)
                {
                    case "stored": if (reader.TokenType == JsonTokenType.String) stored = Pinned.ReadString(ref reader); break;
                    case "skipped" or "blocking": others[name] = JsonSerializer.Deserialize<ReportLine[]>(ref reader, Json); break;
                    case "windows": others[name] = JsonSerializer.Deserialize<WindowsLines>(ref reader, Json); break;
                    case "servers": others[name] = JsonSerializer.Deserialize<ReportServer[]>(ref reader, Json); break;
                    case "certificates": others[name] = JsonSerializer.Deserialize<ReportCertificate[]>(ref reader, Json); break;
                    case "needs": others[name] = JsonSerializer.Deserialize<string[]>(ref reader, Json); break;
                    default: others[name] = reader.GetString(); break;
                }
            });
            T Get<T>(string name) => (T)(others.GetValueOrDefault(name) ?? throw new InvalidDataException($"no {name} in the reply"));
            var windows = Get<WindowsLines>("windows");
            return new ImportReport(
                stored, Get<ReportLine[]>("skipped"), windows.LeftOut, windows.Outside, [.. Get<ReportLine[]>("blocking"), .. windows.Refused], Get<ReportServer[]>("servers"),
                Get<ReportCertificate[]>("certificates"), Get<string>("password_mode"), Get<string>("otp_mode"), Get<string>("otp_delivery"),
                others.GetValueOrDefault("username") as string, others.GetValueOrDefault("password") as string, Get<string[]>("needs"));
        });
    }

    /// A `.passtunnel` file, of any of the systems.
    public SharedProfile ReadShare(byte[] file)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("file"u8, file).Raw("}"u8);
        return Read("share-files/decode", request.Written, reply =>
        {
            JsonObject? profile = null;
            byte[]? config = null;
            Fields(reply, (string name, ref Utf8JsonReader reader) =>
            {
                if (name == "profile") profile = (JsonObject)JsonNode.Parse(ref reader)!;
                else if (name == "files")
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var isConfig = reader.ValueTextEquals(SharedConfig);
                        reader.Read();
                        if (isConfig) config = Pinned.ReadString(ref reader);
                    }
            });
            return new SharedProfile(profile ?? throw new InvalidDataException("no profile in the reply"), config);
        });
    }

    /// The caller wipes it: the private key is in it.
    public byte[] WriteShare(JsonObject profile, byte[]? config)
    {
        using var request = new SecretJson();
        request.Raw("{\"profile\":"u8).Raw(Encoding.UTF8.GetBytes(profile.ToJsonString())).Raw(",\"files\":{"u8);
        if (config != null) request.Raw("\""u8).Raw(SharedConfig).Raw("\":\""u8).Escaped(config).Raw("\""u8);
        request.Raw("}}"u8);
        return Bytes("share-files/encode", request.Written, "file");
    }

    private static ReadOnlySpan<byte> SharedConfig => "config.ovpn"u8;

    /// A configuration without any user name and password in it. The caller wipes it.
    public byte[] WithoutCredentials(byte[] config)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("config"u8, config).Raw("}"u8);
        return Bytes("ovpn-inliner/strip_credentials", request.Written, "output");
    }

    /// The real name of a key that somebody has typed, and its value as `show` has it.
    /// <exception cref="RefusedInput">There is no such key, or not in this type, or the value does not go with it.</exception>
    public (string Key, string Value) ReadSetting(string type, string key, string value) => Read("profile-fields/set", Request(new { Type = type, Key = key, Value = value }), reply =>
    {
        var set = JsonNode.Parse(reply)!;
        return ((string)set["canonical_key"]!, (string)set["stored"]!);
    });

    /// `profile.json` as the Mac app writes it, with these fields set. Keys of a newer version stay.
    public JsonObject SaveProfile(JsonObject profile, params (string Key, string Value)[] fields)
    {
        var request = new JsonObject
        {
            ["stored"] = profile.DeepClone(),
            ["set"] = new JsonArray([.. fields.Select(field => new JsonObject { ["key"] = field.Key, ["value"] = field.Value })])
        };
        return Read("profile-json/save", Encoding.UTF8.GetBytes(request.ToJsonString()), reply => (JsonObject)JsonNode.Parse(reply)!["saved"]!.DeepClone());
    }

    /// What a profile and a tunnel that is up would both take. `last` is what the profile's own tunnel had the last time. `otherConfig` is null if it is not known.
    /// <param name="isPart">Whether the service has left something of `last` out.</param>
    /// <param name="leftOut">What it has left out of `other`.</param>
    public TunnelOverlap Overlap(byte[] config, TunnelInfo? last, bool isPart, TunnelInfo other, IReadOnlyList<string> leftOut, byte[]? otherConfig)
    {
        var had = JsonSerializer.SerializeToNode(last, Json);
        if (isPart) had!["is_part"] = true;
        var has = JsonSerializer.SerializeToNode(other, Json)!;
        has["left_out"] = JsonSerializer.SerializeToNode(leftOut);
        using var request = new SecretJson();
        request.Raw("{"u8).Text("config"u8, config).Raw(Encoding.UTF8.GetBytes(
            $",\"last\":{had?.ToJsonString() ?? "null"},\"other\":{has.ToJsonString()}"));
        if (otherConfig != null) request.Text("other_config"u8, otherConfig);
        request.Raw("}"u8);
        return Read("tunnel-overlaps/find", request.Written, reply => JsonSerializer.Deserialize<TunnelOverlap>(reply, Json)!);
    }

    public string Template(CodeFormat format) =>
        Text("codes/presets", Request(new { Preset = format.ToString().ToLowerInvariant() }), "template");

    /// An id that `isTaken` does not have.
    public string NewId(string name, Func<string, bool> isTaken)
    {
        var first = Text("slugs/make", Request(new { ProfileName = name }), "id");
        var id = first;
        for (var n = 2; isTaken(id); n++) id = Text("slugs/suffixed", Request(new { Base = first, N = n }), "id");
        return id;
    }

    public bool IsId(string id) => Read("slugs/is_valid", Request(new { Id = id }), reply => (bool)JsonNode.Parse(reply)!["valid"]!);

    // MARK: calls

    private delegate T Reader<T>(byte[] reply);
    private delegate void Field(string name, ref Utf8JsonReader reader);

    private static byte[] Request<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    private string Text(string operation, ReadOnlySpan<byte> request, string key) => Read(operation, request, reply => (string)JsonNode.Parse(reply)![key]!);

    /// In an array that the caller wipes.
    private byte[] Bytes(string operation, ReadOnlySpan<byte> request, string key) => Read(operation, request, reply =>
    {
        byte[]? value = null;
        Fields(reply, (string name, ref Utf8JsonReader reader) => { if (name == key) value = Pinned.ReadString(ref reader); });
        return value ?? throw new InvalidDataException($"no {key} in the reply");
    });

    private int Number(string operation, ReadOnlySpan<byte> request, string key) => Read(operation, request, reply => (int)JsonNode.Parse(reply)![key]!);

    /// Calls, throws what the library refuses, and wipes the reply.
    private T Read<T>(string operation, ReadOnlySpan<byte> request, Reader<T> read)
    {
        var reply = core.Call(operation, request);
        try
        {
            if (reply.AsSpan().StartsWith("{\"error\":"u8))
            {
                var error = JsonNode.Parse(reply)!["error"]!;
                // Whole lines of a profile are in `violations`, which the app does not show here.
                throw new RefusedInput((string)error["kind"]!, (string?)error["detail"]);
            }
            return read(reply);
        }
        finally { SecretBytes.Wipe(reply); }
    }

    private static void Fields(byte[] json, Field read)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            var before = reader.TokenStartIndex;
            read(name, ref reader);
            if (reader.TokenStartIndex == before) reader.Skip();
        }
    }
}
