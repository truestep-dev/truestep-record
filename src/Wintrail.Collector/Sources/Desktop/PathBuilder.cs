using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop;

/// <summary>One ancestor (or the element itself) as seen while navigating to the parent: control type, ids, whether it
/// has a value pattern, and the 1-based index among same-type siblings when the caller knows it.</summary>
public readonly record struct AncestorFact(int ControlTypeId, string? AutomationId, string? Name, string? ClassName, long NativeHwnd, int? Index = null, bool HasValue = false);

/// <summary>
/// Element paths (schema <c>PathStep</c> list / <c>subject.path</c>): from the element up to, but not including, the
/// top-level window. Built from a parent chain gathered with element-scope cache requests only (no subtree walks, no
/// sibling enumeration on the event path, so steps carry an index only when the caller supplies one).
/// </summary>
public static class PathBuilder
{
    /// <summary>
    /// <paramref name="chainUp"/>: the element first, then its parent, grandparent… The chain must reach the top-level
    /// window (an entry whose <c>NativeHwnd</c> equals <paramref name="topLevelHwnd"/>), otherwise the path is unknown
    /// (null). Empty strings count as absent; an index below 1 is dropped. The name of an edit, a document or an element
    /// with a value pattern may be its content (<see cref="ValuePolicy.NameIsValue(int, bool)"/>): such steps never carry
    /// a name (they keep their AutomationId or index, else no predicate).
    /// </summary>
    public static IReadOnlyList<PathStepInfo>? Build(IReadOnlyList<AncestorFact> chainUp, long topLevelHwnd) => Build(chainUp, topLevelHwnd, false, out _);

    /// <summary>
    /// As <see cref="Build(IReadOnlyList{AncestorFact}, long)"/>; in a web browser (<paramref name="browser"/>) the path of
    /// web content is rebased onto the page: when the chain passes a Document element (Chromium's web content root, the
    /// page) below the top-level window, the steps start below the innermost such Document (<paramref name="webContent"/>
    /// = true), so they read like the browser probe's page-relative paths. An element that is the Document itself has
    /// the empty path. Browser UI (address bar, tab strip) has no Document above it and stays window-relative.
    /// </summary>
    public static IReadOnlyList<PathStepInfo>? Build(IReadOnlyList<AncestorFact> chainUp, long topLevelHwnd, bool browser, out bool webContent)
    {
        webContent = false;
        int top = -1;
        for (int i = 0; i < chainUp.Count; i++)
            if (chainUp[i].NativeHwnd == topLevelHwnd && topLevelHwnd != 0) { top = i; break; }
        if (top < 0) return null;
        int root = top;
        if (browser)
            for (int i = 0; i < top; i++)
                if (chainUp[i].ControlTypeId == UiaIds.DocumentType) { root = i; webContent = true; break; }
        var steps = new List<PathStepInfo>(root);
        for (int i = root - 1; i >= 0; i--)
        {
            var a = chainUp[i];
            var name = ValuePolicy.NameIsValue(a.ControlTypeId, a.HasValue) ? null : Blank(a.Name);
            steps.Add(new PathStepInfo(UiaIds.ControlTypeName(a.ControlTypeId), Blank(a.AutomationId), name, Blank(a.ClassName),
                a.Index is >= 1 ? a.Index : null));
        }
        return steps;
    }

    /// <summary>The first window handle in a chain from an element upwards (0 = none): the element's own window for
    /// windowless elements (NetUI controls in Office dialogs, WPF controls).</summary>
    public static long FirstWindowHandle(IEnumerable<long> nativeHandlesUp) => nativeHandlesUp.FirstOrDefault(h => h != 0);

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
}

/// <summary>
/// The element a click is about. ElementFromPoint returns the innermost element (the Text inside a Button), but the
/// effect (invoke, toggle, selection, expand) is raised by the control. Walk up at most <see cref="MaxUp"/> parents to
/// the nearest element that supports Invoke / Toggle / SelectionItem / ExpandCollapse, never past the top-level window;
/// if there is none, keep the element under the pointer.
/// </summary>
public static class ClickTarget
{
    public const int MaxUp = 5;

    /// <param name="chainUp">the element under the pointer first, then its parents (as far as they were fetched).</param>
    /// <returns>Index into <paramref name="chainUp"/> of the element to report.</returns>
    public static int Pick(IReadOnlyList<(bool actionable, bool topLevel)> chainUp)
    {
        for (int i = 0; i < chainUp.Count && i <= MaxUp; i++)
        {
            if (chainUp[i].topLevel) break;
            if (chainUp[i].actionable) return i;
        }
        return 0;
    }
}
