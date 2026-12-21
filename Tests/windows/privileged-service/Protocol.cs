using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PassTunnel.WindowsPrototype;

internal sealed record Request(string Op, string? Config = null);

/// `Code` is fixed text a program can compare; `Detail` is for people.
internal sealed record Reply(string Code, string? Detail = null);

/// Ends an operation with a reply for the client.
internal sealed class RefusedException(string code, string? detail = null) : Exception($"{code}: {detail}")
{
    public Reply Reply { get; } = new(code, detail);
}

/// One message on the pipe: a 4-byte little-endian length, then that many bytes of UTF-8 JSON.
internal static class Frame
{
    /// Room for a profile with a certificate chain; checked before anything is allocated.
    public const int MaxBytes = 256 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);

    public static async Task Write<T>(Stream stream, T value, CancellationToken cancel)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (body.Length > MaxBytes) throw new RefusedException("message_too_large");
        var message = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, body.Length);
        body.CopyTo(message, 4);
        await stream.WriteAsync(message, cancel);
    }

    public static async Task<T> Read<T>(Stream stream, CancellationToken cancel)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new RefusedException("message_too_large");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancel);
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json) ?? throw new RefusedException("bad_request");
        }
        catch (JsonException)
        {
            throw new RefusedException("bad_request");
        }
    }
}
