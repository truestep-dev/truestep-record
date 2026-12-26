using System.Security.Cryptography;
using System.Text;

namespace Truestep.Record.Store;

/// <summary>
/// AES-256-GCM per row. Blob layout: <c>[version=1][nonce: 12][tag: 16][ciphertext]</c>. The nonce is random per row
/// (safe far beyond the store's size: the 2^32-messages-per-key bound is billions of events). The associated data
/// binds a row to its place (e.g. <c>"event/rec-…/42"</c>), so a row copied or moved to another position fails to
/// decrypt just like a modified one. Not thread-safe: one instance per connection / thread.
/// </summary>
public sealed class RowCipher : IDisposable
{
    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 1 + NonceSize + TagSize;
    private readonly AesGcm _aes;

    public RowCipher(byte[] key)
    {
        if (key.Length != DataKeys.KeySize) throw new ArgumentException($"data key must be {DataKeys.KeySize} bytes", nameof(key));
        _aes = new AesGcm(key, TagSize);
    }

    public static string EventContext(string recordingId, long seq) => $"event/{recordingId}/{seq}";
    public static string ElementContext(string recordingId, string localRef) => $"element/{recordingId}/{localRef}";
    public static string FeedbackContext(string id) => $"feedback/{id}";

    public byte[] Encrypt(string plaintext, string context)
    {
        var pt = Encoding.UTF8.GetBytes(plaintext);
        var blob = new byte[HeaderSize + pt.Length];
        blob[0] = Version;
        var nonce = blob.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, pt, blob.AsSpan(HeaderSize), blob.AsSpan(1 + NonceSize, TagSize), Encoding.UTF8.GetBytes(context));
        return blob;
    }

    /// <summary>Throws <see cref="CryptographicException"/> (<see cref="AuthenticationTagMismatchException"/>) when the
    /// blob was modified, belongs to another place, or was encrypted with another key.</summary>
    public string Decrypt(byte[] blob, string context)
    {
        if (blob.Length < HeaderSize || blob[0] != Version) throw new CryptographicException("unknown row format");
        var pt = new byte[blob.Length - HeaderSize];
        _aes.Decrypt(blob.AsSpan(1, NonceSize), blob.AsSpan(HeaderSize), blob.AsSpan(1 + NonceSize, TagSize), pt, Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(pt);
    }

    public void Dispose() => _aes.Dispose();
}
