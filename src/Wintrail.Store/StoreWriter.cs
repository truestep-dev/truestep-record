using Microsoft.Data.Sqlite;

namespace Wintrail.Store;

public sealed class StoreWriterOptions
{
    public RetentionPolicy Retention { get; init; } = RetentionPolicy.Default;
    /// <summary>Events buffered before a commit is forced (the pipeline also commits on every idle tick).</summary>
    public int MaxBatch { get; init; } = 512;
    /// <summary>Events kept in memory while the database cannot be written (disk full, locked); beyond, the oldest are dropped and counted.</summary>
    public int MaxBuffered { get; init; } = 100_000;
    /// <summary>Retention runs when the writer opens and then at this interval.</summary>
    public TimeSpan PruneInterval { get; init; } = TimeSpan.FromDays(1);
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;
    public Action<string> Log { get; init; } = static _ => { };
}

/// <summary>
/// The recorder's side of the store. Used from ONE thread — the pipeline's consumer (writer) task, never a hook or UIA
/// thread: <see cref="Add"/> only buffers; <see cref="Commit"/> writes the buffered events in one transaction and runs
/// retention when it is due, so every database write happens on that thread.
/// </summary>
public sealed class StoreWriter : IDisposable
{
    private readonly EventStore _store;
    private readonly StoreWriterOptions _options;
    private readonly List<EventRow> _buffer = [];
    private readonly Dictionary<string, ElementRow> _elements = []; // element entries not yet saved (merged by ref)
    private readonly DateTimeOffset _startedAt;
    private DateTimeOffset _lastPrune;

    public string RecordingId { get; }
    /// <summary>Events committed to the database.</summary>
    public long Written { get; private set; }
    /// <summary>Events lost because they were not valid events or the database stayed unwritable.</summary>
    public long Dropped { get; private set; }

    private StoreWriter(EventStore store, string recordingId, StoreWriterOptions options)
    {
        _store = store;
        _options = options;
        RecordingId = recordingId;
        _startedAt = options.Clock();
        _store.EnsureKey();
        _store.BeginRecording(recordingId, _startedAt);
        Prune();
    }

    /// <summary>Opens (creating if needed) the store under <paramref name="root"/>, registers the recording and applies retention.</summary>
    public static StoreWriter Open(string root, IDataKeyProvider keys, string recordingId, StoreWriterOptions? options = null)
    {
        EventStore? store = null;
        try
        {
            store = EventStore.OpenOrCreate(root, keys);
            var w = new StoreWriter(store, recordingId, options ?? new StoreWriterOptions());
            store = null;
            return w;
        }
        finally
        {
            store?.Dispose();
        }
    }

    /// <summary>Buffers one event JSON line (as it would be written to JSONL).</summary>
    public void Add(string json)
    {
        EventRow row;
        try { row = EventRow.Parse(json); }
        catch (FormatException ex) { Dropped++; _options.Log($"store: event not stored: {ex.Message}"); return; }
        _buffer.Add(row);
        if (_buffer.Count >= _options.MaxBatch) Commit();
    }

    /// <summary>Writes the buffered events (one transaction) and runs retention when due.</summary>
    public void Commit()
    {
        if (_buffer.Count > 0)
        {
            try
            {
                _store.Append(RecordingId, _buffer);
                Written += _buffer.Count;
                _buffer.Clear();
            }
            catch (SqliteException ex)
            {
                _options.Log($"store: write failed, {_buffer.Count} events kept in memory: {ex.Message}");
                if (_buffer.Count > _options.MaxBuffered)
                {
                    int drop = _buffer.Count - _options.MaxBuffered;
                    _buffer.RemoveRange(0, drop);
                    Dropped += drop;
                }
            }
        }
        if (_elements.Count > 0) SaveBufferedElements();
        if (_options.Clock() - _lastPrune >= _options.PruneInterval) Prune();
    }

    /// <summary>Saves element-table entries (merged with the stored ones, see <see cref="EventStore.SaveElements"/>).
    /// While the database cannot be written they are kept, merged by ref, and saved with the next commit.</summary>
    public void SaveElements(IReadOnlyList<ElementRow> rows)
    {
        foreach (var r in rows)
            _elements[r.Ref] = _elements.TryGetValue(r.Ref, out var old)
                ? r with { FirstSeq = Math.Min(old.FirstSeq, r.FirstSeq), LastSeq = Math.Max(old.LastSeq, r.LastSeq) }
                : r;
        SaveBufferedElements();
    }

    private void SaveBufferedElements()
    {
        if (_elements.Count == 0) return;
        try
        {
            _store.SaveElements(RecordingId, [.. _elements.Values], _startedAt);
            _elements.Clear();
        }
        catch (SqliteException ex)
        {
            _options.Log($"store: element table not saved, {_elements.Count} entries kept in memory: {ex.Message}");
            if (_elements.Count > _options.MaxBuffered) _elements.Clear();
        }
    }

    private void Prune()
    {
        var now = _options.Clock();
        _lastPrune = now;
        try
        {
            var r = StoreAdmin.ApplyRetention(_store, _options.Retention, now, RecordingId);
            if (r.EventsDeleted > 0 || r.RecordingsDeleted > 0 || r.LegacyRecordingsDeleted > 0)
                _options.Log($"retention: deleted {r.EventsDeleted} events, {r.RecordingsDeleted + r.LegacyRecordingsDeleted} recordings "
                    + $"(keep {_options.Retention.RetainDays} days, max {_options.Retention.MaxBytes / (1024 * 1024)} MB); store {r.BytesAfter / 1024} KB");
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            _options.Log($"retention failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Commit();
        try { _store.EndRecording(RecordingId, _options.Clock()); }
        catch (SqliteException ex) { _options.Log($"store: {ex.Message}"); }
        _store.Dispose();
    }
}
