using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Truestep.Record.Store;

/// <summary>
/// Supplies the per-installation data key (32 bytes, AES-256-GCM) that encrypts the event and element JSON in the
/// store. The key is created once, on the first write, and kept in a file next to the database in a form only the
/// provider can turn back into the key.
/// </summary>
public interface IDataKeyProvider
{
    /// <summary>Stored in the database (<c>meta.key_provider</c>) so a store opened with another provider fails clearly.</summary>
    string Kind { get; }

    /// <summary>Where the (protected) key lives, for messages and for purge.</summary>
    string KeyFile { get; }

    /// <summary>The key, or null if none was created yet. Throws <see cref="StoreKeyException"/> if it exists but cannot be unprotected.</summary>
    byte[]? Load();

    /// <summary>Creates, persists and returns a new random key.</summary>
    byte[] Create();
}

/// <summary>The data key is missing, unreadable or does not belong to this store.</summary>
public sealed class StoreKeyException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

public static class DataKeys
{
    public const int KeySize = 32;

    /// <summary>DPAPI on Windows; the unprotected test key provider elsewhere (development and tests only).</summary>
    public static IDataKeyProvider ForRoot(string root) =>
        OperatingSystem.IsWindows() ? new DpapiKeyProvider(Path.Combine(root, "data.key")) : new InsecureTestKeyProvider(Path.Combine(root, InsecureTestKeyProvider.FileName));

    internal static void WriteNew(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // CreateNew: never overwrite a key that another process created in the meantime (its rows would become unreadable).
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(content);
        fs.Flush(flushToDisk: true);
    }
}

/// <summary>
/// Windows: the key file holds the key encrypted with DPAPI for the current user (<c>CryptProtectData</c>,
/// CurrentUser scope, with a truestep-record-specific entropy). Only the same Windows user on the same machine (or with a
/// roaming profile, the same user's credentials) can unprotect it. Another user, or someone who copied the files to
/// another machine, gets the ciphertext only.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiKeyProvider(string keyFile) : IDataKeyProvider
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("truestep-record data key v1");

    public string Kind => "dpapi-currentuser";
    public string KeyFile { get; } = keyFile;

    public byte[]? Load()
    {
        if (!File.Exists(KeyFile)) return null;
        try { return ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException ex)
        {
            throw new StoreKeyException($"the data key {KeyFile} cannot be unprotected by this Windows user (DPAPI: {ex.Message})", ex);
        }
    }

    public byte[] Create()
    {
        var key = RandomNumberGenerator.GetBytes(DataKeys.KeySize);
        DataKeys.WriteNew(KeyFile, ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser));
        return key;
    }
}

/// <summary>
/// NOT PROTECTED. Keeps the key in plain bytes in <c>data.key.insecure-test</c>, so the store and its tests run on
/// Linux / macOS, where DPAPI does not exist. Encryption with this key protects nothing against anyone who can read the
/// data directory; it exists to exercise the same code paths. The file name and <see cref="Kind"/> say so.
/// </summary>
public sealed class InsecureTestKeyProvider(string keyFile) : IDataKeyProvider
{
    public const string FileName = "data.key.insecure-test";

    public string Kind => "insecure-test";
    public string KeyFile { get; } = keyFile;

    public byte[]? Load()
    {
        if (!File.Exists(KeyFile)) return null;
        var key = File.ReadAllBytes(KeyFile);
        return key.Length == DataKeys.KeySize ? key : throw new StoreKeyException($"the test data key {KeyFile} is not {DataKeys.KeySize} bytes");
    }

    public byte[] Create()
    {
        var key = RandomNumberGenerator.GetBytes(DataKeys.KeySize);
        DataKeys.WriteNew(KeyFile, key);
        return key;
    }
}
