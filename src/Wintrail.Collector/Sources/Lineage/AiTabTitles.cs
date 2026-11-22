using System.Text.RegularExpressions;

namespace Wintrail.Collector.Sources.Lineage;

/// <summary>
/// The raw titles of AI-chat tabs as the browser extension reported them (tab_activate / navigate / title_change on an
/// AI chat site), kept <b>in memory only</b> — never written — so the desktop events of a browser window showing such a
/// tab can be recognised by their title (which is the conversation's title) and recorded with the site's name instead.
/// At most <see cref="MaxPerBrowser"/> per browser, for <see cref="MaxAge"/>; all dropped when the extension
/// disconnects. Thread-safe (the browser source adds, the privacy filter reads).
/// </summary>
public sealed partial class AiTabTitles(Func<DateTimeOffset>? clock = null)
{
    public const int MaxPerBrowser = 50;
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    private readonly Func<DateTimeOffset> _clock = clock ?? (static () => DateTimeOffset.Now);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<(string title, string site, DateTimeOffset at)>> _byBrowser = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A title of an AI chat tab of <paramref name="browserExe"/>, and the site's name ("ChatGPT").</summary>
    public void Add(string browserExe, string title, string siteName)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        lock (_lock)
        {
            if (!_byBrowser.TryGetValue(exe, out var list)) _byBrowser[exe] = list = [];
            var canonical = Canonical(title);
            list.RemoveAll(x => x.title == canonical);
            list.Add((canonical, siteName, _clock()));
            if (list.Count > MaxPerBrowser) list.RemoveAt(0);
        }
    }

    /// <summary>The extension disconnected: nothing it reported is kept.</summary>
    public void Clear() { lock (_lock) _byBrowser.Clear(); }

    /// <summary>The site's name when <paramref name="windowTitle"/> (a desktop title of a <paramref name="browserExe"/>
    /// window) shows a known AI chat tab: the title without the browser's suffix equals or starts with a known tab
    /// title. Null otherwise.</summary>
    public string? SiteOf(string? browserExe, string? windowTitle)
    {
        if (browserExe == null || string.IsNullOrWhiteSpace(windowTitle)) return null;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        var candidates = Stripped(windowTitle).Select(Canonical).ToList();
        lock (_lock)
        {
            if (!_byBrowser.TryGetValue(exe, out var list)) return null;
            var now = _clock();
            list.RemoveAll(x => now - x.at > MaxAge);
            foreach (var (title, site, _) in list.AsEnumerable().Reverse())
                if (candidates.Any(c => c == title || c.StartsWith(title, StringComparison.Ordinal))) return site;
        }
        return null;
    }

    /// <summary>Titles shorter than this replace only a whole label, or a label's start followed by " - " or " and "
    /// (window titles, the browser's own panes): a short title ("見積") would otherwise eat into unrelated names.</summary>
    public const int MinSubstringLength = 4;

    /// <summary>
    /// <paramref name="label"/> (a desktop name or title of a <paramref name="browserExe"/> window, already redacted as a
    /// label) with every known AI chat tab title in it replaced by the site's name: the browser shows the conversation's
    /// title in places other than the window title — the tab strip, the root pane ("… - Microsoft Edge"), tooltips — and
    /// in every window, not only the one showing the tab. Compared in the <see cref="Canonical"/> form (whitespace
    /// collapsed); the label is returned unchanged when no title is in it.
    /// </summary>
    public string Scrub(string? browserExe, string label)
    {
        if (browserExe == null || string.IsNullOrEmpty(label)) return label;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        var text = Whitespace().Replace(label, " ");
        bool changed = false;
        lock (_lock)
        {
            if (!_byBrowser.TryGetValue(exe, out var list)) return label;
            var now = _clock();
            list.RemoveAll(x => now - x.at > MaxAge);
            // longer titles first: one that contains another is replaced as a whole
            foreach (var (title, site, _) in list.OrderByDescending(x => x.title.Length))
            {
                if (title.Length == 0 || title == site) continue;
                if (title.Length >= MinSubstringLength)
                {
                    if (text.Contains(title, StringComparison.Ordinal)) { text = text.Replace(title, site, StringComparison.Ordinal); changed = true; }
                }
                else if (text == title || text.StartsWith(title + " - ", StringComparison.Ordinal) || text.StartsWith(title + " and ", StringComparison.Ordinal))
                {
                    text = site + text[title.Length..];
                    changed = true;
                }
            }
        }
        return changed ? text : label;
    }

    /// <summary>Maximum length compared (the label cap of the extension and the recorder).</summary>
    public const int MaxCompared = 200;

    /// <summary>The form both sides are compared in: whitespace collapsed, then the label redaction the extension and
    /// the recorder apply (e-mail addresses → [email], runs of 7+ digits → [number]), cut to <see cref="MaxCompared"/>
    /// characters (a "…" the cap added is dropped). So a title the extension already redacted matches the desktop
    /// window's raw title.</summary>
    public static string Canonical(string title)
    {
        var t = Whitespace().Replace(title, " ").Trim();
        if (t.EndsWith('…')) t = t[..^1];
        t = Pipeline.PrivacyFilter.Redact(t);
        return t.Length <= MaxCompared ? t : t[..MaxCompared];
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>A browser window title without the browser's suffix: " - Google Chrome", " - Microsoft Edge" (also with a
    /// zero-width space), a profile name before it (" - Personal - Microsoft Edge": both with and without the last
    /// segment are returned), and Edge's " and N more pages" / " 他 N ページ".</summary>
    public static IReadOnlyList<string> Stripped(string windowTitle)
    {
        var t = windowTitle.Trim();
        var m = BrowserSuffix().Match(t);
        if (!m.Success) return [t];
        var raw = m.Groups["rest"].Value;
        var list = new List<string> { MorePages().Replace(raw, "").Trim() };
        int dash = raw.LastIndexOf(" - ", StringComparison.Ordinal);
        // a profile name before the browser's (Edge: "T and 1 more page - Profile 1 - Microsoft Edge")
        if (dash > 0) list.Add(MorePages().Replace(raw[..dash], "").Trim());
        return list;
    }

    [GeneratedRegex(@"^(?<rest>.*?)\s+[-–—]\s+(Microsoft​?\s?Edge|Google Chrome|Chromium|Brave|Opera|Vivaldi|Mozilla Firefox|Arc)$")]
    private static partial Regex BrowserSuffix();

    [GeneratedRegex(@"\s*(and \d+ more pages?|他 ?\d+ ?(個の)?ページ|、他 ?\d+ ?ページ|とその他 ?\d+ ?ページ)\s*$")]
    private static partial Regex MorePages();
}
