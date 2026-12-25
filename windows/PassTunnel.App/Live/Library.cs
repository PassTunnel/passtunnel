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
public sealed record CodeKey(byte[] Hex, CodeSettings Settings) : IDisposable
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
            return new CodeKey(hex ?? throw new InvalidDataException("no secret in the reply"), new CodeSettings(digits, period, algorithm));
        });
    }

    /// What goes to the server as the password.
    public byte[] Compose(byte[] password, string? code, string delivery, string template, string type = "openvpn")
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("password"u8, password).Text("otp"u8, Encoding.UTF8.GetBytes(code ?? ""), isNull: code == null)
            .Text("delivery"u8, delivery).Text("template"u8, template).Text("type"u8, type).Raw("}"u8);
        return Read("codes/compose", request.Written, reply =>
        {
            byte[]? secret = null;
            Fields(reply, (string name, ref Utf8JsonReader reader) => { if (name == "secret") secret = Pinned.ReadString(ref reader); });
            return secret ?? throw new InvalidDataException("no secret in the reply");
        });
    }

    /// <param name="folder">Of the file, for the files it names.</param>
    public ImportReport Review(byte[] config, string folder)
    {
        using var request = new SecretJson();
        request.Raw("{"u8).Text("config"u8, config).Text("base_dir"u8, folder).Raw("}"u8);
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

    /// What the Mac checks before it saves a profile.
    /// <exception cref="RefusedInput">`invalid_field`, with the field.</exception>
    public void CheckProfile(JsonObject profile) =>
        Read("profile-json/check", Encoding.UTF8.GetBytes(new JsonObject { ["profile"] = profile.DeepClone() }.ToJsonString()), _ => true);

    // MARK: Cisco AnyConnect

    /// The address that somebody has pasted. Null when it is none.
    public (string Host, int Port, string UserGroup)? Server(string url) => Read("anyconnect-servers/parse", Request(new { Url = url }), reply =>
        JsonNode.Parse(reply)!["server"] is { } server ? ((string)server["host"]!, (int)server["port"]!, (string)server["usergroup"]!) : ((string, int, string)?)null);

    /// Why it is none, as in fixtures/README.md.
    public string? ServerProblem(string url) => Read("anyconnect-servers/problem", Request(new { Url = url }), reply => (string?)JsonNode.Parse(reply)!["problem"]);
    public string ServerText(string host, int port, string userGroup) => Text("anyconnect-servers/text", Request(new { Host = host, Port = port, Usergroup = userGroup }), "text");

    /// "vpn.example.com:443"
    public static string Address(string host, int port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    // MARK: shared profiles

    /// The profile in a `.passtunnel` file.
    public JsonObject ReadShare(string file) =>
        Read("share-files/decode", Encoding.UTF8.GetBytes(new JsonObject { ["file"] = file }.ToJsonString()), reply => (JsonObject)JsonNode.Parse(reply)!["profile"]!.DeepClone());

    /// The library leaves out what is only for this PC or this user: the user name, the client certificate and what it does not know.
    public string WriteShare(JsonObject profile) => Text(
        "share-files/encode", Encoding.UTF8.GetBytes(new JsonObject { ["profile"] = profile.DeepClone(), ["files"] = new JsonObject() }.ToJsonString()), "file");

    /// What an import takes over, as on the Mac. The form has the rest.
    private static readonly string[] KeptKeys =
        ["badge", "icon", "badge_style", "otp_template", "totp", "session_limit_min", "health_host", "set_dns", "set_routes", "auto_reconnect"];

    public static JsonObject Kept(JsonObject shared)
    {
        var kept = new JsonObject();
        foreach (var key in KeptKeys)
            if (shared[key] is { } value) kept[key] = value.DeepClone();
        return kept;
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

    /// `Custom` for one that is none of the others. One that is empty or wrong counts as `Append`, as it does when the library uses it.
    public CodeFormat FormatOf(string template)
    {
        foreach (var format in Enum.GetValues<CodeFormat>())
            if (format != CodeFormat.Custom && Template(format) == template) return format;
        try { return Read("codes/validate_template", Request(new { Template = template }), reply => (bool)JsonNode.Parse(reply)!["valid"]!) ? CodeFormat.Custom : CodeFormat.Append; }
        catch (RefusedInput) { return CodeFormat.Append; }
    }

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
