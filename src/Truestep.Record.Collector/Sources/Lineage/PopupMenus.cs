using Truestep.Record.Collector.Sources.Desktop;

namespace Truestep.Record.Collector.Sources.Lineage;

/// <summary>One element of an open popup menu as it was when the menu was in front: its label and where it was.</summary>
public sealed record MenuBox(ElementInfo Info, CaptureRect Rect);

/// <summary>
/// Clicks in popup menus (context menus). A menu closes as soon as the application handles the click, often before the
/// element under the pointer can be resolved, so the click would land on whatever lies behind (Excel: a ribbon item).
/// The menu's elements (labels and rectangles, no values) are therefore read once when the menu comes to the front,
/// and a press the hook saw while that menu was in front is resolved against them (pure; the input source applies it).
/// Menu item names can be content (spelling suggestions are typed words, recent files, people): a clicked item keeps
/// its name only when it is a known command (<see cref="RecordedName"/>).
/// </summary>
public static class PopupMenus
{
    /// <summary>At most this many elements are visited per menu (every visited element counts, with or without a
    /// rectangle); <see cref="MaxVisitedHeavy"/> for applications with heavy UI Automation providers.</summary>
    public const int MaxVisited = 150, MaxVisitedHeavy = 50;

    /// <summary>Top-level window classes of popup menus that become the foreground window: Office's context menus and
    /// galleries (NetUI), Office's command bar popups, the system menu class.</summary>
    public static bool IsMenuWindowClass(string? cls) =>
        cls is "Net UI Tool Window" or "Net UI Tool Window Layered" or "MsoCommandBarPopup" or "#32768";

    private static readonly HashSet<int> ItemTypes = [50000 /*Button*/, 50007 /*ListItem*/, 50011 /*MenuItem*/, 50031 /*SplitButton*/];

    /// <summary>The element a press at (x, y) was on: the smallest item (button, menu item, list item, split button)
    /// whose rectangle contains the point, among the items that were on screen and inside the menu window
    /// (<paramref name="menu"/>; null = not known). Null when none does.</summary>
    public static MenuBox? Hit(IReadOnlyList<MenuBox> boxes, int x, int y, CaptureRect? menu = null)
    {
        if (menu is { } m && !m.Contains(x, y)) return null;
        return boxes.Where(b => ItemTypes.Contains(b.Info.ControlTypeId) && b.Info.IsOffscreen != true && b.Rect.Contains(x, y))
                    .OrderBy(b => (long)b.Rect.Width * b.Rect.Height)
                    .FirstOrDefault();
    }

    /// <summary>Names of the group that holds Office's paste variants ("Paste Options:" in the context menu).</summary>
    private static readonly string[] PasteGroups = ["paste options", "貼り付けのオプション"];

    /// <summary>
    /// The clipboard command of a menu element: by its own name (<see cref="ClipboardCommands"/>), or <c>paste</c> for
    /// any item inside a "Paste Options" group — Keep Source Formatting, Match Destination Formatting, Keep Text Only,
    /// Values, Formulas, Transpose, Formatting, Paste Link, Picture… are all pastes; their names alone ("Values",
    /// "Picture") are not commands anywhere else. The group's own header is not an item of it. "Paste Special…" lies
    /// outside that group and stays a dialog.
    /// </summary>
    public static string? Command(MenuBox item, IReadOnlyList<MenuBox> boxes)
    {
        if (ClipboardCommands.Classify(item.Info.Name, item.Info.ControlTypeId) is { } verb) return verb;
        if (!ItemTypes.Contains(item.Info.ControlTypeId) || IsPasteGroup(item.Info.Name)) return null;
        foreach (var g in boxes)
        {
            if (ReferenceEquals(g, item) || !IsPasteGroup(g.Info.Name)) continue;
            if (g.Rect.Contains(item.Rect.Left + item.Rect.Width / 2, item.Rect.Top + item.Rect.Height / 2)) return "paste";
        }
        return null;
    }

    /// <summary>Common menu commands whose names are UI text, never content (English and Japanese).</summary>
    private static readonly HashSet<string> CommandNames = new(StringComparer.Ordinal)
    {
        "undo", "redo", "delete", "insert", "select all", "rename", "refresh", "properties", "open", "save", "save as",
        "print", "close", "new", "find", "replace", "sort", "filter", "clear contents", "format cells", "hide", "unhide",
        "new comment", "new note", "insert comment", "delete comment", "hyperlink", "link", "edit", "view", "help",
        "元に戻す", "やり直し", "削除", "挿入", "すべて選択", "名前の変更", "最新の情報に更新", "プロパティ", "開く", "保存",
        "名前を付けて保存", "印刷", "閉じる", "新規", "新規作成", "検索", "置換", "並べ替え", "フィルター", "数式と値のクリア",
        "セルの書式設定", "表示しない", "再表示", "新しいコメント", "新しいメモ", "コメントの挿入", "コメントの削除", "リンク", "編集",
        "表示", "ヘルプ",
    };

    /// <summary>
    /// The name a clicked menu element is recorded with: its name when it is a clipboard command, an item of a paste
    /// group, or a common command; null for anything else — menu item names are often content (spelling suggestions,
    /// recent files, people), so an unknown item is recorded by its control type and automation id only.
    /// </summary>
    public static string? RecordedName(MenuBox item, IReadOnlyList<MenuBox> boxes)
    {
        var name = item.Info.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (Command(item, boxes) != null) return name;
        return CommandNames.Contains(Normalize(name)) ? name : null;
    }

    private static string Normalize(string name)
    {
        var n = name.Replace("&", "").Trim();
        int cut = n.IndexOfAny(['\t', '(', '（']);
        if (cut > 0) n = n[..cut].Trim();
        return n.TrimEnd('.', '…', ' ').ToLowerInvariant();
    }

    private static bool IsPasteGroup(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Replace("&", "").Trim().TrimEnd(':', '：', ' ').ToLowerInvariant();
        return PasteGroups.Contains(n);
    }
}
