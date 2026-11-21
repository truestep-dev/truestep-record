using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wintrail.Collector.Recording;

/// <summary>
/// On-disk layout (local only):
/// <code>
/// &lt;root&gt;/                              %LOCALAPPDATA%\wintrail by default, or $WINTRAIL_HOME
///   key.bin                            per-installation hash key (32 random bytes; never leaves the machine)
///   control.json                       {"paused": true|false} — written by `wintrail pause/resume`, polled by the recorder
///   recordings/&lt;recordingId&gt;/
///     events.jsonl                     one event per line (schema/wintrail-event.schema.json)
///     elements.json                    element table (durable descriptors of the element refs in events.jsonl)
///     recording.json                   {"recordingId","startedAt","stoppedAt"}
/// </code>
/// </summary>
public sealed class RecordingStore(string root)
{
    public string Root { get; } = root;
    public string RecordingsDir => Path.Combine(Root, "recordings");
    public string ControlFile => Path.Combine(Root, "control.json");
    public string KeyFile => Path.Combine(Root, "key.bin");

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("WINTRAIL_HOME");
        if (!string.IsNullOrEmpty(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "wintrail");
    }

    public static string NewRecordingId(DateTimeOffset now) =>
        "rec-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    public string RecordingDir(string id) => Path.Combine(RecordingsDir, id);
    public string EventsFile(string id) => Path.Combine(RecordingDir(id), "events.jsonl");
    public string ElementsFile(string id) => Path.Combine(RecordingDir(id), "elements.json");

    /// <summary>Recording ids, oldest first (ids sort by start time).</summary>
    public IReadOnlyList<string> List() =>
        Directory.Exists(RecordingsDir)
            ? Directory.GetDirectories(RecordingsDir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];

    public string? Latest() => List().LastOrDefault();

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

    /// <summary>Deletes recordings (all, or one id). The hash key is deleted too when everything is purged, so old
    /// hashes can no longer be linked to new recordings. Returns the number of recordings deleted.</summary>
    public int Purge(string? recordingId = null)
    {
        if (recordingId != null)
        {
            var dir = RecordingDir(recordingId);
            if (!Directory.Exists(dir)) return 0;
            Directory.Delete(dir, recursive: true);
            return 1;
        }
        var all = List();
        foreach (var id in all) Directory.Delete(RecordingDir(id), recursive: true);
        if (File.Exists(KeyFile)) File.Delete(KeyFile);
        if (File.Exists(ControlFile)) File.Delete(ControlFile);
        return all.Count;
    }
}
