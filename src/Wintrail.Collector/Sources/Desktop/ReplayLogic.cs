using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop;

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
        return ReplayFacts.Target(enabled, info.IsOffscreen ?? false, info.HasValue ? info.IsReadOnly : null, patterns);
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

    public static JsonObject Payload(BusyChange c)
    {
        var o = new JsonObject { ["kind"] = "Busy", ["cursor"] = c.Cursor };
        if (c.DurationMs is { } ms) o["durationMs"] = ms;
        return o;
    }
}

/// <summary>
/// W5 facts about a standard dialog (<c>#32770</c>), from queries that change nothing: the message box icon (the icon
/// static control's icon, <c>STM_GETICON</c>, compared with the system's shared icons) and the default button
/// (<c>DM_GETDEFID</c> → the control id → its text). Pure parts.
/// </summary>
public static class DialogFacts
{
    public const uint DM_GETDEFID = 0x0400, STM_GETICON = 0x0171;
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
}
