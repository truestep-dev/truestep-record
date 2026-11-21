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
    /// <summary>The tray app's diagnostic log; <see cref="Purge"/> of everything deletes it and its rotations.</summary>
    public string TrayLogFile => Path.Combine(Root, "tray.log");

    /// <summary>The one reader of recordings (store + legacy JSONL).</summary>
    public IRecordingReader Reader { get; } = new RecordingReader(root, keys);

    public static string DefaultRoot() => StoreLayout.DefaultRoot();

    public static string NewRecordingId(DateTimeOffset now) =>
        "rec-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    /// <summary>Recording ids, oldest first (ids sort by start time).</summary>
    public IReadOnlyList<string> List() => Reader.Ids();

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

    /// <summary>True while the pause flag is set and, for a timed pause, its end has not passed.</summary>
    public bool IsPaused() => IsPaused(DateTimeOffset.Now);

    public bool IsPaused(DateTimeOffset now) => ReadPause() is { } p && (p.Until is not { } until || now < until);

    /// <summary>End of a timed pause (<c>wintrail</c> tray "Pause for 15 min"), or null (not paused, or until resumed).</summary>
    public DateTimeOffset? PausedUntil() => ReadPause()?.Until;

    private (bool Paused, DateTimeOffset? Until)? ReadPause()
    {
        try
        {
            if (!File.Exists(ControlFile)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(ControlFile));
            var root = doc.RootElement;
            if (!(root.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True)) return null;
            DateTimeOffset? until = root.TryGetProperty("until", out var u) && u.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
            return (true, until);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Sets the pause flag polled by a running recorder. <paramref name="until"/>: the pause ends by itself
    /// then (the recorder resumes on its next poll; the flag file is left as is).</summary>
    public void SetPaused(bool paused, DateTimeOffset? until = null)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(ControlFile, !paused ? "{\"paused\":false}\n"
            : until is { } u ? $"{{\"paused\":true,\"until\":\"{u.ToString("o", CultureInfo.InvariantCulture)}\"}}\n"
            : "{\"paused\":true}\n");
    }

    /// <summary>Deletes recordings (all, or one id). Purging everything also deletes the database, the data key, the
    /// hash key (old hashes can no longer be linked to new recordings), the pause flag and the tray log (<c>tray.log</c>,
    /// <c>tray.log.1</c>). Throws
    /// <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>, having deleted nothing, while a recorder
    /// holds the database open (Windows). Returns the number of recordings deleted.</summary>
    public int Purge(string? recordingId = null)
    {
        if (recordingId != null) return StoreAdmin.Delete(Root, Keys, recordingId) ? 1 : 0;
        int n = StoreAdmin.DeleteAll(Root, Keys);
        if (File.Exists(KeyFile)) File.Delete(KeyFile);
        if (File.Exists(ControlFile)) File.Delete(ControlFile);
        foreach (var log in Directory.Exists(Root) ? Directory.EnumerateFiles(Root, "tray.log*") : [])
            if (Path.GetFileName(log) is var name && (name == "tray.log" || name.StartsWith("tray.log.", StringComparison.Ordinal))) File.Delete(log);
        return n;
    }
}
