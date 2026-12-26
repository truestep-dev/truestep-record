using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Truestep.Record.Store;

/// <summary>What <see cref="EventStore.Prune"/> keeps: events younger than <see cref="RetainDays"/> days, and at most
/// <see cref="MaxBytes"/> of database pages (oldest events go first). 0 = no limit. Value-bearing events recorded while
/// the user's time-boxed value permission was on (between <c>values_on</c> and <c>values_off</c>) are kept only
/// <see cref="ValueRetainDays"/> days (0 = as long as other events).</summary>
public sealed record RetentionPolicy(int RetainDays = 30, long MaxBytes = 1L << 30, int ValueRetainDays = 7)
{
    /// <summary>Applications whose values are kept as text permanently (<c>--allow-values</c>), comma-separated: their
    /// rows are never taken for window data by the legacy marker pass (<see cref="EventStore.Prune"/>). Null = not
    /// known (<c>truestep-record prune</c> without a recorder): the marker pass is skipped.</summary>
    public string? AllowValuesApps { get; init; } = "";

    /// <summary>Rows per transaction when retention updates or deletes rows one by one.</summary>
    public const int Batch = 500;

    /// <summary>Verbs whose events can carry a typed value (before / after).</summary>
    public static IReadOnlyList<string> ValueVerbs { get; } = ["value_change", "text_change", "name_change", "sheet_change"];

    public static RetentionPolicy Default { get; } = new();
}

public sealed record PruneResult(long EventsDeleted, int RecordingsDeleted, int LegacyRecordingsDeleted, long BytesBefore, long BytesAfter);

/// <summary>A recording as listed by the reader. <see cref="Origin"/>: <c>store</c> (database) or <c>jsonl</c> (legacy directory).</summary>
public sealed record RecordingInfo(string Id, string Origin, long Events, long Bytes, DateTimeOffset? First, DateTimeOffset? Last, DateTimeOffset? StoppedAt);

/// <summary>Complete event lines of a recording (JSON, one event each) and how many rows / lines could not be read
/// (decryption failed — tampered, moved, or another key — or unparseable).</summary>
public sealed record RecordingLines(IReadOnlyList<string> Lines, int Unreadable);

/// <summary>
/// The SQLite store (<c>record.db</c>, WAL). One instance = one connection; use it from one thread at a time (the
/// recorder's writer thread, or a reader call). Readers in other processes see committed batches immediately.
/// <code>
/// meta       (key TEXT PK, value TEXT)                       key_provider, key_check (data key verifier)
/// recordings (id TEXT PK, started_at INT, stopped_at INT?, origin TEXT)            times: Unix ms UTC
/// events     (recording_id TEXT → recordings, seq INT, t INT, t_offset INT, verb TEXT, actor TEXT?, app_exe TEXT?,
///             subject_ref TEXT?, caused_by INT?, body BLOB)  PK (recording_id, seq); index on t
/// elements   (recording_id TEXT → recordings, ref TEXT, first_seq INT, last_seq INT, body BLOB)  PK (recording_id, ref)
/// feedback   (id TEXT PK, at INT, body BLOB)   created on first use: what the user changed in a context pack
/// </code>
/// <c>body</c> is the full event JSON line / element entry JSON, AES-GCM encrypted (<see cref="RowCipher"/>). The other
/// columns are in clear text: they hold no screen text (times, verbs, executable names, refs, seq numbers).
/// </summary>
public sealed class EventStore : IDisposable
{
    private const int SchemaVersion = 1;
    private const string KeyCheckText = "truestep-record data key check";
    private const string KeyCheckContext = "meta/key_check";
    private readonly SqliteConnection _db;
    private readonly IDataKeyProvider _keys;
    private RowCipher? _cipher;

    public string Root { get; }

    private EventStore(string root, SqliteConnection db, IDataKeyProvider keys)
    {
        Root = root;
        _db = db;
        _keys = keys;
    }

    /// <summary>Opens the store for writing, creating the database (not yet the key) if needed.</summary>
    public static EventStore OpenOrCreate(string root, IDataKeyProvider keys)
    {
        Directory.CreateDirectory(root);
        return Open(root, keys, create: true)!;
    }

    /// <summary>Opens an existing store; null when there is none yet. Never creates files other than SQLite's WAL side files.</summary>
    public static EventStore? OpenExisting(string root, IDataKeyProvider keys) =>
        File.Exists(StoreLayout.Database(root)) ? Open(root, keys, create: false) : null;

    private static EventStore? Open(string root, IDataKeyProvider keys, bool create)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = StoreLayout.Database(root),
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,        // no handle kept open after Dispose: purge can delete the files
            DefaultTimeout = 30,    // seconds to wait while another process holds the write lock
        }.ToString();
        SqliteConnection? conn = null;
        try
        {
            conn = new SqliteConnection(cs);
            conn.Open();
            Exec(conn, "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL;");
            long version = Scalar(conn, "PRAGMA user_version") ?? 0;
            if (version > SchemaVersion)
                throw new InvalidOperationException($"{StoreLayout.Database(root)} was written by a newer truestep-record (store version {version})");
            if (version == 0)
            {
                if (!create) return null; // being created by another process right now: nothing to read yet
                CreateSchema(conn);
            }
            if (create) EnsureValueColumns(conn);
            var store = new EventStore(root, conn, keys);
            conn = null;
            return store;
        }
        finally
        {
            conn?.Dispose();
        }
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        // auto_vacuum must be chosen before the first table; journal_mode=WAL is persistent.
        Exec(conn, "PRAGMA auto_vacuum = INCREMENTAL;");
        Exec(conn, "PRAGMA journal_mode = WAL;");
        using var tx = conn.BeginTransaction();
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS recordings (
                id TEXT PRIMARY KEY,
                started_at INTEGER NOT NULL,
                stopped_at INTEGER,
                origin TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS events (
                recording_id TEXT NOT NULL REFERENCES recordings(id) ON DELETE CASCADE,
                seq INTEGER NOT NULL,
                t INTEGER NOT NULL,
                t_offset INTEGER NOT NULL,
                verb TEXT NOT NULL,
                actor TEXT,
                app_exe TEXT,
                subject_ref TEXT,
                caused_by INTEGER,
                body BLOB NOT NULL,
                PRIMARY KEY (recording_id, seq)
            );
            CREATE INDEX IF NOT EXISTS events_t ON events(t);
            CREATE TABLE IF NOT EXISTS elements (
                recording_id TEXT NOT NULL REFERENCES recordings(id) ON DELETE CASCADE,
                ref TEXT NOT NULL,
                first_seq INTEGER NOT NULL,
                last_seq INTEGER NOT NULL,
                body BLOB NOT NULL,
                PRIMARY KEY (recording_id, ref)
            );
            """, tx);
        Exec(conn, $"PRAGMA user_version = {SchemaVersion};", tx);
        tx.Commit();
    }

    /// <summary>The <c>has_values</c> flag columns (added in place to stores of older versions; readers ignore them).</summary>
    /// <remarks>The first time, the moment is kept as <c>meta.values_flag_since</c> (Unix ms): rows older than that were
    /// written without the flag, and only those are left to the marker pass (<see cref="PruneValueWindows"/>). Another
    /// process adding the column at the same moment is tolerated. A partial index on the flagged rows serves the
    /// element pass.</remarks>
    private static void EnsureValueColumns(SqliteConnection conn)
    {
        bool HasColumn(string table)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = 'has_values'";
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
        foreach (var table in new[] { "events", "elements" })
        {
            if (HasColumn(table)) continue;
            try { Exec(conn, $"ALTER TABLE {table} ADD COLUMN has_values INTEGER NOT NULL DEFAULT 0"); }
            catch (SqliteException) when (HasColumn(table)) { } // another process added it meanwhile
        }
        Exec(conn, "INSERT INTO meta (key, value) VALUES ('values_flag_since', $t) ON CONFLICT DO NOTHING", null,
            ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        Exec(conn, "CREATE INDEX IF NOT EXISTS events_flagged ON events(recording_id, subject_ref) WHERE has_values = 1");
    }

    /// <summary>Runs <paramref name="work"/> for every item, <see cref="RetentionPolicy.Batch"/> per transaction.</summary>
    private void Batched<T>(IReadOnlyList<T> items, Action<T, SqliteTransaction> work)
    {
        for (int i = 0; i < items.Count; i += RetentionPolicy.Batch)
        {
            using var tx = _db.BeginTransaction();
            foreach (var item in items.Skip(i).Take(RetentionPolicy.Batch)) work(item, tx);
            tx.Commit();
        }
    }

    // ---- writing -------------------------------------------------------------------------------------------------

    /// <summary>Registers a recording (no-op if it exists).</summary>
    public void BeginRecording(string id, DateTimeOffset startedAt, string origin = "recorder")
    {
        using var tx = _db.BeginTransaction();
        EnsureRecording(id, startedAt, origin, tx);
        tx.Commit();
    }

    public void EndRecording(string id, DateTimeOffset stoppedAt) =>
        Exec(_db, "UPDATE recordings SET stopped_at = $at WHERE id = $id", null, ("$at", stoppedAt.ToUnixTimeMilliseconds()), ("$id", id));

    /// <summary>Appends events in one transaction. A seq that is already stored is skipped (imports are idempotent).
    /// Returns the number of rows inserted.</summary>
    public int Append(string recordingId, IReadOnlyList<EventRow> rows, string origin = "recorder")
    {
        if (rows.Count == 0) return 0;
        var cipher = Cipher(create: true);
        using var tx = _db.BeginTransaction();
        EnsureRecording(recordingId, rows[0].T, origin, tx);
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO events (recording_id, seq, t, t_offset, verb, actor, app_exe, subject_ref, caused_by, body, has_values)
            VALUES ($r, $seq, $t, $off, $verb, $actor, $exe, $ref, $cause, $body, $hv)
            ON CONFLICT DO NOTHING
            """;
        var p = new Dictionary<string, SqliteParameter>();
        foreach (var name in new[] { "$r", "$seq", "$t", "$off", "$verb", "$actor", "$exe", "$ref", "$cause", "$body", "$hv" })
            p[name] = cmd.Parameters.Add(new SqliteParameter { ParameterName = name });
        p["$r"].Value = recordingId;
        int inserted = 0;
        foreach (var row in rows)
        {
            p["$seq"].Value = row.Seq;
            p["$t"].Value = row.T.ToUnixTimeMilliseconds();
            p["$off"].Value = (long)row.T.Offset.TotalMinutes;
            p["$verb"].Value = row.Verb;
            p["$actor"].Value = (object?)row.Actor ?? DBNull.Value;
            p["$exe"].Value = (object?)row.AppExe ?? DBNull.Value;
            p["$ref"].Value = (object?)row.SubjectRef ?? DBNull.Value;
            p["$cause"].Value = (object?)row.CausedBy ?? DBNull.Value;
            p["$body"].Value = cipher.Encrypt(row.Json, RowCipher.EventContext(recordingId, row.Seq));
            p["$hv"].Value = row.HasValues ? 1 : 0;
            inserted += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return inserted;
    }

    /// <summary>Inserts or updates element-table entries of a recording in one transaction. An update merges with the
    /// stored entry: the new descriptor, the earlier <c>first_seq</c> and the later <c>last_seq</c> (a recorder saves only
    /// the entries that changed, with the seq range seen since its previous save).</summary>
    public void SaveElements(string recordingId, IReadOnlyList<ElementRow> rows, DateTimeOffset startedAt)
    {
        if (rows.Count == 0) return;
        var cipher = Cipher(create: true);
        using var tx = _db.BeginTransaction();
        EnsureRecording(recordingId, startedAt, "recorder", tx);
        using var cmd = _db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO elements (recording_id, ref, first_seq, last_seq, body, has_values) VALUES ($r, $ref, $first, $last, $body, $hv)
            ON CONFLICT (recording_id, ref) DO UPDATE SET first_seq = min(first_seq, excluded.first_seq), last_seq = max(last_seq, excluded.last_seq), body = excluded.body,
              has_values = max(has_values, excluded.has_values)
            """;
        cmd.Parameters.AddWithValue("$r", recordingId);
        var pRef = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$ref" });
        var pFirst = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$first" });
        var pLast = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$last" });
        var pBody = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$body" });
        var pHv = cmd.Parameters.Add(new SqliteParameter { ParameterName = "$hv" });
        foreach (var row in rows)
        {
            pRef.Value = row.Ref;
            pFirst.Value = row.FirstSeq;
            pLast.Value = row.LastSeq;
            pBody.Value = cipher.Encrypt(row.Json, RowCipher.ElementContext(recordingId, row.Ref));
            pHv.Value = row.HasValues ? 1 : 0;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>Deletes one recording with its events and elements. Returns false if it was not in the store.</summary>
    public bool Delete(string recordingId)
    {
        bool deleted = Exec(_db, "DELETE FROM recordings WHERE id = $id", null, ("$id", recordingId)) > 0;
        if (deleted) Exec(_db, "PRAGMA incremental_vacuum;");
        return deleted;
    }

    /// <summary>
    /// Applies the retention policy: deletes events older than <see cref="RetentionPolicy.RetainDays"/>, then the oldest
    /// events until the used size is under <see cref="RetentionPolicy.MaxBytes"/> (to 90 % of it, so the next prune is
    /// not immediate), then elements whose events are all gone and recordings without events (except
    /// <paramref name="keepRecordingId"/>, the recording being written). Freed pages are returned to the file system.
    /// </summary>
    public PruneResult Prune(RetentionPolicy policy, DateTimeOffset now, string? keepRecordingId = null)
    {
        long before = UsedBytes();
        long cutoff = policy.RetainDays > 0 ? now.AddDays(-policy.RetainDays).ToUnixTimeMilliseconds() : long.MinValue;
        long deleted = policy.RetainDays > 0 ? Exec(_db, "DELETE FROM events WHERE t < $c", null, ("$c", cutoff)) : 0;
        if (policy.ValueRetainDays > 0)
        {
            long valueCutoff = now.AddDays(-policy.ValueRetainDays).ToUnixTimeMilliseconds();
            deleted += PruneFlagged(valueCutoff);       // rows flagged has_values: deleted or redacted in place
            if (policy.AllowValuesApps != null)
                deleted += PruneValueWindows(valueCutoff, policy.AllowValuesApps); // rows written before the flag existed
        }
        for (int i = 0; policy.MaxBytes > 0 && i < 64; i++)
        {
            long used = UsedBytes();
            if (used <= policy.MaxBytes) break;
            long count = Scalar(_db, "SELECT count(*) FROM events") ?? 0;
            if (count == 0) break;
            long n = Math.Max(256, (long)Math.Ceiling(count * (double)(used - (policy.MaxBytes * 9 / 10)) / used));
            deleted += Exec(_db, "DELETE FROM events WHERE rowid IN (SELECT rowid FROM events ORDER BY t LIMIT $n)", null, ("$n", n));
            Exec(_db, "PRAGMA incremental_vacuum;");
        }
        Exec(_db, """
            DELETE FROM elements WHERE last_seq < coalesce(
                (SELECT min(seq) FROM events e WHERE e.recording_id = elements.recording_id), 9223372036854775807)
            """);
        int recordings = Exec(_db, """
            DELETE FROM recordings WHERE id <> $keep
              AND NOT EXISTS (SELECT 1 FROM events e WHERE e.recording_id = recordings.id)
              AND (stopped_at IS NOT NULL OR started_at < $c)
            """, null, ("$keep", keepRecordingId ?? ""), ("$c", cutoff));
        if (policy.RetainDays > 0 && HasTable("feedback")) Exec(_db, "DELETE FROM feedback WHERE at < $c", null, ("$c", cutoff));
        Exec(_db, "PRAGMA incremental_vacuum;");
        return new PruneResult(deleted, recordings, 0, before, UsedBytes());
    }

    /// <summary>
    /// Deletes value-bearing events (<see cref="RetentionPolicy.ValueVerbs"/>) older than <paramref name="cutoff"/> that
    /// lie inside a value window. Windows are paired by their id (the markers' <c>subject_ref</c>, <c>"v-…"</c>): a
    /// <c>values_on</c> opens one, the <c>values_off</c> with the same ref closes it (a marker without a ref closes the
    /// latest open one); an <c>values_on</c> without its <c>values_off</c> (a crash) counts for the longest possible
    /// window, 60 minutes. Uses the clear-text columns only (verb, subject_ref, t): one scan for the markers (daily),
    /// then one delete per window on the t index, no correlated subquery. The markers themselves are kept.
    /// </summary>
    private int PruneValueWindows(long cutoff, string allowValuesApps = "")
    {
        EnsureValueColumns(_db);
        // only rows written before the flag existed: newer rows are flagged and handled by PruneFlagged
        long flagSince = long.TryParse(Meta("values_flag_since"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fs) ? fs : 0;
        if (flagSince <= 0) return 0;
        cutoff = Math.Min(cutoff, flagSince);
        var keepApps = new HashSet<string>(allowValuesApps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        const long MaxWindowMs = 60L * 60 * 1000;
        var spans = new List<(string rec, long from, long to)>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT recording_id, verb, subject_ref, t, seq FROM events WHERE verb IN ('values_on', 'values_off') ORDER BY recording_id, t, seq";
            using var rd = cmd.ExecuteReader();
            string? rec = null;
            var open = new List<(string? id, long t)>();
            void Flush()
            {
                foreach (var o in open) spans.Add((rec!, o.t, o.t + MaxWindowMs));
                open.Clear();
            }
            while (rd.Read())
            {
                var r = rd.GetString(0);
                if (r != rec) { Flush(); rec = r; }
                var id = rd.IsDBNull(2) ? null : rd.GetString(2);
                long t = rd.GetInt64(3);
                if (rd.GetString(1) == "values_on") { open.Add((id, t)); continue; }
                int i = id != null ? open.FindLastIndex(o => o.id == id) : open.Count - 1;
                if (i < 0)
                {
                    // its values_on is gone (pruned by size or age): the off's reason carries the window's start
                    if (OffStart(r, rd.GetInt64(4)) is { } start) spans.Add((r, start, Math.Max(t, start)));
                    continue;
                }
                spans.Add((r, open[i].t, Math.Max(t, open[i].t)));
                open.RemoveAt(i);
            }
            Flush();
        }
        // candidates: value-only verbs inside a window, unflagged, not of an --allow-values application; deleted only
        // when they really hold a value as text (a masked or unread value is not window data)
        var verbs = string.Join(", ", RetentionPolicy.ValueVerbs.Select(v => $"'{v}'"));
        var candidates = new List<(string rec, long seq, byte[] body)>();
        foreach (var (rec, from, to) in spans.Where(x => x.from < cutoff))
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = $"SELECT seq, app_exe, body FROM events WHERE recording_id = $r AND verb IN ({verbs}) AND t >= $a AND t <= $b AND t < $c AND has_values = 0";
            cmd.Parameters.AddWithValue("$r", rec);
            cmd.Parameters.AddWithValue("$a", from);
            cmd.Parameters.AddWithValue("$b", to);
            cmd.Parameters.AddWithValue("$c", cutoff);
            using var rd = cmd.ExecuteReader();
            while (rd.Read())
                if (rd.IsDBNull(1) || !keepApps.Contains(rd.GetString(1))) candidates.Add((rec, rd.GetInt64(0), (byte[])rd.GetValue(2)));
        }
        var doomed = candidates.Where(x => HoldsTextValue(x.rec, x.seq, x.body)).ToList();
        int deleted = 0;
        Batched(doomed, (x, tx) => deleted += Exec(_db, "DELETE FROM events WHERE recording_id = $r AND seq = $s", tx, ("$r", x.rec), ("$s", x.seq)));
        return deleted;
    }

    /// <summary>Whether a stored event has a value as text in before / after (false when it cannot be read).</summary>
    private bool HoldsTextValue(string rec, long seq, byte[] body)
    {
        try
        {
            var o = JsonNode.Parse(Cipher(create: false).Decrypt(body, RowCipher.EventContext(rec, seq)));
            return (string?)o?["before"]?["kind"] == "Text" || (string?)o?["after"]?["kind"] == "Text";
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// Rows flagged <c>has_values</c> older than <paramref name="cutoff"/>: value-only verbs are deleted; any other event
    /// is re-encrypted without its window-only data (<see cref="RedactWindowData"/>) and unflagged. Then element entries
    /// flagged because they were seen in such events, none of which is left flagged, lose their names the same way.
    /// Returns the number of events deleted.
    /// </summary>
    private int PruneFlagged(long cutoff)
    {
        EnsureValueColumns(_db);
        var verbs = string.Join(", ", RetentionPolicy.ValueVerbs.Select(v => $"'{v}'"));
        var doomed = new List<(string rec, long seq)>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = $"SELECT recording_id, seq FROM events WHERE has_values = 1 AND t < $c AND verb IN ({verbs})";
            cmd.Parameters.AddWithValue("$c", cutoff);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) doomed.Add((rd.GetString(0), rd.GetInt64(1)));
        }
        int deleted = 0;
        Batched(doomed, (x, tx) => deleted += Exec(_db, "DELETE FROM events WHERE recording_id = $r AND seq = $s", tx, ("$r", x.rec), ("$s", x.seq)));
        var rows = new List<(string rec, long seq, byte[] body)>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT recording_id, seq, body FROM events WHERE has_values = 1 AND t < $c";
            cmd.Parameters.AddWithValue("$c", cutoff);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) rows.Add((rd.GetString(0), rd.GetInt64(1), (byte[])rd.GetValue(2)));
        }
        var cipher = rows.Count > 0 ? Cipher(create: false) : null;
        Batched(rows, (row, tx) =>
        {
            var (rec, seq, body) = row;
            var ctx = RowCipher.EventContext(rec, seq);
            string json;
            // a flagged row that cannot be decrypted cannot be redacted: it is deleted (it is unreadable anyway)
            try { json = cipher!.Decrypt(body, ctx); }
            catch (CryptographicException) { deleted += Exec(_db, "DELETE FROM events WHERE recording_id = $r AND seq = $s", tx, ("$r", rec), ("$s", seq)); return; }
            Exec(_db, "UPDATE events SET body = $b, has_values = 0 WHERE recording_id = $r AND seq = $s", tx,
                ("$b", cipher!.Encrypt(RedactWindowData(json), ctx)), ("$r", rec), ("$s", seq));
        });
        var elements = new List<(string rec, string id, byte[] body)>();
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT recording_id, ref, body FROM elements el WHERE has_values = 1 AND NOT EXISTS
                  (SELECT 1 FROM events e WHERE e.recording_id = el.recording_id AND e.subject_ref = el.ref AND e.has_values = 1)
                """;
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) elements.Add((rd.GetString(0), rd.GetString(1), (byte[])rd.GetValue(2)));
        }
        Batched(elements, (row, tx) =>
        {
            var (rec, id, body) = row;
            var c = Cipher(create: false);
            var ctx = RowCipher.ElementContext(rec, id);
            string json;
            try { json = c.Decrypt(body, ctx); }
            catch (CryptographicException) { return; }
            Exec(_db, "UPDATE elements SET body = $b, has_values = 0 WHERE recording_id = $r AND ref = $i", tx,
                ("$b", c.Encrypt(RedactElementNames(json), ctx)), ("$r", rec), ("$i", id));
        });
        return deleted;
    }

    /// <summary>An event without what only the value window allowed: values as text become <c>NotRead</c>, dialog
    /// texts are dropped, and for the browser probe the subject's name and path (which may come from page content).</summary>
    internal static string RedactWindowData(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject o) return json;
        foreach (var key in new[] { "before", "after" })
            if (o[key] is JsonObject v && (string?)v["kind"] == "Text") o[key] = "NotRead";
        if (o["payload"] is JsonObject p)
        {
            if (p["text"] is JsonArray) p["text"] = new JsonArray();
            if (p["values"] is JsonArray vals)
                for (int i = 0; i < vals.Count; i++)
                    if (vals[i] is JsonObject x && (string?)x["kind"] == "Text") vals[i] = "NotRead";
        }
        if (o["payload"] is JsonObject ai && ai["promptText"] is JsonObject) ai["promptText"] = "NotRead"; // an AI prompt's text
        bool browser = o["source"] is JsonArray src && src.Any(s => (string?)s == "Browser");
        // a desktop AI app's message names (kept only in the window; docs/lineage.md)
        bool aiApp = o["app"]?["exe"] is JsonValue exe && exe.TryGetValue<string>(out var e) && AiChatApps.Contains(e);
        if ((browser || aiApp) && o["subject"] is JsonObject subj) { subj.Remove("name"); subj.Remove("path"); }
        if (browser && o["app"] is JsonObject bapp) bapp.Remove("title"); // a page title kept in the window (AI chats: the conversation)
        return o.ToJsonString(JsonOptions);
    }

    /// <summary>The desktop AI chat apps of shared/tool-catalog.json (role ai_chat; a test keeps both in step).</summary>
    public static readonly IReadOnlySet<string> AiChatApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ChatGPT.exe", "Claude.exe", "Copilot.exe", "M365Copilot.exe",
    };

    /// <summary>An element entry without names: the descriptor's name and the names in its path.</summary>
    internal static string RedactElementNames(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject o || o["descriptor"] is not JsonObject d) return json;
        d.Remove("name");
        if (d["path"] is JsonArray steps)
            foreach (var s in steps.OfType<JsonObject>()) s.Remove("name");
        if (d["topLevel"] is JsonObject top) top.Remove("title"); // a title first seen in the window (an AI chat's conversation)
        return o.ToJsonString(JsonOptions);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The window start a <c>values_off</c> marker carries in its (encrypted) payload (<c>since</c>), in Unix
    /// ms; null when unreadable.</summary>
    private long? OffStart(string recordingId, long seq)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT body FROM events WHERE recording_id = $r AND seq = $s";
        cmd.Parameters.AddWithValue("$r", recordingId);
        cmd.Parameters.AddWithValue("$s", seq);
        if (cmd.ExecuteScalar() is not byte[] body) return null;
        try
        {
            var json = Cipher(create: false).Decrypt(body, RowCipher.EventContext(recordingId, seq));
            var since = (string?)JsonNode.Parse(json)?["payload"]?["since"];
            return DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ? start.ToUnixTimeMilliseconds() : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Bytes of database pages in use (the file may be larger until freed pages are returned).</summary>
    public long UsedBytes() =>
        ((Scalar(_db, "PRAGMA page_count") ?? 0) - (Scalar(_db, "PRAGMA freelist_count") ?? 0)) * (Scalar(_db, "PRAGMA page_size") ?? 0);

    // ---- reading -------------------------------------------------------------------------------------------------

    public IReadOnlyList<RecordingInfo> Recordings()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT r.id, r.stopped_at,
              (SELECT count(*) FROM events e WHERE e.recording_id = r.id),
              (SELECT coalesce(sum(length(body)), 0) FROM events e WHERE e.recording_id = r.id),
              (SELECT t FROM events e WHERE e.recording_id = r.id ORDER BY seq LIMIT 1),
              (SELECT t_offset FROM events e WHERE e.recording_id = r.id ORDER BY seq LIMIT 1),
              (SELECT t FROM events e WHERE e.recording_id = r.id ORDER BY seq DESC LIMIT 1),
              (SELECT t_offset FROM events e WHERE e.recording_id = r.id ORDER BY seq DESC LIMIT 1)
            FROM recordings r ORDER BY r.id
            """;
        using var rd = cmd.ExecuteReader();
        var list = new List<RecordingInfo>();
        while (rd.Read())
        {
            DateTimeOffset? At(int t, int off) => rd.IsDBNull(t) ? null
                : DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(t)).ToOffset(TimeSpan.FromMinutes(rd.GetInt64(off)));
            DateTimeOffset? stopped = rd.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(rd.GetInt64(1));
            list.Add(new RecordingInfo(rd.GetString(0), "store", rd.GetInt64(2), rd.GetInt64(3), At(4, 5), At(6, 7), stopped));
        }
        return list;
    }

    /// <summary>Events (all recordings) at or after <paramref name="since"/> (uses the index on <c>t</c>; nothing is decrypted).</summary>
    public long CountEventsSince(DateTimeOffset since) =>
        Scalar(_db, "SELECT count(*) FROM events WHERE t >= $t", ("$t", since.ToUnixTimeMilliseconds())) ?? 0;

    public IReadOnlyList<string> RecordingIds()
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id FROM recordings ORDER BY id";
        using var rd = cmd.ExecuteReader();
        var ids = new List<string>();
        while (rd.Read()) ids.Add(rd.GetString(0));
        return ids;
    }

    public bool Contains(string recordingId) =>
        Scalar(_db, "SELECT count(*) FROM recordings WHERE id = $id", ("$id", recordingId)) > 0;

    public long LastSeq(string recordingId) =>
        Scalar(_db, "SELECT max(seq) FROM events WHERE recording_id = $id", ("$id", recordingId)) ?? 0;

    /// <summary>Event JSON lines with <c>seq &gt; afterSeq</c>, in seq order. Rows that fail to decrypt are counted, not returned.</summary>
    public RecordingLines ReadEvents(string recordingId, long afterSeq = 0)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT seq, body FROM events WHERE recording_id = $id AND seq > $after ORDER BY seq";
        cmd.Parameters.AddWithValue("$id", recordingId);
        cmd.Parameters.AddWithValue("$after", afterSeq);
        using var rd = cmd.ExecuteReader();
        var lines = new List<string>();
        int bad = 0;
        while (rd.Read())
        {
            var cipher = Cipher(create: false);
            try { lines.Add(cipher.Decrypt((byte[])rd.GetValue(1), RowCipher.EventContext(recordingId, rd.GetInt64(0)))); }
            catch (CryptographicException) { bad++; }
        }
        return new RecordingLines(lines, bad);
    }

    /// <summary>Element entry JSON (schema <c>ElementEntry</c>), in the order they were first saved (an update keeps the
    /// place). <c>firstSeq</c> / <c>lastSeq</c> are the merged columns (the body has the range of its last save).</summary>
    public RecordingLines ReadElements(string recordingId)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT ref, body, first_seq, last_seq FROM elements WHERE recording_id = $id ORDER BY rowid";
        cmd.Parameters.AddWithValue("$id", recordingId);
        using var rd = cmd.ExecuteReader();
        var entries = new List<string>();
        int bad = 0;
        while (rd.Read())
        {
            var cipher = Cipher(create: false);
            string json;
            try { json = cipher.Decrypt((byte[])rd.GetValue(1), RowCipher.ElementContext(recordingId, rd.GetString(0))); }
            catch (CryptographicException) { bad++; continue; }
            entries.Add(WithSeqRange(json, rd.GetInt64(2), rd.GetInt64(3)));
        }
        return new RecordingLines(entries, bad);
    }

    private static string WithSeqRange(string entryJson, long first, long last)
    {
        try
        {
            if (JsonNode.Parse(entryJson) is not JsonObject o) return entryJson;
            if (o["firstSeq"]?.GetValue<long>() == first && o["lastSeq"]?.GetValue<long>() == last) return entryJson;
            o["firstSeq"] = first;
            o["lastSeq"] = last;
            return o.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return entryJson; }
    }

    // ---- context-pack feedback -----------------------------------------------------------------------------------

    /// <summary>Appends one feedback entry (JSON, encrypted like events; see docs/context.md). The table is created on
    /// first use, so stores of older versions are not changed until then (and older readers ignore it).</summary>
    public string AddFeedback(string json, DateTimeOffset at)
    {
        var cipher = Cipher(create: true);
        Exec(_db, "CREATE TABLE IF NOT EXISTS feedback (id TEXT PRIMARY KEY, at INTEGER NOT NULL, body BLOB NOT NULL) WITHOUT ROWID;");
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO feedback (id, at, body) VALUES ($id, $at, $body)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$body", cipher.Encrypt(json, RowCipher.FeedbackContext(id)));
        cmd.ExecuteNonQuery();
        return id;
    }

    /// <summary>Feedback entries (JSON), oldest first. Rows that fail to decrypt are counted.</summary>
    public RecordingLines ReadFeedback()
    {
        if (!HasTable("feedback")) return new RecordingLines([], 0);
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT id, body FROM feedback ORDER BY at, id";
        using var rd = cmd.ExecuteReader();
        var lines = new List<string>();
        int bad = 0;
        while (rd.Read())
        {
            var cipher = Cipher(create: false);
            try { lines.Add(cipher.Decrypt((byte[])rd.GetValue(1), RowCipher.FeedbackContext(rd.GetString(0)))); }
            catch (CryptographicException) { bad++; }
        }
        return new RecordingLines(lines, bad);
    }

    private bool HasTable(string name) =>
        Scalar(_db, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $n", ("$n", name)) > 0;

    // ---- key -----------------------------------------------------------------------------------------------------

    /// <summary>The cipher for this store's data key. The first write creates the key and stores a verifier
    /// (<c>meta.key_check</c>); later opens check the key against it, so a wrong or missing key fails loudly instead of
    /// producing unreadable rows.</summary>
    /// <summary>Loads (or, on a new store, creates) the data key and verifies it, so a writer fails at start rather than at its first commit.</summary>
    public void EnsureKey() => Cipher(create: true);

    private RowCipher Cipher(bool create)
    {
        if (_cipher != null) return _cipher;
        var check = Meta("key_check");
        var key = _keys.Load();
        if (check == null)
        {
            if (!create) throw new StoreKeyException($"{StoreLayout.Database(Root)} has encrypted rows but no key verifier");
            key ??= CreateKey();
            using (var fresh = new RowCipher(key))
            {
                Exec(_db, "INSERT INTO meta (key, value) VALUES ('key_provider', $p) ON CONFLICT DO NOTHING", null, ("$p", _keys.Kind));
                Exec(_db, "INSERT INTO meta (key, value) VALUES ('key_check', $c) ON CONFLICT DO NOTHING", null,
                    ("$c", Convert.ToBase64String(fresh.Encrypt(KeyCheckText, KeyCheckContext))));
            }
            check = Meta("key_check")!; // another writer may have won the race: verify against what is stored
        }
        if (key == null)
        {
            var provider = Meta("key_provider");
            throw new StoreKeyException(
                $"the data key ({_keys.KeyFile}) is missing, so the stored events cannot be decrypted"
                + (provider != null && provider != _keys.Kind ? $" (the store was encrypted with a '{provider}' key; this platform uses '{_keys.Kind}')" : "")
                + ". `truestep-record purge --yes` deletes everything and starts over.");
        }
        RowCipher? cipher = new RowCipher(key);
        try
        {
            string text;
            try { text = cipher.Decrypt(Convert.FromBase64String(check), KeyCheckContext); }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                throw new StoreKeyException($"the data key ({_keys.KeyFile}) does not belong to this store (another user's or another installation's key?)", ex);
            }
            if (text != KeyCheckText) throw new StoreKeyException("unexpected data key verifier");
            _cipher = cipher;
            cipher = null;
            return _cipher;
        }
        finally
        {
            cipher?.Dispose();
        }
    }

    private byte[] CreateKey()
    {
        try { return _keys.Create(); }
        catch (IOException) when (File.Exists(_keys.KeyFile))
        {
            return _keys.Load() ?? throw new StoreKeyException($"could not create the data key {_keys.KeyFile}");
        }
    }

    private string? Meta(string key)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public string? KeyProviderKind => Meta("key_provider");

    // ---- helpers -------------------------------------------------------------------------------------------------

    private void EnsureRecording(string id, DateTimeOffset startedAt, string origin, SqliteTransaction tx) =>
        Exec(_db, "INSERT INTO recordings (id, started_at, origin) VALUES ($id, $at, $o) ON CONFLICT DO NOTHING", tx,
            ("$id", id), ("$at", startedAt.ToUnixTimeMilliseconds()), ("$o", origin));

    private static int Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null, params (string name, object value)[] ps)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }

    private static long? Scalar(SqliteConnection db, string sql, params (string name, object value)[] ps)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value);
        var v = cmd.ExecuteScalar();
        return v is null or DBNull ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    }

    /// <summary>Deletes the database files. Throws <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/>
    /// before deleting anything if the database is open elsewhere on Windows (a running recorder).</summary>
    public static void DeleteFiles(string root)
    {
        foreach (var f in StoreLayout.DatabaseFiles(root))
            if (File.Exists(f)) File.Delete(f);
    }

    public void Dispose()
    {
        _cipher?.Dispose();
        _db.Dispose();
    }
}
