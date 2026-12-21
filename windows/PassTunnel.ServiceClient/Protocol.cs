using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PassTunnel.ServiceClient;

/// <summary>What the app asks the service: <c>status</c>, <c>connect</c> or <c>disconnect</c>.</summary>
/// <param name="Config">The OpenVPN profile, for <c>connect</c>. Bytes, so that they can be wiped, as below.</param>
/// <param name="Username">With <paramref name="Secret"/>, for a profile that signs in.</param>
/// <param name="Secret">
/// What OpenVPN sends as the password, with the one-time code already in it (<c>codes/compose</c> of the app's library).
/// </param>
/// <param name="OneTime">
/// Required with a secret. True when a one-time code is in it: the service then hands it to OpenVPN once and wipes it.
/// Without a code the service keeps the password for when the server asks again, usually after an hour.
/// </param>
public sealed record Request(
    string Op, byte[]? Config = null, byte[]? Username = null, byte[]? Secret = null, bool? OneTime = null)
{
    public void Wipe()
    {
        CryptographicOperations.ZeroMemory(Config);
        CryptographicOperations.ZeroMemory(Username);
        CryptographicOperations.ZeroMemory(Secret);
    }
}

/// <summary><c>Code</c> is fixed text a program can compare; <c>Detail</c> is for people.</summary>
/// <param name="SignInSent">
/// Whether the user name and secret went to the server, or may have. If not, a one-time code is still unused.
/// </param>
/// <param name="LeftOut">
/// With <c>connected</c>: routes and DNS servers of the VPN that were not set, each with the reason, for people.
/// </param>
/// <param name="Tunnel">With <c>connected</c>: what was set. The service does not send it yet.</param>
public sealed record Reply(
    string Code, string? Detail = null, bool SignInSent = false, string[]? LeftOut = null, TunnelInfo? Tunnel = null);

/// <summary>What a connection has, for the app to show.</summary>
/// <param name="Address">Of this computer in the tunnel, without the prefix: <c>10.8.0.6</c>.</param>
/// <param name="Routes">With their prefix. <c>0.0.0.0/0</c> alone stands for all traffic.</param>
/// <param name="DnsDomains">The only names the DNS servers are asked for. Empty: every name.</param>
public sealed record TunnelInfo(string Address, string[] Routes, string[] DnsServers, string[] DnsDomains);

/// <summary>Ends an operation with a reply for the client.</summary>
public sealed class RefusedException(string code, string? detail = null) : Exception($"{code}: {detail}")
{
    public Reply Reply { get; } = new(code, detail);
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
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4,
        Converters = { new Pinned.Converter() }
    };

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static async Task Write<T>(Stream stream, T value, CancellationToken cancel)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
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
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new RefusedException("message_too_large");
        // Pinned, so that the garbage collector leaves no copy behind when it moves things.
        var body = GC.AllocateArray<byte>(length, pinned: true);
        try
        {
            await stream.ReadExactlyAsync(body, cancel);
            return JsonSerializer.Deserialize<T>(body, Json) ?? throw new RefusedException("bad_request");
        }
        catch (JsonException)
        {
            throw new RefusedException("bad_request");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }
}
