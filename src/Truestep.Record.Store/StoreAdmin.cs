using Truestep.Record.Schema;

namespace Truestep.Record.Store;

/// <summary>Retention, deletion and import of legacy recordings (store plus legacy directories).</summary>
public static class StoreAdmin
{
    /// <summary>Retention over the store and the legacy directories (by file age; the size cap applies to the store).</summary>
    public static PruneResult ApplyRetention(EventStore store, RetentionPolicy policy, DateTimeOffset now, string? keepRecordingId = null)
    {
        var r = store.Prune(policy, now, keepRecordingId);
        int legacy = policy.RetainDays > 0 ? LegacyRecordings.Prune(store.Root, now.AddDays(-policy.RetainDays)) : 0;
        return r with { LegacyRecordingsDeleted = legacy };
    }

    /// <summary>Retention without a running recorder (<c>truestep-record prune</c>).</summary>
    public static PruneResult Prune(string root, IDataKeyProvider keys, RetentionPolicy policy, DateTimeOffset now)
    {
        using var store = EventStore.OpenExisting(root, keys);
        if (store != null) return ApplyRetention(store, policy, now);
        int legacy = policy.RetainDays > 0 ? LegacyRecordings.Prune(root, now.AddDays(-policy.RetainDays)) : 0;
        return new PruneResult(0, 0, legacy, 0, 0);
    }

    /// <summary>Deletes one recording (store and legacy directory). Returns false if it did not exist.</summary>
    public static bool Delete(string root, IDataKeyProvider keys, string recordingId)
    {
        bool deleted;
        using (var store = EventStore.OpenExisting(root, keys))
            deleted = store?.Delete(recordingId) ?? false;
        return LegacyRecordings.Delete(root, recordingId) | deleted;
    }

    /// <summary>
    /// Deletes every recording, the database and the data key (both providers' files). The database goes first: if a
    /// running recorder holds it open (Windows refuses the delete), nothing is deleted and an
    /// <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/> is thrown. Returns the number of recordings.
    /// </summary>
    public static int DeleteAll(string root, IDataKeyProvider keys)
    {
        int n = new RecordingReader(root, keys).List().Count;
        EventStore.DeleteFiles(root);
        foreach (var f in new[] { keys.KeyFile, Path.Combine(root, "data.key"), Path.Combine(root, InsecureTestKeyProvider.FileName) })
            if (File.Exists(f)) File.Delete(f);
        foreach (var id in LegacyRecordings.List(root)) LegacyRecordings.Delete(root, id);
        return n;
    }

    public sealed record Imported(string Id, int Events, int Skipped, bool DirectoryDeleted);

    /// <summary>
    /// Imports the legacy JSONL recordings into the store (idempotent: seqs already stored are skipped). The directory
    /// is deleted afterwards unless <paramref name="keepFiles"/> or some line could not be imported.
    /// </summary>
    public static IReadOnlyList<Imported> Migrate(string root, IDataKeyProvider keys, bool keepFiles, Action<string>? log = null)
    {
        var result = new List<Imported>();
        var ids = LegacyRecordings.List(root);
        if (ids.Count == 0) return result;
        using var store = EventStore.OpenOrCreate(root, keys);
        foreach (var id in ids)
        {
            var rows = new List<EventRow>();
            int skipped = 0;
            foreach (var line in LegacyRecordings.ReadLines(StoreLayout.LegacyEventsFile(root, id)))
            {
                try { rows.Add(EventRow.Parse(line)); }
                catch (FormatException ex) { skipped++; log?.Invoke($"{id}: line skipped: {ex.Message}"); }
            }
            if (rows.Count > 0) store.BeginRecording(id, rows[0].T, "import");
            int imported = 0;
            foreach (var chunk in rows.Chunk(1000)) imported += store.Append(id, chunk, "import");

            var elementsFile = StoreLayout.LegacyElementsFile(root, id);
            if (File.Exists(elementsFile))
            {
                try
                {
                    var table = Json.deserialize<ElementTable>(File.ReadAllText(elementsFile));
                    var elementRows = table.elements.Select(e => new ElementRow(e.@ref, e.firstSeq, e.lastSeq, Json.serialize(e))).ToList();
                    store.SaveElements(id, elementRows, rows.Count > 0 ? rows[0].T : DateTimeOffset.Now);
                }
                catch (System.Text.Json.JsonException ex) { skipped++; log?.Invoke($"{id}: elements.json not imported: {ex.Message}"); }
            }
            if (rows.Count > 0) store.EndRecording(id, rows[^1].T);

            bool delete = !keepFiles && skipped == 0 && rows.Count > 0;
            if (delete) LegacyRecordings.Delete(root, id);
            result.Add(new Imported(id, imported, skipped, delete));
        }
        return result;
    }
}
