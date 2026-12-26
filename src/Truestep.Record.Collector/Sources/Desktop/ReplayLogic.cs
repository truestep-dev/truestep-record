using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// W1 <c>uniqueness.path</c> (docs/event-schema.md#replay-facts): how many elements a path matches from its root, by
/// each step's control type and predicate (AutomationId, else Name; a sibling index is ignored: the count says whether
/// the path is ambiguous without positions). Counting stops at <see cref="ReplayFacts.Cap"/> at the last step; the walk
/// is bounded by <paramref name="maxQueries"/> children queries and <see cref="MaxLevelNodes"/> nodes per level (beyond
/// that the count is unknown). Pure over a node abstraction (UIA elements on Windows, fixtures in tests).
/// <para>Side benefit: where a step has neither AutomationId nor Name, the children query returns all same-type siblings
/// of the element's own ancestor; its 1-based position among them is that step's <c>index</c> when there are two or
/// more (<paramref name="ownChain"/>: the identity of the element's own node at each step, outermost first).</para>
/// </summary>
public static class UniquenessCounter
{
    public const int MaxLevelNodes = 50;

    public sealed record PathCount(int? Count, IReadOnlyList<PathStepInfo> Steps);

    public static PathCount CountPath<TNode>(
        TNode root,
        IReadOnlyList<PathStepInfo> steps,
        Func<TNode, PathStepInfo, IReadOnlyList<TNode>> matchingChildren,
        Func<TNode, string?> identity,
        IReadOnlyList<string?>? ownChain = null,
        int maxQueries = 32)
    {
        var indexed = steps.ToList();
        if (steps.Count == 0) return new PathCount(1, indexed);
        var level = new List<TNode> { root };
        int queries = 0;
        bool ownKnown = ownChain != null && ownChain.Count == steps.Count;
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            bool positional = string.IsNullOrEmpty(step.AutomationId) && string.IsNullOrEmpty(step.Name);
            var next = new List<TNode>();
            foreach (var node in level)
            {
                if (++queries > maxQueries) return new PathCount(null, steps);
                var kids = matchingChildren(node, step);
                // the element's own parent: the root, or the node on its own chain one step up
                if (positional && ownKnown && kids.Count >= 2 && (i == 0 || identity(node) == ownChain![i - 1]))
                {
                    int pos = -1;
                    for (int k = 0; k < kids.Count; k++)
                        if (identity(kids[k]) is { } id && id == ownChain![i]) { pos = k; break; }
                    if (pos >= 0) indexed[i] = step with { Index = pos + 1 };
                }
                next.AddRange(kids);
                if (next.Count > MaxLevelNodes) return new PathCount(null, steps);
            }
            level = next;
            if (level.Count == 0) return new PathCount(0, indexed);
        }
        return new PathCount(Math.Min(level.Count, ReplayFacts.Cap), indexed);
    }
}

/// <summary>What the uniqueness walk reads of one element (a children query's cache: no live calls).</summary>
public sealed record NodeFacts(string? Id, int ControlTypeId, string? AutomationId, string? Name);

/// <summary>A uniqueness count and where it was made (<c>window</c> | <c>container</c>).</summary>
public sealed record ScopeCount(int? AutomationId, int? Name, int? Path, string Scope, IReadOnlyList<PathStepInfo>? IndexedPath);

/// <summary>
/// W1 on the desktop, bounded (docs/event-schema.md#replay-facts): never a search over a whole window. The walk starts at
/// the clicked element and climbs its ancestors; at each ancestor it reads the ancestor's children (one children-only
/// query) and walks the subtrees it has not seen yet, one children query per element, until <paramref name="maxNodes"/>
/// elements are read. The scope is the highest ancestor whose subtree was read completely: <c>window</c> when that is the
/// top-level window (or dialog), else <c>container</c> (duplicates outside it are not seen). Counts are made in memory
/// over the scope (same control type and AutomationId / Name, stopping at 2; a 0 — the element itself not found — is
/// left out); the path is counted only when the scope is the window. Pure over a node abstraction.
/// </summary>
public static class ScopeCounter
{
    /// <summary>Containers whose children are never queried: lists, trees, grids and tables can hold thousands of
    /// items, and one children query returns them all. An element inside one is not counted (scope
    /// <see cref="SkippedLarge"/>); a walk that meets one elsewhere stops below it (the scope is a smaller container).</summary>
    public static readonly IReadOnlySet<int> LargeContainers = new HashSet<int> { 50008 /*List*/, 50023 /*Tree*/, 50028 /*DataGrid*/, 50036 /*Table*/ };

    public const string SkippedLarge = "skipped-large";

    public static ScopeCount? Count<TNode>(
        TNode target,
        IReadOnlyList<TNode> ancestorsUp,
        Func<TNode, IReadOnlyList<TNode>> children,
        Func<TNode, NodeFacts> facts,
        string? automationId,
        string? name,
        int controlTypeId,
        IReadOnlyList<PathStepInfo>? path,
        int maxNodes)
    {
        // inside a list, tree, grid or table: not counted at all (no children query of the container)
        if (ancestorsUp.Any(a => LargeContainers.Contains(facts(a).ControlTypeId)))
            return new ScopeCount(null, null, null, SkippedLarge, null);
        var seen = new List<NodeFacts>();
        var kids = new Dictionary<string, List<TNode>>();
        int budget = maxNodes;
        bool isTarget = true;

        // reads the subtree of `node` (itself included); false when the budget ran out
        bool Walk(TNode node)
        {
            var queue = new Queue<TNode>();
            queue.Enqueue(node);
            while (queue.Count > 0)
            {
                if (--budget < 0) return false;
                var n = queue.Dequeue();
                var f = facts(n);
                seen.Add(f);
                bool large = LargeContainers.Contains(f.ControlTypeId);
                if (large && !isTarget) return false; // its children are never read: the subtree is not complete
                isTarget = false;
                if (large) continue;                  // the clicked list itself: its items are not read
                var cs = children(n);
                if (f.Id != null) kids[f.Id] = [.. cs];
                foreach (var ch in cs) queue.Enqueue(ch);
            }
            return true;
        }

        if (!Walk(target)) return null;
        string? scopeRoot = facts(target).Id;
        int level = -1; // index into ancestorsUp of the scope root (-1 = the target itself)
        for (int i = 0; i < ancestorsUp.Count; i++)
        {
            var a = ancestorsUp[i];
            if (--budget < 0) break;
            var af = facts(a);
            var cs = children(a);
            bool complete = true;
            int mark = seen.Count;
            foreach (var ch in cs)
            {
                if (facts(ch).Id is { } id && id == scopeRoot) continue; // read already
                if (!Walk(ch)) { complete = false; break; }
            }
            if (!complete) { seen.RemoveRange(mark, seen.Count - mark); break; }
            seen.Add(af);
            if (af.Id != null) kids[af.Id] = [.. cs];
            scopeRoot = af.Id;
            level = i;
        }
        if (level < 0) return null; // not even the parent's subtree was small enough
        bool window = level == ancestorsUp.Count - 1;

        int? Of(Func<NodeFacts, string?> value, string? wanted)
        {
            if (string.IsNullOrEmpty(wanted) || controlTypeId == 0) return null;
            int n = seen.Count(f => f.ControlTypeId == controlTypeId && value(f) == wanted);
            return n == 0 ? null : Math.Min(n, Pipeline.ReplayFacts.Cap);
        }
        int? byPath = null;
        IReadOnlyList<PathStepInfo>? indexed = null;
        if (window && path != null)
        {
            var top = ancestorsUp[^1];
            var own = ancestorsUp.Take(ancestorsUp.Count - 1).Reverse().Select(a => facts(a).Id).Append(facts(target).Id).ToList();
            var r = UniquenessCounter.CountPath(top, path,
                (node, step) => (facts(node).Id is { } id && kids.TryGetValue(id, out var cs) ? cs : [])
                    .Where(ch => facts(ch) is var f && UiaIds.ControlTypeName(f.ControlTypeId) == step.ControlType
                        && (string.IsNullOrEmpty(step.AutomationId) ? string.IsNullOrEmpty(step.Name) || f.Name == step.Name : f.AutomationId == step.AutomationId))
                    .ToList(),
                node => facts(node).Id, own, maxQueries: maxNodes);
            byPath = r.Count is >= 1 ? r.Count : null;
            if (r.Steps.Zip(path).Any(p => p.First.Index != p.Second.Index)) indexed = r.Steps;
        }
        return new ScopeCount(Of(f => f.AutomationId, automationId), Of(f => f.Name, name), byPath, window ? "window" : "container", indexed);
    }
}

/// <summary>W2 <c>target</c> from what a UI Automation cache request returned for the clicked element (properties
/// only: the <c>Is…PatternAvailable</c> flags and <c>Value.IsReadOnly</c>; no pattern is ever acquired).</summary>
public static class TargetFacts
{
    public static JsonObject? Of(ElementInfo info)
    {
        if (info.IsEnabled is not { } enabled) return null; // not read (MSAA-only element, old provider)
        var patterns = new List<string>();
        if (info.HasInvoke) patterns.Add("Invoke");
        if (info.HasValue) patterns.Add("Value");
        if (info.HasToggle) patterns.Add("Toggle");
        if (info.HasSelectionItem) patterns.Add("SelectionItem");
        if (info.ExpandState != null || info.HasExpandCollapse) patterns.Add("ExpandCollapse");
        if (info.HasScrollItem) patterns.Add("ScrollItem");
        return ReplayFacts.Target(enabled, info.IsOffscreen, info.HasValue ? info.IsReadOnly : null, patterns);
    }
}

/// <summary>A change of the foreground application's busy state (<c>busy_start</c> / <c>busy_end</c>).</summary>
public sealed record BusyChange(string Verb, long Hwnd, int Pid, string Cursor, DateTimeOffset Time, int? DurationMs);

/// <summary>
/// W7 busy periods from polling the cursor shape: the foreground window's application showed the wait cursor
/// (<c>wait</c>) or the app-starting cursor (<c>appstarting</c>) for at least <paramref name="minimum"/> (300 ms). A
/// period starts at its first busy observation and ends at the first observation that is not busy, or when the
/// foreground window changes. Pure; one poller thread.
/// </summary>
public sealed class BusyTracker(TimeSpan? minimum = null)
{
    public TimeSpan Minimum { get; } = minimum ?? TimeSpan.FromMilliseconds(300);

    private (long hwnd, int pid, string cursor, DateTimeOffset since, bool reported)? _cur;

    /// <param name="cursor">"wait", "appstarting", or null (any other cursor, or the cursor is over another application).</param>
    public IReadOnlyList<BusyChange> Observe(DateTimeOffset t, long foreground, int pid, string? cursor)
    {
        var changes = new List<BusyChange>();
        if (_cur is { } c && (cursor == null || c.hwnd != foreground))
        {
            if (c.reported) changes.Add(new BusyChange("busy_end", c.hwnd, c.pid, c.cursor, t, (int)Math.Max(0, (t - c.since).TotalMilliseconds)));
            _cur = null;
        }
        if (cursor != null && foreground != 0)
        {
            _cur ??= (foreground, pid, cursor, t, false);
            var s = _cur.Value;
            if (!s.reported && t - s.since >= Minimum)
            {
                changes.Add(new BusyChange("busy_start", s.hwnd, s.pid, s.cursor, s.since, null));
                _cur = s with { reported = true };
            }
        }
        return changes;
    }

    /// <summary>Applications whose busy cursor is recorded: not browsers (pages set the wait cursor themselves, which says
    /// nothing about the application; the page's own facts are the browser probe's).</summary>
    public static bool Watched(string exe) => !ValuePolicy.IsBrowser(exe);

    /// <summary>The busy cursor as recorded: Explorer shows the app-starting cursor while it starts other programs,
    /// which is not Explorer being busy.</summary>
    public static string? Cursor(string exe, string shape) =>
        shape == "appstarting" && Path.GetFileName(exe.Replace('\\', '/')).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ? null : shape;

    public static JsonObject Payload(BusyChange c)
    {
        var o = new JsonObject { ["kind"] = "Busy", ["cursor"] = c.Cursor };
        if (c.DurationMs is { } ms) o["durationMs"] = ms;
        return o;
    }
}

/// <summary>What the W5 queries found about a standard dialog: its icon and the button <c>DM_GETDEFID</c> named (null
/// when none or not known), whether <c>DM_GETDEFID</c> answered, and whether it looks like a message box (the icon
/// static, or an OK / Cancel control).</summary>
public readonly record struct DialogQuery(string? Icon, string? DefaultButton, bool DefIdAnswered = false, bool MessageBox = false);

/// <summary>
/// W5 facts about a standard dialog (<c>#32770</c>), from queries that change nothing: the message box icon (the icon
/// static control's icon, <c>STM_GETICON</c>, compared with the system's shared icons — by handle, else by its
/// picture) and the default button (<c>DM_GETDEFID</c> → the control id → its text; a dialog with a single button:
/// that button). Pure parts.
/// </summary>
public static class DialogFacts
{
    public const uint DM_GETDEFID = 0x0400, STM_GETICON = 0x0171, STM_GETIMAGE = 0x0173;
    public const int IMAGE_ICON = 1;
    /// <summary>Icons are compared as pictures of this size (pixels per side).</summary>
    public const int IconSize = 32;
    public const int DC_HASDEFID = 0x534B;
    /// <summary>The control id of a message box's icon static.</summary>
    public const int MessageBoxIconId = 0x14;

    /// <summary>System icon resource ids (IDI_HAND, IDI_QUESTION, IDI_EXCLAMATION, IDI_ASTERISK) and their names.</summary>
    public static readonly IReadOnlyList<(int id, string name)> SystemIcons =
        [(32513, "Error"), (32514, "Question"), (32515, "Warning"), (32516, "Information")];

    /// <summary>The control id of the default button from a DM_GETDEFID result (null = none).</summary>
    public static int? DefaultId(long result) =>
        ((result >> 16) & 0xFFFF) == DC_HASDEFID && (result & 0xFFFF) is var id and > 0 ? (int)id : null;

    /// <summary>A button's window text as UI Automation names it: the mnemonic '&amp;' removed ("&amp;Yes" → "Yes",
    /// "&amp;&amp;" → "&amp;"), a trailing "(&amp;Y)" accelerator of Japanese dialogs ("はい(&amp;Y)" → "はい(Y)") kept as text.</summary>
    public static string? ButtonName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '&')
            {
                if (i + 1 < text.Length && text[i + 1] == '&') { sb.Append('&'); i++; }
                continue;
            }
            sb.Append(text[i]);
        }
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>The icon's name when <paramref name="icon"/> is one of the system icons (<paramref name="systemIcons"/>:
    /// handle → name), else null.</summary>
    public static string? IconName(nint icon, IReadOnlyDictionary<nint, string> systemIcons) =>
        icon != 0 && systemIcons.TryGetValue(icon, out var name) ? name : null;

    /// <summary>A picture further than this from every system icon (mean difference per colour channel, 0–255) is a
    /// custom icon.</summary>
    public const double MaxIconDistance = 12;

    /// <summary>The nearest system icon must be nearer than the next one by at least this much.</summary>
    public const double IconMargin = 4;

    /// <summary>Information and Question are both a blue disc and differ only in the glyph: between the two the nearest
    /// must be nearer by at least this much and at most half as far as the other (no icon rather than the wrong one).</summary>
    public const double InfoQuestionMargin = 8;

    /// <summary>The distance of a picture to each system icon of the same size (<see cref="Distance"/>), in the order
    /// first given: a name may come with several pictures ("Warning@stock", "Warning@oem": the places Windows keeps an
    /// icon, which draw differently), the nearest of them counts. For <see cref="NearestIcon"/> and the diagnostics log.</summary>
    public static List<(string name, double distance)> IconDistances(ReadOnlySpan<uint> picture, IReadOnlyList<(string name, uint[] pixels)> systemIcons)
    {
        var list = new List<(string name, double distance)>();
        foreach (var (source, d) in IconSourceDistances(picture, systemIcons))
        {
            var name = IconBaseName(source);
            int i = list.FindIndex(x => x.name == name);
            if (i < 0) list.Add((name, d));
            else if (d < list[i].distance) list[i] = (name, d);
        }
        return list;
    }

    /// <summary>The distance of a picture to each system icon picture as given ("Warning@stock"), for the diagnostics log.</summary>
    public static List<(string name, double distance)> IconSourceDistances(ReadOnlySpan<uint> picture, IReadOnlyList<(string name, uint[] pixels)> systemIcons)
    {
        var list = new List<(string, double)>();
        if (picture.IsEmpty) return list;
        foreach (var (name, pixels) in systemIcons)
            if (pixels.Length == picture.Length) list.Add((name, Distance(picture, pixels)));
        return list;
    }

    /// <summary>"Warning@stock" -> "Warning".</summary>
    public static string IconBaseName(string name) => name.IndexOf('@') is var at and >= 0 ? name[..at] : name;

    /// <summary>The shell's stock icon id (SHGetStockIconInfo) of a system icon: SIID_ERROR, SIID_HELP, SIID_WARNING,
    /// SIID_INFO.</summary>
    public static uint? StockIconId(string name) => name switch
    {
        "Error" => 80, "Question" => 23, "Warning" => 78, "Information" => 79, _ => null,
    };

    /// <summary>
    /// The system icon a picture shows, when it shows one: a message box does not have to show the very icon handle
    /// <c>LoadIcon</c> returns (it may load its own copy, at its own size), so the icon is drawn at its own size on white
    /// and compared, pixel by pixel, with the system icons loaded at that size and drawn the same way
    /// (<paramref name="systemIcons"/>: name → 0xRRGGBB pixels). The nearest wins when it is within
    /// <see cref="MaxIconDistance"/> and clearly nearer than the next (<see cref="IconMargin"/>; between Information and
    /// Question <see cref="InfoQuestionMargin"/> and half the distance); else null.
    /// </summary>
    public static string? NearestIcon(ReadOnlySpan<uint> picture, IReadOnlyList<(string name, uint[] pixels)> systemIcons) =>
        NearestIcon(IconDistances(picture, systemIcons));

    public static string? NearestIcon(IReadOnlyList<(string name, double distance)> distances)
    {
        if (distances.Count == 0) return null;
        var sorted = distances.OrderBy(d => d.distance).ToList();
        var (best, bestD) = sorted[0];
        double secondD = sorted.Count > 1 ? sorted[1].distance : double.MaxValue;
        if (bestD > MaxIconDistance || secondD - bestD < IconMargin) return null;
        bool discs = sorted.Count > 1 && best is "Information" or "Question" && sorted[1].name is "Information" or "Question";
        if (discs && (secondD - bestD < InfoQuestionMargin || secondD < 2 * bestD)) return null;
        return best;
    }

    /// <summary>A diagnostics line (no content: the icon size and the distances) for calibrating the thresholds.</summary>
    public static string IconDiagnostic(int size, bool byHandle, IReadOnlyList<(string name, double distance)> distances, string? result,
        IReadOnlyList<(string name, double distance)>? bySource = null) =>
        $"dialog icon: size={size} byHandle={byHandle} " +
        string.Join(" ", distances.Select(d => $"{d.name}={d.distance.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}")) +
        $" -> {result ?? "none"}" +
        (bySource is { Count: > 0 } ? " [" + string.Join(" ", bySource.Select(d => $"{d.name}={d.distance.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}")) + "]" : "");

    /// <summary>Mean absolute difference per colour channel (R, G, B) of two pictures of the same size.</summary>
    public static double Distance(ReadOnlySpan<uint> a, ReadOnlySpan<uint> b)
    {
        long sum = 0;
        for (int i = 0; i < a.Length; i++)
        {
            uint x = a[i], y = b[i];
            sum += Math.Abs((int)((x >> 16) & 0xFF) - (int)((y >> 16) & 0xFF))
                 + Math.Abs((int)((x >> 8) & 0xFF) - (int)((y >> 8) & 0xFF))
                 + Math.Abs((int)(x & 0xFF) - (int)(y & 0xFF));
        }
        return a.Length == 0 ? 0 : sum / (3.0 * a.Length);
    }

    /// <summary>Child window classes that make a standard dialog a form rather than a message box.</summary>
    public static readonly IReadOnlySet<string> InputControlClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "ListBox", "ComboBox", "ComboBoxEx32", "SysListView32", "SysTreeView32", "SysDateTimePick32",
        "RichEdit20A", "RichEdit20W", "RICHEDIT50W", "msctls_updown32", "SysIPAddress32",
    };

    private const int SS_TYPEMASK = 0x1F, SS_ICON = 0x03;

    /// <summary>A message box's icon control: a <c>Static</c> with the <c>SS_ICON</c> style.</summary>
    public static bool IsIconStatic(string? className, int style) =>
        string.Equals(className, "Static", StringComparison.OrdinalIgnoreCase) && (style & SS_TYPEMASK) == SS_ICON;

    /// <summary>A standard dialog is a message box when it has the icon static (<see cref="IsIconStatic"/>), or an OK /
    /// Cancel control and none of the <see cref="InputControlClasses"/> among its children — never when a child is a
    /// dialog itself (a property sheet's page).</summary>
    public static bool IsMessageBox(bool iconStatic, bool okCancel, IEnumerable<string> childClasses)
    {
        var classes = childClasses.ToList();
        if (classes.Contains("#32770")) return false; // a property sheet: its pages are dialogs of their own
        return iconStatic || okCancel && !classes.Any(InputControlClasses.Contains);
    }

    /// <summary>
    /// The default button of a standard dialog: the one <c>DM_GETDEFID</c> named; else, for a message box (it has the
    /// icon static, or an OK / Cancel control and no input controls, <see cref="InputControlClasses"/>) whose
    /// <c>DM_GETDEFID</c> answered without naming a control (an OK-only box: its OK button is IDCANCEL), its single
    /// button — which Enter presses. Not when the children were cut at <see cref="DesktopEvents.MaxDialogItems"/> or a
    /// button has no name (the one named button might not be the only one).
    /// </summary>
    public static string? DefaultButton(DialogQuery q, IReadOnlyCollection<DialogChild> children)
    {
        if (!string.IsNullOrWhiteSpace(q.DefaultButton)) return q.DefaultButton;
        if (!q.DefIdAnswered || !q.MessageBox || children.Count > DesktopEvents.MaxDialogItems) return null;
        var buttons = children.Where(c => c.ControlTypeId == UiaIds.ButtonType).ToList();
        if (buttons.Exists(b => string.IsNullOrWhiteSpace(b.Name))) return null;
        return buttons.Count == 1 ? buttons[0].Name : null;
    }
}
