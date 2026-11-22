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

    /// <summary>A browser's profile name ("Profile 1", "Work") learned from direct evidence (a fused click; see
    /// <c>ElementAliases.ProfileLearned</c>): " - &lt;profile&gt; - Microsoft Edge" in a title of that browser is read
    /// as a profile, not as part of the page's title. Kept like the titles (in memory, per browser, bounded).</summary>
    public void NoteProfile(string browserExe, string profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        lock (_lock)
        {
            if (!_profiles.TryGetValue(exe, out var set)) _profiles[exe] = set = new HashSet<string>(StringComparer.Ordinal);
            if (set.Count < 16) set.Add(Canonical(profile)); // compared redacted: labels reach Scrub redacted
        }
    }

    private readonly Dictionary<string, HashSet<string>> _profiles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A window-title segment that is a profile's name: one learned for the browser, or one of the names
    /// Chromium gives profiles itself ("Profile 1", "Person 2", "Default", "Personal", "Work", their Japanese forms).
    /// Any other segment is part of the page's title ("受注管理 - 受注一覧 - Microsoft Edge" is the page
    /// "受注管理 - 受注一覧", not "受注管理" in a profile "受注一覧"). Caller holds the lock.</summary>
    private bool IsProfile(string exe, string segment) =>
        _profiles.TryGetValue(exe, out var set) && set.Contains(Canonical(segment)) || DefaultProfile().IsMatch(segment);

    [GeneratedRegex(@"^(?:(?:Profile|Person|プロファイル|ユーザー) ?[0-9]{1,3}|Default|Personal|Work|Guest|個人|職場|仕事|ゲスト|\[?InPrivate\]?|InPrivate browsing)$")]
    private static partial Regex DefaultProfile();

    /// <summary>The ways <paramref name="text"/> (whitespace collapsed) can show a page title, as (title part, the
    /// rest after it): the whole text; before a browser suffix (" - Microsoft Edge", after " and N more pages", after
    /// a profile's name — <see cref="IsProfile"/>); before tab-strip states (" - Audio playing", " - Part of group …").
    /// Caller holds the lock.</summary>
    private List<(string head, string tail)> Readings(string exe, string text, bool lenient = false)
    {
        // with a tail first: a long title compares by its first 200 characters, which the whole text matches as well
        var list = new List<(string, string)>();
        var m = BrowserSuffix().Match(text);
        if (m.Success)
        {
            var rest = m.Groups["rest"].Value;
            var head = MorePages().Replace(rest, "");
            list.Add((head, text[head.Length..]));
            int dash = rest.LastIndexOf(" - ", StringComparison.Ordinal);
            var segment = dash > 0 ? rest[(dash + 3)..].Trim() : "";
            if (dash > 0 && (IsProfile(exe, segment) || lenient && segment.Length is > 0 and <= 64))
            {
                var headB = MorePages().Replace(rest[..dash], "");
                list.Add((headB, text[headB.Length..]));
            }
            // tab states before the suffix ("… - Audio playing - Taro - Microsoft Edge")
            foreach (var (h, _) in list.ToList())
                if (TabStates().Match(h) is { Success: true } ts) list.Add((ts.Groups["head"].Value, text[ts.Groups["head"].Length..]));
        }
        var t = TabStates().Match(text);
        if (t.Success) list.Add((t.Groups["head"].Value, t.Groups["tail"].Value));
        list.Add((text, ""));
        return list;
    }

    /// <summary>The site's name when <paramref name="windowTitle"/> (a desktop title of a <paramref name="browserExe"/>
    /// window) shows a known AI chat tab: the title without the browser's suffix (<see cref="Readings"/>) equals a known
    /// tab title, both in the <see cref="Canonical"/> form (so titles longer than <see cref="MaxCompared"/> compare by
    /// their first 200 characters). A title that merely starts with a known one ("受注管理メニュー" for "受注管理") is
    /// another page. Null otherwise.</summary>
    public string? SiteOf(string? browserExe, string? windowTitle)
    {
        if (browserExe == null || string.IsNullOrWhiteSpace(windowTitle)) return null;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        var text = Collapse(windowTitle).Trim();
        lock (_lock)
        {
            if (!_byBrowser.TryGetValue(exe, out var list)) return null;
            var now = _clock();
            list.RemoveAll(x => now - x.at > MaxAge);
            if (list.Count == 0) return null;
            var candidates = Readings(exe, text).Select(r => Canonical(r.head)).ToList();
            foreach (var (title, site, _) in list.AsEnumerable().Reverse())
                if (candidates.Contains(title)) return site;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="label"/> (a desktop name or title of a <paramref name="browserExe"/> window, already redacted as a
    /// label) with a known AI chat tab title replaced by the site's name where the browser shows the conversation's
    /// title outside the window title: the tab strip's item (the whole name, or before tab states such as
    /// " - Audio playing"), the root pane and other windows' titles ("&lt;title&gt; - Microsoft Edge", also with
    /// " and N more pages", tab states, and any one segment before the browser's name read as a profile — a custom
    /// profile must not leak the title, so "受注管理 - 受注一覧 - Microsoft Edge" becomes "ChatGPT - 受注一覧 - …").
    /// Never a part of another name ("受注一覧 - 受注管理 - Microsoft Edge", "受注管理メニュー" stay for the title
    /// "受注管理"). Compared in the <see cref="Canonical"/> form (long titles by their first 200 characters); the label
    /// is returned unchanged when it does not show a known title.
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
            if (list.Count == 0) return label;
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (title, site, _) in list) if (title.Length > 0 && title != site) titles[title] = site;
            // lenient: any one segment before the browser's name may be a profile ("… - Taro - Microsoft Edge" before a
            // fused click taught "Taro"): replacing a page title that only starts with an AI tab's title is the safer error
            foreach (var (head, tail) in Readings(exe, text, lenient: true))
                if (titles.TryGetValue(Canonical(head), out var site)) return site + tail;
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

    [GeneratedRegex(@"^(?<rest>.*?)\s+[-–—]\s+(Microsoft​?\s?Edge|Google Chrome|Chromium|Brave|Opera|Vivaldi|Mozilla Firefox(?: Private Browsing)?|Arc)$")]
    private static partial Regex BrowserSuffix();

    /// <summary>States Chromium appends to a tab's accessible name in the tab strip.</summary>
    [GeneratedRegex(@"^(?<head>.+?)(?<tail>(?: - (?:Audio playing|Audio muted|Sleeping|Media recording|Recording|Tab capture|Desktop capture|Sharing screen|Paused|Pinned|Crashed|Network error|Unresponsive|Bluetooth device connected|USB device connected|Serial port connected|HID device connected|VR presenting|Part of group (?:(?! - ).){0,64}|Memory usage - [0-9.,]+ ?[KMGT]?B))+)$")]
    private static partial Regex TabStates();

    [GeneratedRegex(@"\s*(and \d+ more pages?|他 ?\d+ ?(個の)?ページ|、他 ?\d+ ?ページ|とその他 ?\d+ ?ページ)\s*$")]
    private static partial Regex MorePages();
}
