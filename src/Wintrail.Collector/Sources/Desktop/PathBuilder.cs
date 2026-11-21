using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop;

/// <summary>One ancestor (or the element itself) as seen while navigating to the parent: control type, ids, and the
/// 1-based index among same-type siblings when the caller knows it.</summary>
public readonly record struct AncestorFact(int ControlTypeId, string? AutomationId, string? Name, string? ClassName, long NativeHwnd, int? Index = null);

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
    /// (null). Empty strings count as absent; an index below 1 is dropped.
    /// </summary>
    public static IReadOnlyList<PathStepInfo>? Build(IReadOnlyList<AncestorFact> chainUp, long topLevelHwnd)
    {
        int top = -1;
        for (int i = 0; i < chainUp.Count; i++)
            if (chainUp[i].NativeHwnd == topLevelHwnd && topLevelHwnd != 0) { top = i; break; }
        if (top < 0) return null;
        var steps = new List<PathStepInfo>(top);
        for (int i = top - 1; i >= 0; i--)
        {
            var a = chainUp[i];
            steps.Add(new PathStepInfo(UiaIds.ControlTypeName(a.ControlTypeId), Blank(a.AutomationId), Blank(a.Name), Blank(a.ClassName),
                a.Index is >= 1 ? a.Index : null));
        }
        return steps;
    }

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
