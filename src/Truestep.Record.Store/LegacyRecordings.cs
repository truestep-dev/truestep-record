namespace Truestep.Record.Store;

/// <summary>
/// Recordings written before the store: <c>recordings/&lt;id&gt;/events.jsonl</c> (+ <c>elements.json</c>). They are
/// still read (and may still be appended to by an older recorder, so a half-written last line is ignored), pruned by
/// age, and can be imported into the store with <see cref="StoreAdmin.Migrate"/>.
/// </summary>
public static class LegacyRecordings
{
    /// <summary>Ids of legacy recording directories, oldest first (ids sort by start time).</summary>
    public static IReadOnlyList<string> List(string root)
    {
        var dir = StoreLayout.RecordingsDir(root);
        return Directory.Exists(dir)
            ? Directory.GetDirectories(dir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList()
            : [];
    }

    public static bool Exists(string root, string id) =>
        IsValidId(id) && Directory.Exists(StoreLayout.LegacyRecordingDir(root, id));

    /// <summary>Complete lines of <c>events.jsonl</c> (a partially written last line is left out). Missing file = none.</summary>
    public static IReadOnlyList<string> ReadLines(string path)
    {
        if (!File.Exists(path)) return [];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs);
        var text = r.ReadToEnd();
        int end = text.LastIndexOf('\n');
        return end < 0 ? [] : text[..end].Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
    }

    public static RecordingLines ReadEvents(string root, string id, long afterSeq)
    {
        var lines = ReadLines(StoreLayout.LegacyEventsFile(root, id));
        if (afterSeq <= 0) return new RecordingLines(lines, 0);
        int bad = 0;
        var kept = new List<string>();
        foreach (var l in lines)
        {
            if (EventRow.TrySeq(l) is not { } seq) bad++;
            else if (seq > afterSeq) kept.Add(l);
        }
        return new RecordingLines(kept, bad);
    }

    public static RecordingInfo Info(string root, string id)
    {
        var file = new FileInfo(StoreLayout.LegacyEventsFile(root, id));
        var lines = ReadLines(file.FullName);
        DateTimeOffset? T(string? line)
        {
            if (line == null) return null;
            try { return EventRow.Parse(line).T; } catch (FormatException) { return null; }
        }
        return new RecordingInfo(id, "jsonl", lines.Count, file.Exists ? file.Length : 0, T(lines.FirstOrDefault()), T(lines.LastOrDefault()), null);
    }

    /// <summary>Deletes legacy recordings whose files were all last written before <paramref name="cutoff"/>.</summary>
    public static int Prune(string root, DateTimeOffset cutoff)
    {
        int n = 0;
        foreach (var id in List(root))
        {
            var dir = new DirectoryInfo(StoreLayout.LegacyRecordingDir(root, id));
            var newest = dir.EnumerateFiles("*", SearchOption.AllDirectories).Select(f => f.LastWriteTimeUtc).DefaultIfEmpty(dir.LastWriteTimeUtc).Max();
            if (newest >= cutoff.UtcDateTime) continue;
            dir.Delete(recursive: true);
            n++;
        }
        return n;
    }

    public static bool Delete(string root, string id)
    {
        if (!Exists(root, id)) return false;
        Directory.Delete(StoreLayout.LegacyRecordingDir(root, id), recursive: true);
        return true;
    }

    /// <summary>A recording id is one path segment (never "..", separators or drive letters).</summary>
    public static bool IsValidId(string id) =>
        id.Length > 0 && id != "." && id != ".." && id.IndexOfAny(['/', '\\', ':']) < 0 && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
