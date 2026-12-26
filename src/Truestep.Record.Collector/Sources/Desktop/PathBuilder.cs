using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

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

    /// <summary>The window class of Chromium's render widget host: the native window that holds a page's web content.</summary>
    public const string RenderWidgetHostClass = "Chrome_RenderWidgetHostHWND";

    /// <summary>
    /// As <see cref="Build(IReadOnlyList{AncestorFact}, long)"/>; in a web browser (<paramref name="browser"/>) the path of
    /// web content is rebased onto its page. The page's root is recognised precisely (<see cref="IsPageRoot"/>: the
    /// Document under or of Chromium's render widget host window, or Chromium's root web area — whatever browser panes
    /// wrap it), the outermost one below the window. The steps start below it (<paramref name="web"/> set), so they read like the
    /// browser probe's page-relative paths; the Document itself has the empty path. Another Document between the
    /// element and that root (an iframe, an embedded PDF viewer) stays a step of the path and marks the element
    /// <see cref="WebRoot.InFrame"/>. Without such a root (browser UI: address bar, tab strip, menus; anything not
    /// certain) the path stays window-relative and <paramref name="web"/> is null. Which tab, DevTools or side panel the
    /// widget belongs to is decided later by the document's name (<see cref="WebRoot.Name"/>, the page title).
    /// </summary>
    public static IReadOnlyList<PathStepInfo>? Build(IReadOnlyList<AncestorFact> chainUp, long topLevelHwnd, bool browser, out WebRoot? web)
    {
        web = null;
        int top = -1;
        for (int i = 0; i < chainUp.Count; i++)
            if (chainUp[i].NativeHwnd == topLevelHwnd && topLevelHwnd != 0) { top = i; break; }
        if (top < 0) return null;
        int root = top;
        if (browser)
            // the outermost page root below the window: an iframe's document (also a root web area) stays a step
            for (int i = top - 1; i >= 0; i--)
                if (IsPageRoot(chainUp, i))
                {
                    root = i;
                    bool inFrame = false;
                    for (int k = 0; k < i; k++) inFrame |= chainUp[k].ControlTypeId == UiaIds.DocumentType;
                    web = new WebRoot(inFrame, Blank(chainUp[i].Name));
                    break;
                }
        var steps = new List<PathStepInfo>(root);
        bool popup = false;
        for (int i = root - 1; i >= 0; i--)
        {
            var a = chainUp[i];
            // a browser's address-bar dropdown: no names from its rows down (history, open tabs, typed text)
            popup |= browser && PrivacyFilter.IsOmniboxPopupClass(a.ClassName);
            var name = popup || ValuePolicy.NameIsValue(a.ControlTypeId, a.HasValue) ? null : Blank(a.Name);
            steps.Add(new PathStepInfo(UiaIds.ControlTypeName(a.ControlTypeId), Blank(a.AutomationId), name, Blank(a.ClassName),
                a.Index is >= 1 ? a.Index : null));
        }
        return steps;
    }

    /// <summary>Chromium's AutomationId of a page's top-level document (Edge 158: the document reached through the
    /// browser's view tree, without the render widget host window above it).</summary>
    public const string RootWebAreaId = "RootWebArea";

    /// <summary>
    /// <c>chainUp[i]</c> is the top-level document of what a Chromium render widget shows — whichever way UI Automation
    /// reached it: (a) a Document whose parent is the render widget host window (<see cref="RenderWidgetHostClass"/>,
    /// with a window handle; older Chromium), (b) a Document that is that window itself (its class, with a window handle:
    /// Edge 158, events raised on the window's own provider), or (c) a Document with Chromium's root web area
    /// AutomationId (<see cref="RootWebAreaId"/>; Edge 158 hit-testing reaches it through BrowserRootView › … › View
    /// wrapper panes without a window handle). A page cannot fake (a) or (b) (class names of web content have no window
    /// handle); an element id "RootWebArea" on a role=document region is never the outermost match, as the page's own
    /// root is above it.
    /// </summary>
    private static bool IsPageRoot(IReadOnlyList<AncestorFact> chainUp, int i)
    {
        var a = chainUp[i];
        if (a.ControlTypeId != UiaIds.DocumentType) return false;
        if (a.NativeHwnd != 0 && a.ClassName == RenderWidgetHostClass) return true;
        if (i + 1 < chainUp.Count && chainUp[i + 1].NativeHwnd != 0 && chainUp[i + 1].ClassName == RenderWidgetHostClass) return true;
        return a.AutomationId == RootWebAreaId;
    }

    /// <summary>The first window handle in a chain from an element upwards (0 = none): the element's own window for
    /// windowless elements (NetUI controls in Office dialogs, WPF controls).</summary>
    public static long FirstWindowHandle(IEnumerable<long> nativeHandlesUp) => nativeHandlesUp.FirstOrDefault(h => h != 0);

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
}

/// <summary>The page an element of web content lives in: inside an iframe of it or not, and the page's name (its title;
/// compared with the browser tab's title, never written).</summary>
public sealed record WebRoot(bool InFrame, string? Name);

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
