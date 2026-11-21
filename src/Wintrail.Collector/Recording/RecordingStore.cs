using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Wintrail.Store;

namespace Wintrail.Collector.Recording;

/// <summary>
/// The data directory as the CLI and the recorder see it (layout: <see cref="StoreLayout"/>): the store
/// (<c>wintrail.db</c>, read through <see cref="Reader"/>), legacy JSONL recordings, the hash key and the pause flag.
/// </summary>
public sealed class RecordingStore(string root, IDataKeyProvider keys)
{
    public RecordingStore(string root) : this(root, DataKeys.ForRoot(root)) { }

    public string Root { get; } = root;
    public IDataKeyProvider Keys { get; } = keys;
    public string ControlFile => Path.Combine(Root, "control.json");
    public string KeyFile => Path.Combine(Root, "key.bin");
    public string DatabaseFile => StoreLayout.Database(Root);

    /// <summary>The one reader of recordings (store + legacy JSONL).</summary>
    public IRecordingReader Reader { get; } = new RecordingReader(root, keys);

    public static string DefaultRoot() => StoreLayout.DefaultRoot();

    public static string NewRecordingId(DateTimeOffset now) =>
        "rec-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    /// <summary>Recording ids, oldest first (ids sort by start time).</summary>
    public IReadOnlyList<string> List() => Reader.List().Select(r => r.Id).ToList();

    public string? Latest() => Reader.Latest();

    public StoreWriter OpenWriter(string recordingId, StoreWriterOptions options) => StoreWriter.Open(Root, Keys, recordingId, options);

    public byte[] GetOrCreateHashKey()
    {
        if (File.Exists(KeyFile)) return File.ReadAllBytes(KeyFile);
        Directory.CreateDirectory(Root);
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(KeyFile, key);
        return key;
    }

    public bool IsPaused()
    {
        try
        {
            if (!File.Exists(ControlFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(ControlFile));
            return doc.RootElement.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return false; }
    }

    public void SetPaused(bool paused)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(ControlFile, paused ? "{\"paused\":true}\n" : "{\"paused\":false}\n");
    }

    /// <summary>Deletes recordings (all, or one id). Purging everything also deletes the database, the data key, the
    /// hash key (old hashes can no longer be linked to new recordings) and the pause flag. Throws
    /// <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>, having deleted nothing, while a recorder
    /// holds the database open (Windows). Returns the number of recordings deleted.</summary>
    public int Purge(string? recordingId = null)
    {
        if (recordingId != null) return StoreAdmin.Delete(Root, Keys, recordingId) ? 1 : 0;
        int n = StoreAdmin.DeleteAll(Root, Keys);
        if (File.Exists(KeyFile)) File.Delete(KeyFile);
        if (File.Exists(ControlFile)) File.Delete(ControlFile);
        return n;
    }
}
