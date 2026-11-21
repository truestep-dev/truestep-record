using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Wintrail.Collector.Sources.Lineage;

/// <summary>An Excel range (book, sheet, address).</summary>
public sealed record ExcelRange(string? Book, string? Sheet, string? Address)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Book != null) o["book"] = Book;
        if (Sheet != null) o["sheet"] = Sheet;
        if (Address != null) o["address"] = Address;
        return o;
    }
}

/// <summary>
/// The selection of each attached Excel instance (by process id), kept by the Excel source from SheetSelectionChange
/// (book, sheet and address only — never a value), so a copy / paste in Excel can say which range it copied from or
/// pasted into. Process-wide: the Excel source and the desktop sources run in the same recorder.
/// </summary>
public static class ExcelSelections
{
    private static readonly ConcurrentDictionary<int, (ExcelRange range, DateTimeOffset at)> Latest = new();

    public static void Set(int pid, ExcelRange range, DateTimeOffset at) => Latest[pid] = (range, at);

    public static void Forget(int pid) => Latest.TryRemove(pid, out _);

    /// <summary>The selection of Excel process <paramref name="pid"/>, if one was seen.</summary>
    public static ExcelRange? Of(int pid) => Latest.TryGetValue(pid, out var x) ? x.range : null;
}

/// <summary>A capture the user started (a capture key, or a capture tool's overlay in front) and what is known so far.</summary>
public sealed record PendingCapture(DateTimeOffset Time, string Tool, string Mode, CaptureRect? Rect, IReadOnlyList<JsonObject> Captured)
{
    /// <summary>The element at the region's centre, filled in once the overlay is gone (null = not read).</summary>
    public string? ElementRef { get; init; }
}

/// <summary>
/// What the input and clipboard sources share for lineage (one per recording, in <c>DesktopContext</c>): the capture
/// in progress, the last Win+V, which clipboard numbers held an image. Thread-safe.
/// </summary>
public sealed class LineageState
{
    private readonly Lock _lock = new();
    private PendingCapture? _capture;
    private long _historyTicks;
    private readonly Dictionary<long, bool> _bitmaps = [];
    private readonly Queue<long> _bitmapOrder = new();

    /// <summary>How long after its start a capture waits for its clipboard image.</summary>
    public static readonly TimeSpan CaptureWait = TimeSpan.FromSeconds(30);

    public void StartCapture(PendingCapture c) { lock (_lock) _capture = c; }

    public void UpdateCapture(Func<PendingCapture, PendingCapture> f) { lock (_lock) if (_capture != null) _capture = f(_capture); }

    public PendingCapture? Capture { get { lock (_lock) return _capture; } }

    /// <summary>Takes the capture in progress if it started at most <see cref="CaptureWait"/> before <paramref name="now"/>.</summary>
    public PendingCapture? TakeCapture(DateTimeOffset now)
    {
        lock (_lock)
        {
            var c = _capture;
            _capture = null;
            return c != null && now - c.Time <= CaptureWait && now >= c.Time - TimeSpan.FromSeconds(1) ? c : null;
        }
    }

    /// <summary>Win+V was pressed (the clipboard history opens): the next clipboard change may be a history item.</summary>
    public void HistoryOpened(DateTimeOffset t) => Interlocked.Exchange(ref _historyTicks, t.UtcTicks);

    public bool HistoryOpenSince(DateTimeOffset now, TimeSpan within)
    {
        long t = Interlocked.Read(ref _historyTicks);
        return t != 0 && now.UtcTicks - t >= 0 && now.UtcTicks - t <= within.Ticks;
    }

    /// <summary>Remembers whether the clipboard content with number <paramref name="clipSeq"/> was an image.</summary>
    public void NoteClipboard(long clipSeq, bool bitmap)
    {
        lock (_lock)
        {
            if (!_bitmaps.ContainsKey(clipSeq)) _bitmapOrder.Enqueue(clipSeq);
            _bitmaps[clipSeq] = bitmap;
            while (_bitmapOrder.Count > 256) _bitmaps.Remove(_bitmapOrder.Dequeue());
        }
    }

    public bool? IsBitmap(long clipSeq) { lock (_lock) return _bitmaps.TryGetValue(clipSeq, out var b) ? b : null; }

    public static bool IsBitmapFormats(IEnumerable<string> formats) =>
        formats.Any(f => f is "CF_DIB" or "CF_DIBV5" or "CF_BITMAP" or "PNG" or "image/png");
}
