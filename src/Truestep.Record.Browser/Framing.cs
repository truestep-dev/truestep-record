using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truestep.Record.Browser;

/// <summary>
/// Native-messaging framing, used on both legs of the probe (browser ↔ host over stdio, host ↔ recorder over the
/// pipe): a 4-byte little-endian length, then that many bytes of UTF-8 JSON (one object).
/// </summary>
public static class Framing
{
    /// <summary>The browser's own limit for messages from the host is 1 MB; the same cap applies in every direction.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    /// <summary>Reads one message. Returns null at a clean end of stream (between messages).</summary>
    /// <exception cref="InvalidDataException">truncated frame, length out of range, or not a JSON object.</exception>
    public static async Task<JsonObject?> ReadAsync(Stream s, CancellationToken ct = default)
    {
        var header = new byte[4];
        int got = await ReadFullyAsync(s, header, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < 4) throw new InvalidDataException("truncated frame header");
        int len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len <= 0 || len > MaxMessageBytes) throw new InvalidDataException($"frame length out of range: {len}");
        var body = new byte[len];
        if (await ReadFullyAsync(s, body, ct).ConfigureAwait(false) < len) throw new InvalidDataException("truncated frame");
        try
        {
            return JsonNode.Parse(body) as JsonObject ?? throw new InvalidDataException("message is not a JSON object");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("message is not valid JSON", ex);
        }
    }

    /// <summary>JSON as written on the wire: non-ASCII as UTF-8, not \uXXXX (a Japanese page title would otherwise grow
    /// sixfold). Safe here: the bytes go over stdio and a pipe, never into HTML.</summary>
    private static readonly JsonSerializerOptions Wire = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The UTF-8 body of a message as <see cref="WriteAsync"/> writes it.</summary>
    public static byte[] Encode(JsonObject message) => Encoding.UTF8.GetBytes(message.ToJsonString(Wire));

    /// <summary>Writes one message (and flushes). Callers serialize writes to one stream themselves.</summary>
    /// <exception cref="InvalidDataException">the message is larger than <see cref="MaxMessageBytes"/> (nothing is written).</exception>
    public static async Task WriteAsync(Stream s, JsonObject message, CancellationToken ct = default)
    {
        var body = Encode(message);
        if (body.Length > MaxMessageBytes) throw new InvalidDataException($"message too large: {body.Length} bytes");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await s.WriteAsync(frame, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadFullyAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>The <c>type</c> of a message, or null.</summary>
    public static string? TypeOf(JsonObject m) => m["type"] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
}
