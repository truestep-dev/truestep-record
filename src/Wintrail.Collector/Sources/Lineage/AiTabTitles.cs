using System.Text.RegularExpressions;

namespace Wintrail.Collector.Sources.Lineage;

/// <summary>
/// What the browser extension reported about page titles, kept <b>in memory only</b> — never written:
/// <list type="bullet">
/// <item>the raw titles of AI-chat tabs (tab_activate / navigate / title_change on an AI chat site), so the desktop
/// events of a browser window showing such a tab can be recognised by their title (the conversation's title) and
/// recorded with the site's name instead (<see cref="SiteOf"/>, <see cref="Scrub"/>); at most
/// <see cref="MaxPerBrowser"/> per browser;</item>
/// <item>the titles of every page it reported, so a desktop event whose window title the extension has not reported
/// yet can wait for it (<see cref="AwaitsTitle"/>); at most <see cref="MaxPagesPerBrowser"/> per browser.</item>
/// </list>
/// Each for <see cref="MaxAge"/>; all dropped when the extension disconnects. Thread-safe (the browser source adds,
/// the pipeline and the privacy filter read).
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
            _known = null;
        }
    }

    /// <summary>The extension disconnected: nothing it reported is kept.</summary>
    public void Clear() { lock (_lock) { _byBrowser.Clear(); _pages.Clear(); _noticed.Clear(); _timedOut.Clear(); _heads.Clear(); _known = null; } }

    /// <summary>At most this many page titles (of any site) are kept per browser for <see cref="AwaitsTitle"/>.</summary>
    public const int MaxPagesPerBrowser = 200;

    /// <summary>A window whose wait ended without the title being reported does not wait again for this long (a page the
    /// extension never reports, whose title keeps changing, delays the recording once per window).</summary>
    public static readonly TimeSpan NoWaitAfterTimeout = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, List<(string title, DateTimeOffset at)>> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string exe, string window, string title), DateTimeOffset> _noticed = [];
    private readonly Dictionary<(string exe, string window), DateTimeOffset> _timedOut = [];
    /// <summary>Per raw window title: its strict readings in the canonical form (cached: the wait is asked about the
    /// same title on every flush while it waits).</summary>
    private readonly Dictionary<(string exe, string text), string[]> _heads = [];
    /// <summary>Every reported title (pages and AI tabs) per browser, canonical; rebuilt only after a change.</summary>
    private Dictionary<string, HashSet<string>>? _known;

    /// <summary>A page title of any site the extension reported for <paramref name="browserExe"/> (navigate /
    /// tab_activate / title_change). See <see cref="AwaitsTitle"/>.</summary>
    public void NotePage(string browserExe, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        lock (_lock)
        {
            if (!_pages.TryGetValue(exe, out var list)) _pages[exe] = list = [];
            var canonical = Canonical(title);
            list.RemoveAll(x => x.title == canonical);
            list.Add((canonical, _clock()));
            if (list.Count > MaxPagesPerBrowser) list.RemoveAt(0);
            _known = null;
        }
    }

    /// <summary>
    /// True while a desktop event of a <paramref name="browserExe"/> window (<paramref name="window"/>: its ref, or ""
    /// when unknown) should wait for the extension: the window title shows a page title the extension has not reported
    /// — no <b>strict</b> reading of it (<see cref="Readings"/> without the lenient profile segment) equals a reported
    /// title exactly — and that title was first asked about in this window less than <paramref name="wait"/> ago. The
    /// extension reports a title a page sets about 1.3 s after the window shows it (debounced 1 s, then batched), and a
    /// desktop source may read the title late: without the wait an AI chat's new title would be written before it is
    /// known to be one. A wait that ends without the report (a page the extension never reports, such as a site that
    /// is not allowed or the browser's own pages) means no wait for that window for <see cref="NoWaitAfterTimeout"/>.
    /// A title a page showed for less than the debounce is never reported (only the title after it is), so it is not
    /// recognised.
    /// </summary>
    public bool AwaitsTitle(string? browserExe, string? window, string? windowTitle, TimeSpan wait)
    {
        if (browserExe == null || string.IsNullOrWhiteSpace(windowTitle)) return false;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        window ??= "";
        lock (_lock)
        {
            var now = _clock();
            var known = Known(exe, now);
            foreach (var head in HeadsOf(exe, windowTitle))
                if (known.Contains(head)) return false;
            if (_timedOut.TryGetValue((exe, window), out var last) && now - last < NoWaitAfterTimeout) return false;
            var key = (exe, window, Canonical(Collapse(windowTitle).Trim()));
            if (!_noticed.TryGetValue(key, out var first))
            {
                if (_noticed.Count >= 1000) _noticed.Clear();
                _noticed[key] = first = now;
            }
            if (now - first < wait) return true;
            if (_timedOut.Count >= 1000) _timedOut.Clear();
            _timedOut[(exe, window)] = now;
            return false;
        }
    }

    /// <summary>The window title shows a page title the extension reported (a strict reading equals one exactly; see
    /// <see cref="AwaitsTitle"/>). No side effects.</summary>
    public bool IsReported(string? browserExe, string? windowTitle)
    {
        if (browserExe == null || string.IsNullOrWhiteSpace(windowTitle)) return false;
        var exe = Path.GetFileName(browserExe.Replace('\\', '/'));
        lock (_lock)
        {
            var known = Known(exe, _clock());
            foreach (var head in HeadsOf(exe, windowTitle))
                if (known.Contains(head)) return true;
            return false;
        }
    }

    /// <summary>The text is a browser window title: it ends with a browser's name (" - Microsoft Edge", " - Google
    /// Chrome", …).</summary>
    public static bool HasBrowserSuffix(string? text) => text != null && BrowserSuffix().IsMatch(Collapse(text).Trim());

    /// <summary>The canonical strict readings of a window title (cached, bounded). Caller holds the lock.</summary>
    private string[] HeadsOf(string exe, string windowTitle)
    {
        if (_heads.TryGetValue((exe, windowTitle), out var heads)) return heads;
        heads = Readings(exe, Collapse(windowTitle).Trim()).Select(r => Canonical(r.head)).Distinct().ToArray();
        if (_heads.Count >= 512) _heads.Clear();
        return _heads[(exe, windowTitle)] = heads;
    }

    /// <summary>Every title reported for a browser, canonical (rebuilt after a change, and once a minute for the
    /// age limit). Caller holds the lock.</summary>
    private HashSet<string> Known(string exe, DateTimeOffset now)
    {
        if (_known == null || now - _knownAt > TimeSpan.FromMinutes(1))
        {
            _known = new(StringComparer.OrdinalIgnoreCase);
            _knownAt = now;
            foreach (var (e, pages) in _pages)
            {
                pages.RemoveAll(x => now - x.at > MaxAge);
                if (!_known.TryGetValue(e, out var set)) _known[e] = set = new(StringComparer.Ordinal);
                foreach (var p in pages) set.Add(p.title);
            }
            foreach (var (e, ai) in _byBrowser)
            {
                if (!_known.TryGetValue(e, out var set)) _known[e] = set = new(StringComparer.Ordinal);
                foreach (var x in ai) set.Add(x.title);
            }
        }
        return _known.TryGetValue(exe, out var s) ? s : [];
    }

    private DateTimeOffset _knownAt;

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
            if (set.Count < 16 && set.Add(Canonical(profile))) _heads.Clear(); // compared redacted: labels reach Scrub redacted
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
    /// rest after it): before a browser suffix (" - Microsoft Edge"), then in any order without Edge's
    /// " and N more pages" / "、他 N ページ", without tab-strip states (" - Audio playing", " - Part of group …"), and —
    /// right before the browser's name only — without a profile's name (<see cref="IsProfile"/>; any one segment when
    /// <paramref name="lenient"/>): "T and 1 more page - Profile 1 - Microsoft Edge", "T - Audio playing and 2 more
    /// pages - Microsoft Edge", "T、他 1 ページ - Audio playing - 個人 - Microsoft Edge" all read "T". Also the text
    /// without tab states (a tab-strip item), and the whole text, last. Longer readings first. Caller holds the lock.</summary>
    private List<(string head, string tail)> Readings(string exe, string text, bool lenient = false)
    {
        var heads = new List<string>();
        var seen = new HashSet<(string, bool)>();
        var queue = new Queue<(string h, bool profileNext)>();
        void Enqueue(string h, bool profileNext)
        {
            h = h.TrimEnd();
            if (h.Length > 0 && h.Length <= text.Length && seen.Add((h, profileNext))) queue.Enqueue((h, profileNext));
        }
        var m = BrowserSuffix().Match(text);
        if (m.Success) Enqueue(m.Groups["rest"].Value, true);
        Enqueue(text, false);
        while (queue.Count > 0 && seen.Count < 32)
        {
            var (h, profileNext) = queue.Dequeue();
            if (h != text && !heads.Contains(h)) heads.Add(h);
            if (MorePages().Match(h) is { Success: true } more) Enqueue(h[..more.Index], false);
            if (TabStates().Match(h) is { Success: true } ts) Enqueue(ts.Groups["head"].Value, false);
            if (!profileNext) continue;
            int dash = h.LastIndexOf(" - ", StringComparison.Ordinal);
            var segment = dash > 0 ? h[(dash + 3)..].Trim() : "";
            if (dash > 0 && (IsProfile(exe, segment) || lenient && segment.Length is > 0 and <= 64)) Enqueue(h[..dash], false);
        }
        // with a tail first: a long title compares by its first 200 characters, which the whole text matches as well
        var list = heads.OrderByDescending(h => h.Length).Select(h => (h, text[h.Length..])).ToList();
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
        if (browserExe == AnyBrowser)
        {
            string[] exes;
            lock (_lock) exes = [.. _byBrowser.Keys];
            foreach (var b in exes) { var r = Scrub(b, label); if (r != label) return r; }
            return label;
        }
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

    /// <summary><see cref="Scrub"/> with this "executable": the titles of every browser (names the shell shows of other
    /// applications' windows: the taskbar, the Alt+Tab switcher).</summary>
    public const string AnyBrowser = "*";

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

    /// <summary>Edge's " and N more pages" of a window showing a tab group or several tabs, and its Japanese forms
    /// ("、他 N ページ", " 他 N 個のページ", "とその他 N ページ"), at the end of the text.</summary>
    [GeneratedRegex(@"\s*(?:and \d+ more pages?|(?:、|,)?\s?(?:と)?(?:その)?他\s?\d+\s?(?:個の)?ページ)\s*$")]
    private static partial Regex MorePages();
}
