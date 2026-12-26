namespace Truestep.Record.Store;

/// <summary>Cheap numbers for a status display: events since a point in time and bytes on disk.</summary>
public sealed record StoreStats(long EventsSince, long Bytes)
{
    /// <summary>Reads the stats without decrypting anything (no data key needed); zeros when there is no store yet.</summary>
    public static StoreStats Read(string root, IDataKeyProvider keys, DateTimeOffset since)
    {
        long bytes = StoreLayout.DatabaseFiles(root).Select(f => new FileInfo(f)).Where(f => f.Exists).Sum(f => f.Length);
        using var store = EventStore.OpenExisting(root, keys);
        return new StoreStats(store?.CountEventsSince(since) ?? 0, bytes);
    }
}
