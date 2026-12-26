using System.Text.RegularExpressions;

namespace Truestep.Record.Browser;

/// <summary>
/// DOM ids as element identifiers: kept only when they look hand-written. Chromium exposes the DOM id as the UI
/// Automation AutomationId, so the same rule applies to UIA elements of chrome.exe / msedge.exe
/// (<c>o48213</c>, <c>row-3f2b8c1e</c>, <c>:r5:</c> are record keys or framework ids, not identifiers). The same rule as
/// browser-extension/src/describe.ts <c>stableId</c> (tested with shared cases).
/// </summary>
public static partial class DomIds
{
    /// <summary>Browsers whose UI Automation AutomationIds are DOM ids.</summary>
    public static readonly IReadOnlySet<string> ChromiumExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome.exe", "msedge.exe" };

    public static bool IsChromium(string? exe) => exe != null && ChromiumExes.Contains(exe);

    /// <summary>The id when it looks stable, else null: no runs of 3+ digits, no long hex with digits, no
    /// framework-generated prefixes, no ':' , at most 64 characters.</summary>
    public static string? Stable(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return null;
        if (Digits().IsMatch(id)) return null;
        if (Hex().IsMatch(id) && id.Any(char.IsAsciiDigit)) return null;
        if (Generated().IsMatch(id)) return null;
        if (id.Contains(':')) return null;
        return id;
    }

    [GeneratedRegex("[0-9]{3,}")]
    private static partial Regex Digits();

    [GeneratedRegex("[0-9a-f]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    [GeneratedRegex("^(:r|:R|ember|ext-gen|ext-comp|mui-|rc[-_]|react-|radix-|headlessui-|yui_|gwt-|j_id|jsf_|ng-)", RegexOptions.IgnoreCase)]
    private static partial Regex Generated();
}
