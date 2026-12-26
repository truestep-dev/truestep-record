using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Store;

namespace Truestep.Record.Collector.Recording;

/// <summary>
/// The data directory as the CLI and the recorder see it (layout: <see cref="StoreLayout"/>): the store
/// (<c>record.db</c>, read through <see cref="Reader"/>), legacy JSONL recordings, the hash key and the pause flag.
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

    /// <summary>The user's time-boxed permission to record typed values (<c>values.json</c>).</summary>
    public ValuePermission Values { get; } = new(root);

    /// <summary>Whether a capture of the window in front may include typed values now: the value window is open in
    /// this process (granted here, or adopted by the recorder running here), or <c>values.json</c> holds an open window
    /// and a recorder is running (a window left by a crashed recorder is not honoured).</summary>
    public bool ValuesOnForCapture(DateTimeOffset now) =>
        Values.Current(now) != null
        || (Values.Read(now) is { } w && !Values.EndedHere(w.Id) && RecorderLock.IsHeld(Root));

    /// <summary>The one reader of recordings (store + legacy JSONL).</summary>
    public IRecordingReader Reader { get; } = new RecordingReader(root, keys);

    public static string DefaultRoot() => StoreLayout.DefaultRoot();

    public static string NewRecordingId(DateTimeOffset now) =>
        "rec-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(2));

    /// <summary>Recording ids, oldest first (ids sort by start time).</summary>
    public IReadOnlyList<string> List() => Reader.Ids();

    public string? Latest() => Reader.Latest();

    public StoreWriter OpenWriter(string recordingId, StoreWriterOptions options) => StoreWriter.Open(Root, Keys, recordingId, options);

    /// <summary>The key for context-pack item ids (derived from <c>key.bin</c>), or null when there is no hash key yet.</summary>
    public byte[]? ContextIdKey()
    {
        // the same derivation as Truestep.Record.Render.Context.ContextPack.IdKey (tested)
        try { return File.Exists(KeyFile) ? HMACSHA256.HashData(File.ReadAllBytes(KeyFile), "truestep-record context item ids"u8) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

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

    /// <summary>When the pause flag was last written (the start of the current pause), or null when not paused or not
    /// known (no file, unreadable, or a write time in the future). Callers treat null as "since an unknown time".</summary>
    public DateTimeOffset? PausedSince() => PausedSince(DateTimeOffset.Now);

    public DateTimeOffset? PausedSince(DateTimeOffset now)
    {
        if (!IsPaused(now)) return null;
        try
        {
            if (!File.Exists(ControlFile)) return null;
            var written = new DateTimeOffset(File.GetLastWriteTimeUtc(ControlFile), TimeSpan.Zero);
            return written <= now ? written.ToOffset(now.Offset) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>End of a timed pause (<c>truestep-record</c> tray "Pause for 15 min"), or null (not paused, or until resumed).</summary>
    public DateTimeOffset? PausedUntil() => ReadPause()?.Until;

    /// <summary>Where read failures of the pause flag are reported (once per run of failures).</summary>
    public Action<string>? Log { get; set; }

    private readonly Lock _pauseLock = new();
    private (bool Paused, DateTimeOffset? Until)? _lastPause; // last state read or written by this instance
    private bool _pauseKnown, _pauseReadFailing;

    /// <summary>The pause flag. Fails closed: when <c>control.json</c> exists but cannot be read or parsed (being
    /// replaced, locked, damaged), the last state this instance saw is kept, and with none, the recording counts as
    /// paused (until resumed) — an unreadable flag never resumes recording.</summary>
    private (bool Paused, DateTimeOffset? Until)? ReadPause()
    {
        (bool, DateTimeOffset?)? state;
        try
        {
            if (!File.Exists(ControlFile)) state = null;
            else
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ControlFile));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new JsonException("control.json is not a JSON object");
                state = !(root.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True) ? null
                    : (true, root.TryGetProperty("until", out var u) && u.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            lock (_pauseLock)
            {
                var kept = _pauseKnown ? _lastPause : (true, null);
                if (!_pauseReadFailing)
                {
                    _pauseReadFailing = true;
                    Log?.Invoke($"pause flag {ControlFile} unreadable ({ex.Message}); staying {(kept != null ? "paused" : "not paused")}");
                }
                return kept;
            }
        }
        lock (_pauseLock)
        {
            if (_pauseReadFailing) Log?.Invoke($"pause flag {ControlFile} readable again");
            _pauseReadFailing = false;
            _pauseKnown = true;
            _lastPause = state;
        }
        return state;
    }

    /// <summary>Sets the pause flag polled by a running recorder. <paramref name="until"/>: the pause ends by itself
    /// then (the recorder resumes on its next poll; the flag file is left as is). Atomic: the file is written next to
    /// <c>control.json</c> and moved over it, so a reader sees the old or the new flag, never a partial one.</summary>
    public void SetPaused(bool paused, DateTimeOffset? until = null)
    {
        if (paused) Values.Stop(); // a pause ends the value permission (it is never resumed by itself)
        Directory.CreateDirectory(Root);
        var text = !paused ? "{\"paused\":false}\n"
            : until is { } u ? $"{{\"paused\":true,\"until\":\"{u.ToString("o", CultureInfo.InvariantCulture)}\"}}\n"
            : "{\"paused\":true}\n";
        var tmp = ControlFile + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, ControlFile, overwrite: true);
            tmp = null;
        }
        finally
        {
            if (tmp != null) try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        lock (_pauseLock)
        {
            _pauseKnown = true;
            _lastPause = paused ? (true, until) : null;
        }
    }

    /// <summary>Deletes recordings (all, or one id). Purging everything also deletes the database, the data key, the
    /// hash key (old hashes can no longer be linked to new recordings), the pause flag and the tray log (<c>tray.log</c>,
    /// <c>tray.log.1</c>) — except a pause in effect, which is kept (deleting data never resumes recording). Throws
    /// <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>, having deleted nothing, while a recorder
    /// holds the database open (Windows). Returns the number of recordings deleted.</summary>
    public int Purge(string? recordingId = null)
    {
        if (recordingId != null) return StoreAdmin.Delete(Root, Keys, recordingId) ? 1 : 0;
        int n = StoreAdmin.DeleteAll(Root, Keys);
        if (File.Exists(KeyFile)) File.Delete(KeyFile);
        RecorderPolicy.Delete(Root);
        Values.Stop();
        if (IsPaused()) SetPaused(true, PausedUntil()); // rewritten: a damaged flag that reads as paused becomes a valid one
        else if (File.Exists(ControlFile)) File.Delete(ControlFile);
        foreach (var log in Directory.Exists(Root) ? Directory.EnumerateFiles(Root, "tray.log*") : [])
            if (Path.GetFileName(log) is var name && (name == "tray.log" || name.StartsWith("tray.log.", StringComparison.Ordinal))) File.Delete(log);
        return n;
    }
}
