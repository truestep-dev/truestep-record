using Microsoft.FSharp.Collections;
using Truestep.Record.Schema;

namespace Truestep.Record.Store;

/// <summary>
/// The one way to read recordings: the CLI (status, view, export) and truestep-record-mcp go through it. It reads the store
/// and the legacy JSONL directories; a recording in both (imported, directory kept) is read from the store.
/// </summary>
public interface IRecordingReader
{
    string Root { get; }

    /// <summary>All recordings with their counts and time span, oldest first (ids sort by start time). Counts every
    /// event: for a quick "which recordings" use <see cref="Ids"/>.</summary>
    IReadOnlyList<RecordingInfo> List();

    /// <summary>Recording ids, oldest first (cheap: no event is read).</summary>
    IReadOnlyList<string> Ids();

    bool Exists(string id);

    /// <summary>Event JSON lines with <c>seq &gt; afterSeq</c>, in order. Unknown id = no lines.</summary>
    RecordingLines ReadEvents(string id, long afterSeq = 0);

    /// <summary>Highest seq of a recording (0 = none).</summary>
    long LastSeq(string id);

    /// <summary>The element table as <c>elements.json</c> text (schema <c>ElementTable</c>), or null if there is none.</summary>
    string? ReadElementsJson(string id);
}

public static class RecordingReaderExtensions
{
    /// <summary>The newest recording id, or null.</summary>
    public static string? Latest(this IRecordingReader reader) => reader.Ids().LastOrDefault();
}

/// <summary>Opens the store per call (no connection or key is held between calls, so a reader never blocks purge).</summary>
public sealed class RecordingReader(string root, IDataKeyProvider keys) : IRecordingReader
{
    public RecordingReader(string root) : this(root, DataKeys.ForRoot(root)) { }

    public string Root { get; } = root;

    private T WithStore<T>(Func<EventStore, T> f, Func<T> none)
    {
        using var store = EventStore.OpenExisting(Root, keys);
        return store == null ? none() : f(store);
    }

    public IReadOnlyList<RecordingInfo> List()
    {
        var stored = WithStore(s => s.Recordings(), () => []);
        var ids = stored.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return stored
            .Concat(LegacyRecordings.List(Root).Where(id => !ids.Contains(id)).Select(id => LegacyRecordings.Info(Root, id)))
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<string> Ids() =>
        WithStore(s => s.RecordingIds(), () => [])
            .Union(LegacyRecordings.List(Root), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    public bool Exists(string id) => WithStore(s => s.Contains(id), () => false) || LegacyRecordings.Exists(Root, id);

    public RecordingLines ReadEvents(string id, long afterSeq = 0) =>
        WithStore<RecordingLines?>(s => s.Contains(id) ? s.ReadEvents(id, afterSeq) : null, () => null)
        ?? (LegacyRecordings.Exists(Root, id) ? LegacyRecordings.ReadEvents(Root, id, afterSeq) : new RecordingLines([], 0));

    public long LastSeq(string id) =>
        WithStore<long?>(s => s.Contains(id) ? s.LastSeq(id) : null, () => null)
        ?? ReadEvents(id).Lines.Select(EventRow.TrySeq).Max() ?? 0;

    public string? ReadElementsJson(string id)
    {
        var stored = WithStore<RecordingLines?>(s => s.Contains(id) ? s.ReadElements(id) : null, () => null);
        if (stored != null)
        {
            if (stored.Lines.Count == 0) return null;
            var entries = stored.Lines.Select(Json.deserialize<ElementEntry>);
            return Json.serializeIndented(new ElementTable(SchemaVersion.Current, id, ListModule.OfSeq(entries)));
        }
        var file = StoreLayout.LegacyElementsFile(Root, id);
        return LegacyRecordings.Exists(Root, id) && File.Exists(file) ? File.ReadAllText(file) : null;
    }
}
