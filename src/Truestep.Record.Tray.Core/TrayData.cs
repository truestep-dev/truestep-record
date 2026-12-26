using System.Text;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Store;

namespace Truestep.Record.Tray;

public enum ExportFormat { Jsonl, Ocel, Xes }

/// <summary>Reading for the tray menu: today's timeline (the <c>truestep-record view</c> text) and exports.</summary>
public static class TrayData
{
    /// <summary>Local midnight of <paramref name="now"/>'s day.</summary>
    public static DateTimeOffset StartOfDay(DateTimeOffset now) => new(now.Date, now.Offset);

    /// <summary>
    /// The timeline of today: every recording with events since local midnight, rendered with <paramref name="render"/>
    /// (<c>truestep-record view</c>'s renderer) from its first event of today. Null when nothing was recorded today.
    /// </summary>
    public static string? TodayTimeline(IRecordingReader reader, DateTimeOffset now, Func<IReadOnlyList<string>, string> render)
    {
        var since = StartOfDay(now);
        var sb = new StringBuilder();
        foreach (var r in reader.List().Where(r => r.Last is { } last && last >= since))
        {
            var events = reader.ReadEvents(r.Id);
            var lines = events.Lines.SkipWhile(l => At(l) is { } t && t < since).ToList();
            if (lines.Count == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("# ").Append(r.Id).Append('\n');
            sb.Append(render(lines)).Append('\n');
            if (events.Unreadable > 0) sb.Append($"# {events.Unreadable} stored events could not be read and were left out\n");
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static DateTimeOffset? At(string line)
    {
        try { return EventRow.Parse(line).T; }
        catch (FormatException) { return null; }
    }

    /// <summary>Recording ids for the Export submenu, newest first.</summary>
    public static IReadOnlyList<string> RecentRecordings(IRecordingReader reader, int max = 10) =>
        reader.Ids().Reverse().Take(max).ToList();

    public static string Extension(ExportFormat f) => f switch
    {
        ExportFormat.Ocel => ".ocel.json",
        ExportFormat.Xes => ".xes",
        _ => ".jsonl",
    };

    /// <summary>Exports a recording like <c>truestep-record export --format jsonl|ocel|xes</c> (XES traces per window stint,
    /// recorder events left out). Returns the number of events.</summary>
    public static int Export(IRecordingReader reader, string id, ExportFormat format, string path)
    {
        var events = reader.ReadEvents(id);
        if (format == ExportFormat.Jsonl)
        {
            using var w = new StreamWriter(path, append: false, new UTF8Encoding(false));
            foreach (var l in events.Lines) { w.Write(l); w.Write('\n'); }
        }
        else
        {
            var text = Truestep.Record.Export.Exporter.Export(events.Lines, reader.ReadElementsJson(id),
                format == ExportFormat.Ocel ? "ocel" : "xes", "window", false);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        return events.Lines.Count;
    }
}

/// <summary>The tray app's diagnostic log (<c>tray.log</c> in the data directory; recorder messages, never event data).
/// Kept small: at <see cref="MaxBytes"/> it is moved to <c>tray.log.1</c>. Messages (often exception messages) pass
/// through <see cref="PrivacyFilter.ScrubPaths"/>, so file paths and user names in them are not kept. Deleting all
/// data (<see cref="RecordingStore.Purge"/>) deletes the log and its rotation too.</summary>
public sealed class TrayLog(string path, long maxBytes = 1024 * 1024)
{
    private readonly Lock _gate = new();
    public string FilePath { get; } = path;
    public long MaxBytes { get; } = maxBytes;

    public void Write(string message)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length >= MaxBytes) File.Move(FilePath, FilePath + ".1", overwrite: true);
                File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {PrivacyFilter.ScrubPaths(message)}\n", new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // logging never breaks recording
        }
    }
}
