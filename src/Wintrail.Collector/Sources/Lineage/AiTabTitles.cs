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
    /// window) shows a known AI chat tab: the title without the browser's suffix equals a known tab title (both in the
    /// <see cref="Canonical"/> form, so titles longer than <see cref="MaxCompared"/> compare by their first 200
    /// characters). A title that merely starts with a known one ("受注管理メニュー" for "受注管理") is another page.
    /// Null otherwise.</summary>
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
                if (candidates.Contains(title)) return site;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="label"/> (a desktop name or title of a <paramref name="browserExe"/> window, already redacted as a
    /// label) with a known AI chat tab title replaced by the site's name where the browser shows the conversation's
    /// title outside the window title: the tab strip's item (the whole name), the root pane and other windows' titles
    /// ("&lt;title&gt; - Microsoft Edge", also with " and N more pages" and a profile's name). Only a whole name, or a
    /// name that is the title followed by such a browser suffix, is replaced — never a part of another name
    /// ("受注一覧 - 受注管理 - Microsoft Edge" and "受注管理メニュー" stay for the title "受注管理"). Compared in the
    /// <see cref="Canonical"/> form; the label is returned unchanged when it does not show a known title.
    /// </summary>
    public string Scrub(string? browserExe, string label)
    {
        if (browserExe == null || string.IsNullOrEmpty(label)) return label;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        var text = Collapse(label).Trim();
        lock (_lock)
        {
            if (!_byBrowser.TryGetValue(exe, out var list)) return label;
            var now = _clock();
            list.RemoveAll(x => now - x.at > MaxAge);
            // longer titles first: "見積 - 確認" before "見積"
            foreach (var (title, site, _) in list.OrderByDescending(x => x.title.Length))
            {
                if (title.Length == 0 || title == site) continue;
                if (text == title) return site;
                if (text.StartsWith(title, StringComparison.Ordinal) && BrowserTail().IsMatch(text[title.Length..])) return site + text[title.Length..];
            }
        }
        return label;
    }

    /// <summary>Maximum length compared (the label cap of the extension and the recorder).</summary>
    public const int MaxCompared = 200;

    /// <summary>The form both sides are compared in: whitespace collapsed (the reducers' explicit whitespace list), a
    /// "…" a cap added dropped, the label redaction the extension and the recorder apply (URLs, e-mail addresses → [email],
    /// runs of 7+ digits → [number]), whitespace collapsed again, cut to <see cref="MaxCompared"/> characters and
    /// trimmed. The extension redacts before it collapses and caps; collapsing on both sides before and after the
    /// redaction and cutting after it make a title the extension already redacted (or capped) equal the desktop window's
    /// raw title.</summary>
    public static string Canonical(string title)
    {
        var t = Collapse(title).Trim();
        if (t.EndsWith('\u2026')) t = t[..^1].TrimEnd();
        t = Collapse(Pipeline.PrivacyFilter.Redact(t)).Trim();
        return t.Length <= MaxCompared ? t : t[..MaxCompared].TrimEnd();
    }

    /// <summary>Runs of whitespace (<see cref="Wintrail.Browser.UrlReducer.IsSpace"/>) as one space.</summary>
    private static string Collapse(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        bool space = false;
        foreach (var c in s)
        {
            if (Wintrail.Browser.UrlReducer.IsSpace(c)) { if (!space) sb.Append(' '); space = true; }
            else { sb.Append(c); space = false; }
        }
        return sb.ToString();
    }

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

    /// <summary>What a browser appends to a page title in its window title and root pane: optionally the other pages of
    /// a tab group, optionally a profile's name (one segment), then the browser's name.</summary>
    [GeneratedRegex(@"^(?: and [0-9]+ more pages?|、?他 ?[0-9]+ ?(?:個の)?ページ|とその他 ?[0-9]+ ?ページ)?(?: - (?:(?! - )[^\r\n]){1,64})? - (?:Microsoft\u200b? ?Edge|Google Chrome|Chromium|Brave|Opera|Vivaldi|Mozilla Firefox|Arc)$")]
    private static partial Regex BrowserTail();

    [GeneratedRegex(@"\s*(and \d+ more pages?|他 ?\d+ ?(個の)?ページ|、他 ?\d+ ?ページ|とその他 ?\d+ ?ページ)\s*$")]
    private static partial Regex MorePages();
}
