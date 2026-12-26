namespace Truestep.Record.Store;

/// <summary>
/// Files under the data directory (local only):
/// <code>
/// &lt;root&gt;/                              %LOCALAPPDATA%\truestep-record by default, or $TRUESTEP_RECORD_HOME
///   record.db (+ -wal, -shm)         the store: recordings, events, elements (SQLite, WAL; event and element JSON encrypted)
///   data.key                           the store's data key, protected with DPAPI (CurrentUser) — Windows
///   data.key.insecure-test             the same key UNPROTECTED — non-Windows test key provider only
///   key.bin                            per-installation hash key for value hashes (32 random bytes)
///   control.json                       {"paused": true|false, "until": "&lt;ISO time&gt;" (optional: a timed pause)}
///   recorder.lock                      held open by the running recorder (one per data directory)
///   recorder.lock.held                 also held by the running recorder; what `IsHeld` probes (never the lock itself)
///   recordings/&lt;recordingId&gt;/           legacy recordings (before the store), still read; `truestep-record migrate` imports them
///     events.jsonl, elements.json
/// </code>
/// </summary>
public static class StoreLayout
{
    public const string DatabaseFileName = "record.db";

    public static string DefaultRoot()
    {
        var env = Environment.GetEnvironmentVariable("TRUESTEP_RECORD_HOME");
        if (!string.IsNullOrEmpty(env)) return env;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "truestep-record");
    }

    public static string Database(string root) => Path.Combine(root, DatabaseFileName);

    /// <summary>The database and its WAL / shared-memory side files.</summary>
    public static IEnumerable<string> DatabaseFiles(string root)
    {
        var db = Database(root);
        return [db, db + "-wal", db + "-shm"];
    }

    public static string RecordingsDir(string root) => Path.Combine(root, "recordings");
    public static string LegacyRecordingDir(string root, string id) => Path.Combine(RecordingsDir(root), id);
    public static string LegacyEventsFile(string root, string id) => Path.Combine(LegacyRecordingDir(root, id), "events.jsonl");
    public static string LegacyElementsFile(string root, string id) => Path.Combine(LegacyRecordingDir(root, id), "elements.json");
}
