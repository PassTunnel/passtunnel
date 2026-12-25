using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PassTunnel.ServiceClient;

/// <summary>What the app asks the service: <c>status</c>, <c>connect</c>, <c>disconnect</c> or <c>update</c>.</summary>
/// <param name="Config">The OpenVPN profile, for <c>connect</c>. Bytes, so that they can be wiped, as below.</param>
/// <param name="Username">With <paramref name="Secret"/>, for a profile that signs in.</param>
/// <param name="Secret">
/// What OpenVPN sends as the password, with the one-time code already in it (<c>codes/compose</c> of the app's library).
/// </param>
/// <param name="OneTime">
/// Required with a secret. True when a one-time code is in it: the service then hands it to OpenVPN once and wipes it.
/// Without a code the service keeps the password for when the server asks again, usually after an hour.
/// </param>
/// <param name="ProfileId">With <c>connect</c>: which profile it is. The service only gives it back, to the same user.</param>
/// <param name="Statement">With <c>update</c>: the signed file about the installer (<c>UpdateStatement</c>). It has the version and the hash.</param>
/// <param name="Background">With <c>update</c>: whether the app is opened again without its window.</param>
/// <param name="SessionId">With <c>disconnect</c>: the only one that may end, also while it still connects. Without it, all of this user.
/// With <c>connect</c>: the name of the new session, 32 small hexadecimal digits that the app has made at random. Without it the service makes one. Any other text, and a name that the service still knows of this user, is a <c>bad_request</c>.</param>
/// <param name="All">With <c>status</c>: every session of this user, in <c>Sessions</c> and <c>Ends</c>. Without it, the oldest alone.</param>
/// <param name="AnyConnect">With <c>connect</c> in place of <paramref name="Config"/>: the session of a Cisco AnyConnect server that the app has signed in to. It needs a <paramref name="ProfileId"/>. A request that has a
/// profile, a user name or a secret beside it is a <c>bad_request</c>: the service gets no password and no code of such a server.</param>
public sealed record Request(
    string Op, byte[]? Config = null, byte[]? Username = null, byte[]? Secret = null, bool? OneTime = null, string? ProfileId = null,
    byte[]? Statement = null, bool? Background = null, string? SessionId = null, bool? All = null, AnyConnectSession? AnyConnect = null)
{
    public void Wipe()
    {
        CryptographicOperations.ZeroMemory(Config);
        CryptographicOperations.ZeroMemory(Username);
        CryptographicOperations.ZeroMemory(Secret);
        CryptographicOperations.ZeroMemory(AnyConnect?.Cookie);
    }
}

/// <summary>What <c>passtunnel-connect.exe signin</c> has given the app in <c>signed_in</c>, as it is (docs/WINDOWS_CONNECT_PROGRAM.md). A value that breaks a rule of that page is a <c>bad_request</c> with the name
/// of the field in the detail.</summary>
/// <param name="Host">The name or address in the profile.</param>
/// <param name="Address">The one the sign-in was connected to. The tunnel goes there and nowhere else.</param>
/// <param name="Pin">The server's key, <c>pin-sha256:</c> and 44 characters.</param>
/// <param name="Cookie">As secret as a password. Bytes, so that they can be wiped.</param>
/// <param name="Udp">False: TLS alone. Null and true: DTLS as well, if the server has it.</param>
public sealed record AnyConnectSession(string Host, int Port, string Address, string Pin, byte[] Cookie, bool? Udp = null);

/// <summary><c>Code</c> is fixed text a program can compare; <c>Detail</c> is for people.</summary>
/// <param name="SignInSent">
/// Whether the user name and secret went to the server, or may have. If not, a one-time code is still unused.
/// With AnyConnect: whether the cookie did. If not, the app can connect with the same one again. If it did, it needs a new sign-in, however the session ended.
/// </param>
/// <param name="LeftOut">
/// With <c>connected</c>: routes and DNS servers of the VPN that were not set, each with the reason, for people.
/// </param>
/// <param name="Tunnel">With <c>connected</c>: what was set.</param>
/// <param name="Reason">With <c>connect_failed</c> and <c>disconnected</c>: which end it was, one of <see cref="Reasons"/>. With <see cref="ConnectCodes.AdapterMissing"/> of AnyConnect: why there is none.</param>
/// <param name="Line">With <c>config_not_allowed</c>: the first line that is not allowed. Null if it is not about one line.</param>
/// <param name="ProfileId">With <c>connecting</c> and <c>connected</c>: what the app called the profile.</param>
/// <param name="Since">With <c>connected</c>: when it came up.</param>
/// <param name="ConnectMilliseconds">With <c>connected</c>: how long that took.</param>
/// <param name="LastEnd">How this user's last session ended, since the service has started.</param>
/// <param name="SessionId">With <c>connecting</c> and <c>connected</c>, and in the reply to the <c>connect</c> that made it however that went: this one session. The service never gives the same to another one. A name that the app has made is refused as long as the service knows this user's session or end with it, and no longer.</param>
/// <param name="Sessions">With <c>status</c> and <c>All</c>: each session of this user, the oldest first, as the reply to <c>status</c> about that one. Empty if there is none. If all of it is too much for one message, details and what was left out are cut short, here and in <c>Ends</c>, and the reply itself has no <c>Tunnel</c>.</param>
/// <param name="Ends">With <c>status</c> and <c>All</c>: how the last session of each profile of this user ended, since the service has started.</param>
/// <param name="Server">AnyConnect, with <c>connect_failed</c> and <c>disconnected</c>: what the server has to do with it. Null if nothing.</param>
/// <param name="Reconnecting">AnyConnect, with <c>connected</c>: true while the connection to the server is broken and the same session is tried again, for 90 seconds at most. Routes and DNS stay meanwhile.</param>
/// <param name="Expires">AnyConnect, with <c>connected</c>: when the server ends the session, if it has said so.</param>
/// <param name="AnyConnectProblem">With <c>status</c> and <c>All</c>: why the installer has left no adapter for AnyConnect, <see cref="Reasons.OtherDriver"/> or <see cref="Reasons.NotAdded"/>, so that nobody signs in for nothing. Null if it has left one. Whether that one is still there, only <c>connect</c> finds out.</param>
public sealed record Reply(
    string Code, string? Detail = null, bool SignInSent = false, string[]? LeftOut = null, TunnelInfo? Tunnel = null,
    string? Reason = null, ConfigLine? Line = null, string? ProfileId = null, DateTimeOffset? Since = null,
    long? ConnectMilliseconds = null, SessionEnd? LastEnd = null, string? SessionId = null,
    Reply[]? Sessions = null, SessionEnd[]? Ends = null, ServerEnd? Server = null, bool? Reconnecting = null, DateTimeOffset? Expires = null, string? AnyConnectProblem = null);

/// <summary>The end of a session. Fixed text, except <c>Detail</c>.</summary>
/// <param name="ConnectMilliseconds">Null if it did not come up.</param>
/// <param name="SignInSent">As in the reply.</param>
/// <param name="Detail">In <c>Ends</c> only, as in the reply that ended it. It can have words of the server in it, also ones that repeat the sign-in, so nobody may show it as it is.</param>
/// <param name="SessionId">In <c>Ends</c> only: which session it was.</param>
/// <param name="Server">In <c>Ends</c> only, as in the reply that ended it.</param>
public sealed record SessionEnd(
    string ProfileId, DateTimeOffset At, string Code, string? Reason = null, long? ConnectMilliseconds = null, bool SignInSent = false, string? Detail = null,
    string? SessionId = null, ServerEnd? Server = null);

/// <summary>What the server has to do with the end of an AnyConnect session.</summary>
/// <param name="Message">With <see cref="Reasons.ServerEnded"/> and <see cref="Reasons.ServerRefused"/>: its words, up to 255 characters, if it gave any. To be shown as plain text and as the server's. The cookie is not in it.</param>
/// <param name="Limit">With <see cref="Reasons.ServerEnded"/>: <c>session</c> or <c>idle</c> if the time is up that the server gave the session, or that it may be without traffic.</param>
/// <param name="Pin">With <see cref="Reasons.KeyChanged"/>: the key that was seen, <c>pin-sha256:</c> and 44 characters.</param>
public sealed record ServerEnd(string? Message = null, string? Limit = null, string? Pin = null);

/// <param name="Reason">For people.</param>
public sealed record ConfigLine(int Number, string Directive, string Reason);

/// <summary>What <c>Reply.Code</c> can be for a <c>connect</c> that does not go together with a connection that is there.</summary>
public static class ConnectCodes
{
    /// <summary>This user is connected with this profile, or the request names none and this user has any connection.</summary>
    public const string AlreadyConnected = "already_connected";

    /// <summary>Every network adapter that the installer has made for OpenVPN has a connection of this user, or there are as many connections of all kinds.</summary>
    public const string TooMany = "too_many_connections";

    /// <summary>This user has an AnyConnect connection, and there is one at a time. The detail is its <c>ProfileId</c>, and nothing else. OpenVPN can go beside it.</summary>
    public const string OneAnyConnect = "anyconnect_connected";

    /// <summary>
    /// The adapter that the connection needs is not there. For AnyConnect it is one of its own: OpenVPN can work without it. <c>Reason</c> is <see cref="Reasons.OtherDriver"/> or <see cref="Reasons.NotAdded"/> then,
    /// and null for OpenVPN.
    /// </summary>
    public const string AdapterMissing = "adapter_missing";

    /// <summary>Somebody else is connected.</summary>
    public const string InUse = "in_use";

    /// <summary>
    /// Both VPNs carry all traffic, or one does and the other a large part of the internet. The detail is the <c>ProfileId</c> of the other one, and
    /// nothing else. Known only once the server has let the user in.
    /// </summary>
    public const string FullTunnel = "full_tunnel_conflict";

    /// <summary>
    /// The VPN's own network, in which this computer gets its address, overlaps that of the other one, or has its server or DNS server in it. The detail is
    /// the <c>ProfileId</c> of the other one, and nothing else. Known only once the server has let the user in.
    /// </summary>
    public const string SameNetwork = "address_conflict";
}

/// <summary>What <c>Reply.Reason</c> can be. Fixed text, as <c>Code</c>.</summary>
public static class Reasons
{
    /// <summary>Somebody asked for the end, or the service stops.</summary>
    public const string Requested = "requested";

    /// <summary>The user signed out of the Windows session in which the connection was started.</summary>
    public const string SignedOut = "signed_out";

    /// <summary>The user was removed from the group whose members may use the service.</summary>
    public const string NotAMember = "not_a_member";

    /// <summary>Not connected within <see cref="PipeClient.ConnectSeconds"/>.</summary>
    public const string Timeout = "timeout";

    /// <summary>The server no longer answers. The detail is OpenVPN's word for how it noticed.</summary>
    public const string ServerLost = "server_lost";

    /// <summary>OpenVPN has ended by itself. The detail is its reason, if it gave one.</summary>
    public const string OpenVpnExited = "openvpn_exited";

    /// <summary>OpenVPN did not get as far as talking to the service.</summary>
    public const string OpenVpnNotStarted = "openvpn_not_started";

    /// <summary>The server gave another address to a connection that was up.</summary>
    public const string AddressChanged = "address_changed";

    /// <summary>Something else took away what the service had set.</summary>
    public const string RouteLost = "route_lost", DnsLost = "dns_lost", FilterLost = "filter_lost";

    // Those below are of AnyConnect alone. `server_lost` is the end after 90 seconds in which the server did not come back.

    /// <summary>The server does not know the session any more. The user has to sign in again.</summary>
    public const string SessionRefused = "session_refused";

    /// <summary>The server has ended the session. <see cref="ServerEnd"/> says why, if the server did. The user can sign in again.</summary>
    public const string ServerEnded = "server_ended";

    /// <summary>After a break the server gave another address or other networks. The user can sign in again.</summary>
    public const string SettingsChanged = "settings_changed";

    /// <summary>The server answered, but gives no tunnel. <see cref="ServerEnd"/> has its words, if it gave any.</summary>
    public const string ServerRefused = "server_refused";

    /// <summary>The server has another key than at the sign-in. The cookie was not sent. <see cref="ServerEnd"/> has the key.</summary>
    public const string KeyChanged = "key_changed";

    /// <summary>Nobody answers at the address, or the encryption does not come about. The cookie was not sent.</summary>
    public const string NoConnection = "no_connection";

    /// <summary>What the server or the program says about the tunnel cannot be used.</summary>
    public const string BadSettings = "bad_settings";

    /// <summary>The program for the tunnel has ended without a reason, or says what it must not. The detail is for the log.</summary>
    public const string ProgramFailed = "program_failed";

    // With `adapter_missing` of AnyConnect, and in `AnyConnectProblem`.

    /// <summary>The installer has made none, because it would have changed the adapters of another program, or the driver which that program has brought is too old. Bring that program and its driver up to date, and then install again.</summary>
    public const string OtherDriver = "other_driver";

    /// <summary>The installer could not make it, or it is gone. Install again.</summary>
    public const string NotAdded = "not_added";
}

/// <summary>What <c>Reply.Code</c> can be for an <c>update</c>, besides those for everybody who asks and those of an obstacle to a connect.</summary>
public static class UpdateCodes
{
    /// <summary>The statement is right. Now the client writes the installer, as many bytes as were signed and nothing around them, and gets a second reply.</summary>
    public const string SendInstaller = "send_installer";

    /// <summary>The installer runs. It replaces the app when no copy of it is open any more, so the app ends now.</summary>
    public const string Started = "update_started";

    /// <summary>The signature or the file is wrong.</summary>
    public const string NotGenuine = "update_not_genuine";

    /// <summary>Not newer than what is installed.</summary>
    public const string NotNewer = "update_not_newer";

    /// <summary>Another one is at work.</summary>
    public const string InProgress = "update_in_progress";

    /// <summary>The app is open in the Windows session of somebody else.</summary>
    public const string AppOpen = "app_open";

    /// <summary>This user has sent too many installers in the last hour, or an update has just failed.</summary>
    public const string Later = "update_later";

    /// <summary>The setup did not start it. The detail has its exit code.</summary>
    public const string Failed = "update_failed";

    /// <summary>With <c>connect</c>: the installer has just started the new service and is not done.</summary>
    public const string Updating = "updating";
}

/// <summary>What a connection has, for the app to show.</summary>
/// <param name="Address">Of this computer in the tunnel, without the prefix: <c>10.8.0.6</c>.</param>
/// <param name="Routes">What goes through the tunnel, its own network first, with the prefix. <c>0.0.0.0/0</c> alone stands for all traffic.</param>
/// <param name="DnsServers">Those the service has set. Empty: DNS is as it was.</param>
/// <param name="DnsDomains">The only names the DNS servers are asked for. Empty: every name.</param>
/// <param name="Excluded">AnyConnect: networks that go past the tunnel although they are within <paramref name="Routes"/>. Null if there are none.</param>
public sealed record TunnelInfo(string Address, string[] Routes, string[] DnsServers, string[] DnsDomains, string[]? Excluded = null);

/// <summary>Ends an operation with a reply for the client.</summary>
public sealed class RefusedException(string code, string? detail = null, ConfigLine? line = null, string? reason = null) : Exception($"{code}: {detail}")
{
    public Reply Reply { get; } = new(code, detail, Reason: reason, Line: line);
}

/// Arrays that the garbage collector does not move, so that wiping one leaves no copy behind.
internal static class Pinned
{
    public static byte[] Copy(ReadOnlySpan<byte> value)
    {
        var copy = GC.AllocateUninitializedArray<byte>(value.Length, pinned: true);
        value.CopyTo(copy);
        return copy;
    }

    /// A JSON string as UTF-8.
    public static byte[] ReadString(ref Utf8JsonReader reader)
    {
        var buffer = GC.AllocateArray<byte>(reader.ValueSpan.Length, pinned: true);
        try { return Copy(buffer.AsSpan(0, reader.CopyString(buffer))); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    /// Base64, as the serializer reads and writes byte arrays.
    public sealed class Converter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException();
            var text = ReadString(ref reader);
            try
            {
                return Base64.DecodeFromUtf8InPlace(text, out var length) == OperationStatus.Done
                    ? Copy(text.AsSpan(0, length)) : throw new JsonException();
            }
            finally { CryptographicOperations.ZeroMemory(text); }
        }

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) => writer.WriteBase64StringValue(value);
    }
}

/// One message on the pipe: a 4-byte little-endian length, then that many bytes of UTF-8 JSON.
internal static class Frame
{
    /// The largest profile the service checks is 128 KiB, which is 171 KiB as Base64. Checked before anything is allocated.
    public const int MaxBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        // An app and a service of different versions do not trip over a field that says nothing.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4,
        Converters = { new Pinned.Converter() }
    };

    /// A newer service may say more than this app knows. A request with something unknown in it is refused.
    /// It is deeper too: a list of sessions, each with its tunnel and the lists in that.
    private static readonly JsonSerializerOptions ReplyJson = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip, MaxDepth = 6 };

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, value is Reply ? ReplyJson : Json);

    public static bool Fits(Reply reply) => JsonSerializer.SerializeToUtf8Bytes(reply, ReplyJson).Length <= MaxBytes;

    public static async Task Write<T>(Stream stream, T value, CancellationToken cancel)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, value is Reply ? ReplyJson : Json);
        var message = GC.AllocateArray<byte>(4 + body.Length, pinned: true);
        try
        {
            if (body.Length > MaxBytes) throw new RefusedException("message_too_large");
            BinaryPrimitives.WriteInt32LittleEndian(message, body.Length);
            body.CopyTo(message, 4);
            await stream.WriteAsync(message, cancel);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
            CryptographicOperations.ZeroMemory(message);
        }
    }

    public static async Task<T> Read<T>(Stream stream, CancellationToken cancel)
    {
        var message = await ReadMessage(stream, cancel);
        try { return Parse<T>(message); }
        finally { CryptographicOperations.ZeroMemory(message); }
    }

    /// The caller wipes it.
    public static async Task<byte[]> ReadMessage(Stream stream, CancellationToken cancel)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new RefusedException("message_too_large");
        // Pinned, so that the garbage collector leaves no copy behind when it moves things.
        var body = GC.AllocateArray<byte>(length, pinned: true);
        try
        {
            await stream.ReadExactlyAsync(body, cancel);
            return body;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(body);
            throw;
        }
    }

    public static T Parse<T>(byte[] message)
    {
        try { return JsonSerializer.Deserialize<T>(message, typeof(T) == typeof(Reply) ? ReplyJson : Json) ?? throw new RefusedException("bad_request"); }
        catch (JsonException) { throw new RefusedException("bad_request"); }
    }
}
