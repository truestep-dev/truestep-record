using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Truestep.Record.Store;

public sealed class StoreWriterOptions
{
    public RetentionPolicy Retention { get; init; } = RetentionPolicy.Default;
    /// <summary>Events buffered before a commit is forced (the pipeline also commits on every idle tick).</summary>
    public int MaxBatch { get; init; } = 512;
    /// <summary>Events kept in memory while the database cannot be written (disk full, locked); beyond, the oldest are dropped and counted.</summary>
    public int MaxBuffered { get; init; } = 100_000;
    /// <summary>Retention runs when the writer opens and then at this interval.</summary>
    public TimeSpan PruneInterval { get; init; } = TimeSpan.FromDays(1);
    /// <summary>After a failed write, the next attempt waits this long, doubling with every further failure up to
    /// <see cref="MaxRetryDelay"/> (events keep being buffered meanwhile).</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>While writes keep failing, at most one log line per this interval.</summary>
    public TimeSpan FailureLogInterval { get; init; } = TimeSpan.FromMinutes(5);
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;
    public Action<string> Log { get; init; } = static _ => { };
    /// <summary>Tests: runs before every database write (throw to simulate a failing disk).</summary>
    internal Action? BeforeWrite { get; init; }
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
    private int _failures;               // consecutive failed writes
    private DateTimeOffset _retryAt;     // no write is attempted before this
    private DateTimeOffset? _lastFailureLog;
    private int _unloggedFailures;

    public string RecordingId { get; }
    /// <summary>Events committed to the database.</summary>
    public long Written { get; private set; }
    /// <summary>Events lost because they were not valid events or the database stayed unwritable.</summary>
    public long Dropped { get; private set; }
    /// <summary>True while writes fail (events are kept in memory, up to <see cref="StoreWriterOptions.MaxBuffered"/>).</summary>
    public bool Degraded => _failures > 0;
    /// <summary>The last write error while <see cref="Degraded"/>.</summary>
    public string? LastError { get; private set; }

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

    /// <summary>Buffers one event JSON line (as it would be written to JSONL). <paramref name="hasValues"/>: it holds
    /// data kept only because of the value window (<see cref="EventRow.HasValues"/>).</summary>
    public void Add(string json, bool hasValues = false)
    {
        EventRow row;
        try { row = EventRow.Parse(json) with { HasValues = hasValues }; }
        catch (FormatException ex) { Dropped++; _options.Log($"store: event not stored: {ex.Message}"); return; }
        _buffer.Add(row);
        if (_buffer.Count >= _options.MaxBatch) Commit();
    }

    /// <summary>Writes the buffered events (one transaction) and runs retention when due. After a failure, writes are
    /// retried with exponential back-off; events are kept meanwhile (the oldest dropped beyond the cap).</summary>
    public void Commit()
    {
        if (_buffer.Count > 0 && TryWrite("events", () => _store.Append(RecordingId, _buffer)))
        {
            Written += _buffer.Count;
            _buffer.Clear();
        }
        if (_buffer.Count > _options.MaxBuffered)
        {
            int drop = _buffer.Count - _options.MaxBuffered;
            _buffer.RemoveRange(0, drop);
            Dropped += drop;
        }
        if (_elements.Count > 0) SaveBufferedElements();
        if (_options.Clock() - _lastPrune >= _options.PruneInterval) Prune();
    }

    /// <summary>Saves element-table entries (merged with the stored ones, see <see cref="EventStore.SaveElements"/>).
    /// While the database cannot be written they are kept, merged by ref, and saved with a later commit.</summary>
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
        if (TryWrite("element table", () => _store.SaveElements(RecordingId, [.. _elements.Values], _startedAt))) _elements.Clear();
        else if (_elements.Count > _options.MaxBuffered) _elements.Clear();
    }

    /// <summary>One database write, unless a retry is not due yet. Failures (database, disk, key) are counted, back
    /// off exponentially and are logged at most once per <see cref="StoreWriterOptions.FailureLogInterval"/>.</summary>
    private bool TryWrite(string what, Action write)
    {
        var now = _options.Clock();
        if (_failures > 0 && now < _retryAt) return false;
        try
        {
            _options.BeforeWrite?.Invoke();
            write();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or CryptographicException or StoreKeyException)
        {
            _failures++;
            LastError = $"{what}: {ex.Message}";
            var delay = TimeSpan.FromTicks(Math.Min(_options.MaxRetryDelay.Ticks,
                _options.RetryDelay.Ticks * (1L << Math.Min(_failures - 1, 30))));
            _retryAt = now + delay;
            if (_lastFailureLog is { } last && now - last < _options.FailureLogInterval) { _unloggedFailures++; return false; }
            _options.Log($"store: {what} not written ({_buffer.Count} events, {_elements.Count} element entries kept in memory; "
                + $"retry in {delay.TotalSeconds:0}s{(_unloggedFailures > 0 ? $"; {_unloggedFailures} more failures since the last report" : "")}): {ex.Message}");
            _lastFailureLog = now;
            _unloggedFailures = 0;
            return false;
        }
        if (_failures > 0)
        {
            _options.Log($"store: writing again after {_failures} failed attempts");
            _failures = 0;
            _unloggedFailures = 0;
            _lastFailureLog = null;
            LastError = null;
        }
        return true;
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

    /// <summary>Writes what is buffered (one last attempt, even during a back-off) and closes the store.</summary>
    public void Dispose()
    {
        _retryAt = DateTimeOffset.MinValue;
        Commit();
        if (_buffer.Count > 0) { Dropped += _buffer.Count; _options.Log($"store: {_buffer.Count} events could not be written"); _buffer.Clear(); }
        TryWrite("recording end", () => _store.EndRecording(RecordingId, _options.Clock()));
        _store.Dispose();
    }
}
