using Wintrail.Collector.Sources.Desktop;

namespace Wintrail.Collector.Sources.Lineage;

/// <summary>One element of an open popup menu as it was when the menu was in front: its label and where it was.</summary>
public sealed record MenuBox(ElementInfo Info, CaptureRect Rect);

/// <summary>
/// Clicks in popup menus (context menus). A menu closes as soon as the application handles the click, often before the
/// element under the pointer can be resolved, so the click would land on whatever lies behind (Excel: a ribbon item).
/// The menu's elements (labels and rectangles, no values) are therefore read once when the menu comes to the front,
/// and a press the hook saw while that menu was in front is resolved against them (pure; the input source applies it).
/// </summary>
public static class PopupMenus
{
    /// <summary>At most this many elements are kept per menu.</summary>
    public const int MaxBoxes = 300;

    /// <summary>Top-level window classes of popup menus that become the foreground window: Office's context menus and
    /// galleries (NetUI), Office's command bar popups, the system menu class.</summary>
    public static bool IsMenuWindowClass(string? cls) =>
        cls is "Net UI Tool Window" or "Net UI Tool Window Layered" or "MsoCommandBarPopup" or "#32768";

    private static readonly HashSet<int> ItemTypes = [50000 /*Button*/, 50007 /*ListItem*/, 50011 /*MenuItem*/, 50031 /*SplitButton*/];

    /// <summary>The element a press at (x, y) was on: the smallest item (button, menu item, list item, split button)
    /// whose rectangle contains the point; null when none does.</summary>
    public static MenuBox? Hit(IReadOnlyList<MenuBox> boxes, int x, int y) =>
        boxes.Where(b => ItemTypes.Contains(b.Info.ControlTypeId) && b.Rect.Contains(x, y))
             .OrderBy(b => (long)b.Rect.Width * b.Rect.Height)
             .FirstOrDefault();

    /// <summary>Names of the group that holds Office's paste variants ("Paste Options:" in the context menu).</summary>
    private static readonly string[] PasteGroups = ["paste options", "貼り付けのオプション"];

    /// <summary>
    /// The clipboard command of a menu element: by its own name (<see cref="ClipboardCommands"/>), or <c>paste</c> for
    /// any item inside a "Paste Options" group — Keep Source Formatting, Match Destination Formatting, Keep Text Only,
    /// Values, Formulas, Transpose, Formatting, Paste Link, Picture… are all pastes; their names alone ("Values",
    /// "Picture") are not commands anywhere else. "Paste Special…" lies outside that group and stays a dialog.
    /// </summary>
    public static string? Command(MenuBox item, IReadOnlyList<MenuBox> boxes)
    {
        if (ClipboardCommands.Classify(item.Info.Name, item.Info.ControlTypeId) is { } verb) return verb;
        if (!ItemTypes.Contains(item.Info.ControlTypeId)) return null;
        foreach (var g in boxes)
        {
            if (ReferenceEquals(g, item) || !IsPasteGroup(g.Info.Name)) continue;
            if (g.Rect.Contains(item.Rect.Left + item.Rect.Width / 2, item.Rect.Top + item.Rect.Height / 2)) return "paste";
        }
        return null;
    }

    private static bool IsPasteGroup(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Replace("&", "").Trim().TrimEnd(':', '：', ' ').ToLowerInvariant();
        return PasteGroups.Contains(n);
    }
}
