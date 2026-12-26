using System.Buffers.Binary;
using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Sources.Lineage;

/// <summary>A screen rectangle (physical pixels; Right / Bottom exclusive).</summary>
public readonly record struct CaptureRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width == 0 || Height == 0;
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;

    /// <summary>The rectangle spanned by two corners (a drag from <paramref name="a"/> to <paramref name="b"/>).</summary>
    public static CaptureRect FromCorners(int ax, int ay, int bx, int by) => new(Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));

    /// <summary>Rounded to multiples of 8 pixels (what is recorded: where, not exactly where).</summary>
    public CaptureRect Rounded() => new(R(Left), R(Top), R(Right), R(Bottom));
    private static int R(int v) => (int)Math.Round(v / 8.0, MidpointRounding.AwayFromZero) * 8;
}

/// <summary>A top-level window at capture time, in z-order (topmost first).</summary>
public sealed record TopWindow(long Hwnd, int Pid, string? Exe, string? Title, CaptureRect Rect);

/// <summary>A window chosen as "captured": its share of the region that it covers visibly.</summary>
public sealed record CaptureHit(TopWindow Window, double Share);

/// <summary>
/// Which windows a screen capture captured, without reading pixels: the region is sampled on a grid, each sample point
/// belongs to the topmost window that contains it (so a window behind another is not counted where it is hidden), and
/// the windows are ranked by the share of points they own (largest first, at most <see cref="Max"/>). Pure.
/// </summary>
public static class CaptureRegion
{
    public const int Max = 3, Grid = 16;

    /// <param name="zOrder">top-level windows, topmost first (the capture overlay and truestep-record's own windows already
    /// removed).</param>
    public static IReadOnlyList<CaptureHit> Select(IReadOnlyList<TopWindow> zOrder, CaptureRect region)
    {
        if (region.IsEmpty || zOrder.Count == 0) return [];
        var counts = new Dictionary<TopWindow, int>();
        int total = 0;
        for (int i = 0; i < Grid; i++)
            for (int j = 0; j < Grid; j++)
            {
                int x = region.Left + (int)((i + 0.5) * region.Width / Grid);
                int y = region.Top + (int)((j + 0.5) * region.Height / Grid);
                total++;
                var top = zOrder.FirstOrDefault(w => w.Rect.Contains(x, y));
                if (top != null) counts[top] = counts.GetValueOrDefault(top) + 1;
            }
        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => zOrder.ToList().IndexOf(kv.Key))
            .Take(Max)
            .Select(kv => new CaptureHit(kv.Key, (double)kv.Value / total))
            .ToList();
    }

    /// <summary>The point used for the element at the centre of the region.</summary>
    public static (int x, int y) Centre(CaptureRect r) => (r.Left + r.Width / 2, r.Top + r.Height / 2);

    /// <summary>A drag shorter than this (in both directions) is a click: a window or full-screen capture, not a region.</summary>
    public const int MinDrag = 8;

    public static bool IsDrag(CaptureRect r) => r.Width >= MinDrag || r.Height >= MinDrag;

    /// <summary>Width and height from a BITMAPINFOHEADER / BITMAPV5HEADER (CF_DIB / CF_DIBV5): the first 12 bytes of
    /// the header only (size, width, height), never the pixels. Null when it does not look like a header.</summary>
    public static (int width, int height)? DibSize(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12) return null;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (size is not (40 or 52 or 56 or 108 or 124)) return null;
        int w = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        int h = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if (w <= 0 || w > 100_000 || h == 0 || Math.Abs(h) > 100_000) return null;
        return (w, Math.Abs(h));
    }

    /// <summary>The <c>ScreenCapture</c> payload (docs/event-schema.md#lineage-fields). <paramref name="captured"/> holds
    /// recorded applications (with ref and title) and the marker for the others.</summary>
    public static JsonObject Payload(string tool, string mode, CaptureRect? rect, IEnumerable<JsonObject> captured, long? clipSeq, (int w, int h)? image)
    {
        var o = new JsonObject { ["kind"] = "ScreenCapture", ["tool"] = tool, ["mode"] = mode };
        if (rect is { IsEmpty: false } r)
        {
            var rr = r.Rounded();
            o["rect"] = new JsonObject { ["x"] = rr.Left, ["y"] = rr.Top, ["width"] = rr.Width, ["height"] = rr.Height };
        }
        o["captured"] = new JsonArray(captured.Take(Max).Select(c => (JsonNode)c).ToArray());
        if (clipSeq != null) o["clipSeq"] = clipSeq.Value;
        if (image is { } i)
        {
            o["imageWidth"] = i.w;
            o["imageHeight"] = i.h;
        }
        return o;
    }

    public const string NotRecorded = "(not recorded app)";

    /// <summary>One captured window as recorded: exe, window ref, title, element ref; an application that is not
    /// recorded is only <c>{"exe": "(not recorded app)"}</c>.</summary>
    public static JsonObject CapturedEntry(bool recorded, string? exe, string? windowRef, string? title, string? elementRef)
    {
        if (!recorded || exe == null) return new JsonObject { ["exe"] = NotRecorded };
        var o = new JsonObject { ["exe"] = Path.GetFileName(exe.Replace('\\', '/')) };
        if (windowRef != null) o["windowRef"] = windowRef;
        if (!string.IsNullOrEmpty(title)) o["title"] = title;
        if (elementRef != null) o["elementRef"] = elementRef;
        return o;
    }
}

/// <summary>Paste / copy / cut commands invoked through the UI (menu items, the ribbon, context menus, buttons) by name.</summary>
public static class ClipboardCommands
{
    private static readonly (string verb, string[] names)[] Names =
    [
        ("paste", ["paste", "貼り付け", "はりつけ", "貼付け"]),
        ("copy", ["copy", "コピー", "copy code", "copy to clipboard", "クリップボードにコピー"]),
        ("cut", ["cut", "切り取り"]),
    ];

    /// <summary>Control types a command can be: Button, MenuItem, SplitButton, Hyperlink-free (UIA ids).</summary>
    private static readonly HashSet<int> CommandTypes = [50000 /*Button*/, 50011 /*MenuItem*/, 50031 /*SplitButton*/, 50003 /*ComboBox: Excel's paste split button*/];

    /// <summary>The verb (paste / copy / cut) of a command element, by its name: the name is the command word, possibly
    /// followed by a shortcut or a mnemonic ("貼り付け (Ctrl+V)", "&amp;Paste", "Copy\tCtrl+C"). Null for anything else
    /// ("Paste Special…", "Copy link", "形式を選択して貼り付け" are not plain pastes / copies).</summary>
    public static string? Classify(string? name, int controlTypeId)
    {
        if (string.IsNullOrWhiteSpace(name) || !CommandTypes.Contains(controlTypeId)) return null;
        var n = name.Replace("&", "").Trim();
        // cut a trailing shortcut / mnemonic: "Paste\tCtrl+V", "貼り付け (Ctrl+V)", "貼り付け(P)"
        int cut = n.IndexOfAny(['\t', '(', '（']);
        if (cut > 0) n = n[..cut].Trim();
        n = n.TrimEnd('.', '…', ' ').ToLowerInvariant();
        foreach (var (verb, names) in Names)
            if (names.Contains(n)) return verb;
        return null;
    }
}
