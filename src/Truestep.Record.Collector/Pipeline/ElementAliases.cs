using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>
/// The browser probe's tabs and their titles (as recorded: redacted), per browser process, and the title rule: a window
/// title shows a page title when it is equal, or the page title followed by one of Chromium's literal suffixes
/// (" - Google Chrome", " - Microsoft Edge", " and 2 more pages - Microsoft Edge", "、他 2 ページ - Microsoft Edge"; not
/// a profile segment). The title is a required check but never the evidence of which tab a window shows
/// (<see cref="ElementAliases"/> maps windows from direct evidence). Single-threaded (pipeline consumer).
/// </summary>
public sealed partial class BrowserTabs
{
    public const int MaxTabsPerProcess = 200;

    private sealed record Tab(string Ref, string? Title, DateTimeOffset LastActive);

    private readonly Dictionary<int, List<Tab>> _tabs = [];

    /// <summary>An event about tab <paramref name="tabRef"/> of process <paramref name="pid"/> with its page title as
    /// recorded. <paramref name="activated"/>: the tab came to the front (tab_activate); other events only refresh the
    /// title.</summary>
    public void Note(int pid, string tabRef, string? title, DateTimeOffset t, bool activated = false)
    {
        if (pid <= 0) return;
        if (!_tabs.TryGetValue(pid, out var list)) _tabs[pid] = list = [];
        int i = list.FindIndex(x => x.Ref == tabRef);
        var old = i >= 0 ? list[i] : null;
        var tab = new Tab(tabRef, title ?? old?.Title, activated ? t : old?.LastActive ?? DateTimeOffset.MinValue);
        if (i >= 0) list[i] = tab;
        else
        {
            if (list.Count >= MaxTabsPerProcess) list.RemoveAt(list.IndexOf(list.MinBy(x => x.LastActive)!));
            list.Add(tab);
        }
    }

    /// <summary>The tabs of a browser process with a recorded title.</summary>
    public IEnumerable<(string Ref, string Title)> TitlesOf(int pid) =>
        _tabs.TryGetValue(pid, out var list) ? list.Where(x => !string.IsNullOrEmpty(x.Title)).Select(x => (x.Ref, x.Title!)).ToList() : [];

    /// <summary>The recorded title of a tab, or null.</summary>
    public string? TitleOf(int pid, string tabRef) =>
        _tabs.TryGetValue(pid, out var list) ? list.FirstOrDefault(x => x.Ref == tabRef)?.Title : null;

    /// <summary>The window title shows this page title: equal, or the title followed by a Chromium window-title suffix.
    /// The page title was redacted like every title (7+ digit runs, e-mail addresses, URLs): the raw window title is
    /// compared redacted too.</summary>
    public static bool TitleMatches(string windowTitle, string pageTitle) => TitleMatches(windowTitle, pageTitle, out _);

    /// <summary>As <see cref="TitleMatches(string, string)"/>; <paramref name="profile"/> is the browser profile's name
    /// the window title carries (" - Profile 1 - Microsoft Edge" → "Profile 1"), "" when none. A window keeps its
    /// profile: the caller compares it with the one seen when the window was linked, so a page title that merely ends
    /// in " - something" is not taken for another page plus a profile once the window is known.</summary>
    public static bool TitleMatches(string windowTitle, string pageTitle, out string profile) =>
        TitleMatches(windowTitle, PrivacyFilter.Redact(windowTitle), pageTitle, out profile);

    /// <summary>As <see cref="TitleMatches(string, string, out string)"/> with the window title already redacted (callers
    /// comparing one window title with many tabs redact it once).</summary>
    public static bool TitleMatches(string windowTitle, string redactedWindowTitle, string pageTitle, out string profile)
    {
        profile = "";
        if (pageTitle.Length == 0) return false;
        foreach (var w in new[] { windowTitle, redactedWindowTitle })
        {
            if (w == pageTitle) return true;
            if (w.StartsWith(pageTitle, StringComparison.Ordinal) && WindowSuffix().Match(w[pageTitle.Length..]) is { Success: true } m)
            {
                profile = m.Groups["profile"].Value;
                return true;
            }
        }
        return false;
    }

    /// <summary>What Chromium appends to the page title in a window title: optionally the other pages of a tab group,
    /// then the browser's name, optionally preceded by the profile's name when the browser has several profiles
    /// (" - Profile 1 - Microsoft Edge"). The profile is one segment: no " - " in it, at most 64 characters.</summary>
    [GeneratedRegex("^(?: and \\d+ more pages?|(?:、|,)?\\s?(?:と)?(?:その)?他\\s?\\d+\\s?(?:個の)?ページ)?(?:(?: - (?<profile>(?:(?! - )[^\\r\\n]){1,64}))? - (?:Google Chrome|Microsoft\u200b? Edge|Chromium))?$")]
    private static partial Regex WindowSuffix();

    public void Forget(int pid) => _tabs.Remove(pid);
}

/// <summary>
/// One element identity for web content (docs/browser.md#one-element-identity). The same web button is seen by UI
/// Automation (Chromium's accessibility tree, <c>e12</c>) and by the browser probe (the DOM, <c>e40</c>). This stage,
/// between fusion and the privacy filter, makes them one element — conservatively: a wrong merge is worse than none.
/// <list type="bullet">
/// <item>It learns the DOM elements of each tab's top-level documents from the probe's events (<see cref="Learn"/>, as
/// raw events enter the pipeline), with the time span each document was shown (the last 5 per tab); a UI Automation
/// event is compared only with the document its tab showed at the event's time. Elements of iframes are not kept.</item>
/// <item>A UI Automation element is a candidate only when it is certainly the page's web content: its path is relative
/// to the tab's top-level document (<see cref="ElementDescription.WebContent"/>, not inside an iframe), that
/// document's name is the tab's title, and there is direct evidence of the tab its window shows (a fused click, or the
/// tab coming to the front while the window was in front; the title must match as well, but is never enough).</item>
/// <item>Rules, strongest first: a click fused from the hook and the page whose two descriptions agree (same control
/// type; names both empty or equal; never a Document / Pane / Window or an unnamed Group); the same AutomationId (=
/// stable DOM id) and control type, unique among the document's elements, and the page said the id is unique in its
/// document (<see cref="RawSubject.IdCount"/> = 1, sent with every element; without it, no match);
/// the same page-relative path, or the same name, with the same control type — only when the page counted that locator
/// unique (W1 <c>uniqueness</c> = 1) and UI Automation did too.</item>
/// <item>A stronger rule replaces a weaker alias; a conflict (one UI Automation ref matched to two DOM refs by rules of
/// equal strength) drops the alias and both refs are never aliased again; a second UI Automation ref for
/// one DOM ref (one DOM node) by a rule at least as strong is the same node's re-created accessibility object and joins
/// its aliases. In practice the name and path rules never fire (browsers are not counted on the desktop).</item>
/// </list>
/// The DOM ref is canonical: events carry it from the match on (the UI Automation ref is kept as an ancestor ref, so
/// <c>causeConfidence</c> stays <c>sameElement</c>), the element table lists the other ref under <c>aliases</c>.
/// Names compared are label-only (a content name of the value window is never used). Single-threaded; bounded.
/// </summary>
public sealed class ElementAliases(IElementCatalog? catalog = null) : IElementAliases
{
    public const int MaxElementsPerDocument = 500, MaxAliases = 20_000;

    /// <summary>Alias rules, strongest last (the order is the strength).</summary>
    public enum Rule { Name, Path, AutomationId, FusedClick }

    internal sealed record DomElement(string Ref, string? ControlType, string? AutomationId, string? Name, string? Path,
        int? PageIdCount = null, int? PageNameCount = null, int? PagePathCount = null);

    /// <summary>One top-level document a tab showed, from its first event to the next document's (End null = current),
    /// and the elements the probe reported in it.</summary>
    private sealed class Span(string doc, DateTimeOffset start)
    {
        public string Doc { get; } = doc;
        public DateTimeOffset Start { get; } = start;
        public DateTimeOffset? End { get; set; }
        public List<DomElement> Elements { get; } = [];
    }

    public const int SpansPerTab = 5;

    private readonly BrowserTabs _tabs = new();
    /// <summary>Per tab: the last few documents it showed, oldest first.</summary>
    private readonly Dictionary<string, List<Span>> _dom = [];
    private readonly Dictionary<string, (string dom, Rule rule, string tab)> _canonical = [];
    private readonly Dictionary<string, List<string>> _aliases = [];
    private readonly HashSet<string> _banned = [];
    private readonly HashSet<string> _domRefs = [];
    private readonly HashSet<string> _changed = [];

    // The reorder hold can make a close's activation available before the desktop focus is emitted.
    private readonly List<(int pid, DateTimeOffset time, string tab, string verb, string? title)> _tabTransitions = [];

    public BrowserTabs Tabs => _tabs;

    /// <summary>Matches made so far, and aliases dropped because of a conflict.</summary>
    public long Matched { get; private set; }
    public long Conflicts { get; private set; }

    /// <summary>The canonical ref of <paramref name="localRef"/> (itself when it is not an alias).</summary>
    public string CanonicalOf(string localRef) => _canonical.TryGetValue(localRef, out var c) ? c.dom : localRef;

    /// <summary>The rule an alias was made by, or null.</summary>
    public Rule? RuleOf(string aliasRef) => _canonical.TryGetValue(aliasRef, out var c) ? c.rule : null;

    /// <summary>The other refs of a canonical element (empty when it has none).</summary>
    public IReadOnlyList<string> AliasesOf(string canonicalRef) => _aliases.TryGetValue(canonicalRef, out var l) ? l : [];

    /// <summary>Canonical refs whose alias list changed since the last call (their element-table entry is saved again).</summary>
    public IReadOnlyList<string> TakeChanged()
    {
        if (_changed.Count == 0) return [];
        var l = _changed.ToList();
        _changed.Clear();
        return l;
    }

    private static string? TabOf(RawSubject s) =>
        s.Kind == "Window" && s.Ref is { } r && r.StartsWith('t') ? r : s.TopLevelRef is { } t && t.StartsWith('t') ? t : null;

    /// <summary>Learns from a raw event as it enters the pipeline: the probe's tabs, documents and DOM elements.</summary>
    public void Learn(RawEvent e)
    {
        if (e.Source != SourceNames.Browser || TabOf(e.Subject) is not { } tab) return;
        var s = e.Subject;
        if (e.App is { } browser && (e.Verb is "tab_activate" or "tab_leave" || e.Verb == "navigate" && s.Frame == 0))
        {
            _tabTransitions.Add((browser.Pid, e.Time, tab, e.Verb, s.Name ?? browser.Title));
            if (_tabTransitions.Count > 512) _tabTransitions.RemoveAt(0);
        }
        if (e.App is { } app && e.Verb != "ai_answer")
            _tabs.Note(app.Pid, tab, s.Kind == "Window" ? s.Name ?? app.Title : app.Title, e.Time, activated: e.Verb == "tab_activate");
        if (s.Frame is not 0 || string.IsNullOrEmpty(s.Document)) return; // iframes are not matched; tab_activate has no document
        var doc = s.Document;
        if (!_dom.TryGetValue(tab, out var spans))
        {
            if (_dom.Count > 1000) _dom.Clear();
            _dom[tab] = spans = [];
        }
        var page = spans.Count > 0 ? spans[^1] : null;
        if (e.Verb == "navigate" || page == null || page.Doc != doc)
        {
            // another document, or a navigation inside one: its elements are new; the one before ends here
            if (page != null) page.End = e.Time;
            page = new Span(doc, e.Time);
            spans.Add(page);
            if (spans.Count > SpansPerTab) spans.RemoveAt(0);
        }
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return;
        if (_domRefs.Count > 100_000) _domRefs.Clear();
        _domRefs.Add(r);
        var old = page.Elements.FirstOrDefault(x => x.Ref == r);
        var u = e.Verb is "click" or "double_click" ? e.Payload?["uniqueness"] as JsonObject : null;
        // the label-only description: names from page content (value window) are never used to match
        var dom = new DomElement(r, s.ControlType, s.AutomationId,
            s.HasContentNames ? s.LabelOnlyName : s.Name,
            s.HasContentNames ? s.LabelOnlyPath : s.Path,
            s.InShadow ? null : MaxCount(s.IdCount, Int(u?["automationId"]), old?.PageIdCount), Int(u?["name"]) ?? old?.PageNameCount, Int(u?["path"]) ?? old?.PagePathCount);
        page.Elements.RemoveAll(x => x.Ref == r);
        page.Elements.Add(dom);
        if (page.Elements.Count > MaxElementsPerDocument) page.Elements.RemoveAt(0);
    }

    /// <summary>The highest of the page's counts of one locator (any "two or more" wins), null when none.</summary>
    private static int? MaxCount(params int?[] counts) => counts.Where(c => c != null).Max();

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    // ---- which tab a browser window shows: direct evidence only ----

    private sealed record WindowLink(string Tab, string Profile, string Title, DateTimeOffset? MismatchSince = null);

    private readonly Dictionary<string, WindowLink> _windowLinks = [];
    private readonly Dictionary<string, string> _windowTitle = [];
    private (string window, int pid, DateTimeOffset at)? _foreground;
    private sealed record TabSwitch(string Window, DateTimeOffset At, string? OldTitle, bool Closing,
        string? PendingTab = null, string? PendingTitle = null);

    private TabSwitch? _tabSwitch;

    /// <summary>The maximum event-time gap for pairing a desktop switch with a browser activation.</summary>
    public static readonly TimeSpan ForegroundLink = TimeSpan.FromSeconds(2);

    /// <summary>The window ↔ tab mappings made so far (tests, health).</summary>
    public string? TabOfWindow(string windowRef) => _windowLinks.GetValueOrDefault(windowRef)?.Tab;

    private void DropLink(string window)
    {
        _windowLinks.Remove(window);
        if (_foreground is { } fg && fg.window == window)
            _foreground = (window, fg.pid, DateTimeOffset.MinValue);
    }

    private void Observe(FusedEvent f, out string? tabBeforeShortcut)
    {
        tabBeforeShortcut = null;
        var e = f.Event;
        var s = e.Subject;
        if (e.App is not { } app) return;
        if (_tabSwitch is { } expired && e.Time - expired.At > ForegroundLink)
            _tabSwitch = null;
        if (e.Source != SourceNames.Browser && !f.Sources.Contains(SourceNames.Browser))
        {
            var window = s.Kind is "Window" or "Dialog" ? s.Ref : s.TopLevelRef;
            if (window is not { } w || !w.StartsWith('w')) return;
            if (e.Verb == "window_destroy")
            {
                _windowLinks.Remove(w);
                _windowTitle.Remove(w);
                if (_foreground?.window == w) _foreground = null;
                if (_tabSwitch?.Window == w) _tabSwitch = null;
                if (_windowPid.Remove(w, out var gonePid) && !_windowPid.ContainsValue(gonePid)) _pidProfiles.Remove(gonePid);
                return;
            }
            if (e.Verb == "foreground")
            {
                _windowLinks.Remove(w);
                _foreground = (w, app.Pid, e.Time);
                _tabSwitch = null;
            }
            if (s.Kind is "Window" or "Dialog")
            {
                RememberPid(w, app.Pid);
                if (s.Name is { Length: > 0 } title) Remember(_windowTitle, w, title);
            }
            var chord = e.Verb == "shortcut" && e.Payload?["keys"] is JsonValue keys && keys.TryGetValue<string>(out var shortcut)
                ? shortcut : null;
            if (chord != null && IsTabShortcut(chord)
                || s.ControlType == "TabItem" && !s.WebContent && (e.Verb == "selection_change"
                    || s.IsSelected == false && e.Verb is "click" or "double_click"))
            {
                // Attribute the shortcut to its target before it changes the active tab.
                if (chord != null) tabBeforeShortcut = WindowTab(w, app, e.Time);
                DropLink(w);
                _tabSwitch = _foreground?.window == w
                    ? new TabSwitch(w, e.Time, app.Title ?? _windowTitle.GetValueOrDefault(w), chord is "Ctrl+W" or "Ctrl+F4") : null;
                return;
            }
            var link = _windowLinks.GetValueOrDefault(w);
            var currentTab = WindowTab(w, app, e.Time);
            // Chromium can report a caption change when switching between tabs with identical page titles.
            if (e.Verb == "title_change" && currentTab != null && link?.Title == _tabs.TitleOf(app.Pid, currentTab))
                DropLink(w);
            if (f.TitleNeutralized) return;
            if (e.Verb == "title_change")
                TryLinkAfterClose(w, app, e.Time);
            if (e.Verb is "title_change" or "focus" or "click" or "double_click")
                RetryTabSwitch(w, app, e.Time, windowTitle: e.Verb == "title_change" ? null : app.Title);
            return;
        }
        if (TabOf(s) is not { } tab) return;
        if (e.Verb == Sources.Browser.BrowserEventMap.TabLeave)
        {
            if (_foreground?.pid == app.Pid && _tabSwitch?.PendingTab != null)
                _tabSwitch = null;
            foreach (var linked in _windowLinks.Where(kv => kv.Value.Tab == tab).Select(kv => kv.Key).ToList())
                _windowLinks.Remove(linked);
            if (_foreground is { } current && current.pid == app.Pid)
                _foreground = (current.window, current.pid, DateTimeOffset.MinValue);
            return;
        }
        if (s.FusedWith?.TopLevelRef is { } hookWindow && hookWindow.StartsWith('w'))
        {
            bool switching = _tabSwitch?.Window == hookWindow;
            if (Map(hookWindow, tab, app, fused: true, dropOnFailure: !switching) && switching)
                _tabSwitch = null;
            return;
        }
        if (_foreground is not { } fg || fg.pid != app.Pid) return;
        if (e.Verb == "navigate" && s.Frame == 0 && _tabSwitch is { PendingTab: { } pending } && pending != tab)
            _tabSwitch = null;
        if ((e.Verb == "tab_activate" || e.Verb == "navigate" && s.Frame == 0)
            && TabOfWindow(fg.window) is { } linkedTab && linkedTab != tab)
        {
            if (e.Verb == "tab_activate") _windowLinks.Remove(fg.window);
            else DropLink(fg.window);
        }

        if (e.Verb == "tab_activate" && _tabSwitch is { } change && change.Window == fg.window && e.Time >= change.At)
        {
            if (change.Closing) TryLinkAfterClose(fg.window, app, e.Time);
            else
            {
                _tabSwitch = change with { PendingTab = tab, PendingTitle = s.Name ?? app.Title };
                RetryTabSwitch(fg.window, app, e.Time);
            }
        }
        else if (e.Verb is "focus" or "click" or "double_click" && _tabSwitch?.PendingTab != null)
            RetryTabSwitch(fg.window, app, e.Time, eventTab: tab);
        else if (e.Verb is "tab_activate" or "focus" or "click" or "double_click" && e.Time >= fg.at
            && e.Time - fg.at <= ForegroundLink && !_windowLinks.ContainsKey(fg.window))
            Map(fg.window, tab, app, fused: false);
    }

    private void RetryTabSwitch(string window, RawApp app, DateTimeOffset time, string? eventTab = null, string? windowTitle = null)
    {
        if (_tabSwitch is not { PendingTab: { } tab, PendingTitle: { Length: > 0 } title } change
            || change.Window != window || time < change.At || eventTab != null && eventTab != tab)
            return;
        if (Map(window, tab, app, fused: false, reportedTitle: title, windowTitle: windowTitle, dropOnFailure: false))
            _tabSwitch = null;
    }

    private void TryLinkAfterClose(string window, RawApp app, DateTimeOffset time)
    {
        if (_tabSwitch is not { Closing: true } change || change.Window != window
            || time < change.At
            || change.OldTitle is not { } oldTitle || _windowTitle.GetValueOrDefault(window) == oldTitle)
            return;

        var transitions = _tabTransitions.Where(x => x.pid == app.Pid && x.time >= change.At
            && x.time <= change.At + ForegroundLink).OrderBy(x => x.time).ToList();
        var next = transitions.FirstOrDefault(x => x.verb != "tab_leave");
        if (next.verb != "tab_activate" || next.title is not { Length: > 0 } title) return;
        // A leave for the closed tab can precede the activation. Conflicting evidence or another possible desktop
        // window makes the pair ambiguous. This also covers an activation buffered ahead of the desktop focus.
        if (transitions.Any(x => x.time >= next.time && x.time <= time
                && (x.verb == "tab_leave" ? x.tab == next.tab : x.tab != next.tab))
            || transitions.Any(x => x.verb == "tab_leave" && x.time > time && x.time <= next.time)
            || _windowTitle.Any(x => x.Key != window && _windowPid.GetValueOrDefault(x.Key) == app.Pid
                && BrowserTabs.TitleMatches(x.Value, title)))
            return;

        Map(window, next.tab, app, fused: false, reportedTitle: title);
        if (_windowLinks.ContainsKey(window)) _tabSwitch = null;
    }

    private static bool IsTabShortcut(string chord) =>
        chord is "Ctrl+Tab" or "Ctrl+Shift+Tab" or "Ctrl+PageUp" or "Ctrl+PageDown" or "Ctrl+W" or "Ctrl+F4"
            or "Ctrl+T" or "Ctrl+Shift+T"
        || chord.Length is 7 or 12 && chord[^1] is >= '1' and <= '9' && chord[..^1] is "Ctrl+D" or "Ctrl+NumPad";

    private bool Map(string window, string tab, RawApp app, bool fused, string? reportedTitle = null,
        string? windowTitle = null, bool dropOnFailure = true)
    {
        int pid = app.Pid;
        // the title is required as well: the window's title must show the tab's
        if ((windowTitle ?? _windowTitle.GetValueOrDefault(window)) is { } raw
            && (reportedTitle ?? _tabs.TitleOf(pid, tab)) is { Length: > 0 } tt)
        {
            // an AI chat tab is recorded with the site's name outside the value window: the window title is compared
            // with its AI tab titles replaced as well
            string wt = raw, redacted = PrivacyFilter.Redact(raw); // once per link attempt, not per tab compared
            if (!BrowserTabs.TitleMatches(wt, redacted, tt, out _) && TitleForTabs?.Invoke(app, raw) is { } scrubbed && scrubbed != raw)
                (wt, redacted) = (scrubbed, PrivacyFilter.Redact(scrubbed));
            if (BrowserTabs.TitleMatches(wt, redacted, tt, out var profile) && ProfileAccepted(wt, redacted, tab, pid, profile, fused))
            {
                if (_windowLinks.Count > 4096 && !_windowLinks.ContainsKey(window)) _windowLinks.Clear();
                _windowLinks[window] = new WindowLink(tab, profile, tt);
                if (fused && profile.Length > 0)
                {
                    if (_pidProfiles.Count > 256 && !_pidProfiles.ContainsKey(pid)) _pidProfiles.Clear();
                    if (!_pidProfiles.TryGetValue(pid, out var set)) _pidProfiles[pid] = set = [];
                    if (set.Count < 16 && set.Add(profile)) ProfileLearned?.Invoke(app, profile);
                }
                return true;
            }
        }
        if (dropOnFailure) _windowLinks.Remove(window);
        return false;
    }

    /// <summary>A browser window title with the titles of AI chat tabs replaced by the site's name (executable, title ->
    /// title; <c>AiTabTitles.Scrub</c>): the probe records an AI chat tab's title as the site's name outside the value
    /// window, so a window showing it is compared that way too. Null = raw titles only.</summary>
    public Func<RawApp, string, string>? TitleForTabs { get; init; }

    /// <summary>A browser profile's name learned from a fused click (executable, profile): the privacy filter's AI tab
    /// titles use it to read " - &lt;profile&gt; - Microsoft Edge" in window titles.</summary>
    public Action<RawApp, string>? ProfileLearned { get; init; }

    /// <summary>Profile names (window-title segments) of each browser process, learned from fused clicks only; dropped
    /// when the last window of the process known here is destroyed.</summary>
    private readonly Dictionary<int, HashSet<string>> _pidProfiles = [];
    private readonly Dictionary<string, int> _windowPid = [];

    private void RememberPid(string window, int pid)
    {
        if (_windowPid.Count > 4096 && !_windowPid.ContainsKey(window)) _windowPid.Clear();
        _windowPid[window] = pid;
    }

    /// <summary>
    /// Whether a window title's profile segment (<paramref name="profile"/>, "" = none) can be trusted for this link.
    /// A segment is ambiguous on its own ("Orders - Sato - Microsoft Edge": the page "Orders" in profile "Sato", or the
    /// page "Orders - Sato"). Rules: (1) a title without a profile segment links only while no profile is known for the
    /// browser process; (2) with a segment, an exact reading wins — when another tab of the process matches the window
    /// title without a profile segment, the link is refused; (3) otherwise a fused click links (and teaches the
    /// profile), weaker evidence only with a profile already learned for the process.
    /// </summary>
    private bool ProfileAccepted(string windowTitle, string redactedWindowTitle, string tab, int pid, string profile, bool fused)
    {
        var known = _pidProfiles.GetValueOrDefault(pid);
        if (profile.Length == 0) return known == null || known.Count == 0;
        foreach (var (other, title) in _tabs.TitlesOf(pid))
            if (other != tab && BrowserTabs.TitleMatches(windowTitle, redactedWindowTitle, title, out var p) && p.Length == 0) return false;
        return fused || known?.Contains(profile) == true;
    }

    private static void Remember(Dictionary<string, string> d, string key, string value)
    {
        if (d.Count > 4096 && !d.ContainsKey(key)) d.Clear();
        d[key] = value;
    }

    /// <summary>How long to wait for the linked tab to report a new title after a mismatch.</summary>
    public static readonly TimeSpan SuspendFor = TimeSpan.FromSeconds(5);

    private string? WindowTab(string? window, RawApp app, DateTimeOffset t)
    {
        if (window == null || !_windowLinks.TryGetValue(window, out var link)) return null;
        var title = app.Title ?? _windowTitle.GetValueOrDefault(window);
        var tt = _tabs.TitleOf(app.Pid, link.Tab);
        if (title == null || string.IsNullOrEmpty(tt)) return null;
        bool matches = BrowserTabs.TitleMatches(title, tt, out var profile) && profile == link.Profile
            || TitleForTabs?.Invoke(app, title) is { } scrubbed && scrubbed != title
                && BrowserTabs.TitleMatches(scrubbed, tt, out profile) && profile == link.Profile;
        if (link.MismatchSince is { } since && (t - since > SuspendFor || matches && tt == link.Title))
        {
            DropLink(window);
            return null;
        }
        if (matches)
        {
            if (link.MismatchSince != null || link.Title != tt)
                _windowLinks[window] = link with { Title = tt, MismatchSince = null };
            return link.Tab;
        }
        if (link.MismatchSince == null) _windowLinks[window] = link with { MismatchSince = t };
        return null;
    }

    /// <summary>A new document of the tab started within 2 s after <paramref name="t"/>: around a page change the UI
    /// Automation side may still show the old page or already the new one — no id matching then. (Applied after the
    /// reorder hold, so a document reported up to then is known.)</summary>
    private bool DocumentChangesAround(string tab, DateTimeOffset t) =>
        _dom.TryGetValue(tab, out var spans) && spans.Any(x => x.Start > t && x.Start <= t + TimeSpan.FromSeconds(2));

    /// <summary>Applies the identity to a fused event about to be written.</summary>
    public FusedEvent Apply(FusedEvent f)
    {
        Observe(f, out var tabBeforeShortcut);
        var e = f.Event;
        var s = e.Subject;
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return f;

        // a click fused from the hook and the page: one element when both descriptions agree
        if (f.Sources.Contains(SourceNames.Browser) && s.FusedWith is { Ref: { } other } hook && other != r)
        {
            if (TabOf(s) is { } fusedTab && FusedAgree(s, hook)) Alias(other, r, Rule.FusedClick, fusedTab);
            return f;
        }
        if (e.Source == SourceNames.Browser || _domRefs.Contains(r)) return f;

        if (e.App is not { } app) return f;
        var tab = TabOf(s) ?? tabBeforeShortcut ?? WindowTab(s.TopLevelRef, app, e.Time);
        if (tab == null) return f;
        if (_canonical.TryGetValue(r, out var known))
            return known.tab == tab ? Rewrite(f, known.dom, tab) : f;
        if (catalog?.Describe(r) is not { WebContent: true, InFrame: false } d) return f;
        // the element's document must be the tab's page (not DevTools, a side panel, another tab's page): its name is
        // exactly the tab's title (both as recorded: redacted)
        if (_tabs.TitleOf(app.Pid, tab) is not { Length: > 0 } title || d.WebRootName is not { } root
            || (root != title && PrivacyFilter.Redact(root) != title && TitleForTabs?.Invoke(app, root) != title))
            return f;
        // only the document the tab showed when the UI Automation event happened, not around a page change
        if (!DocumentChangesAround(tab, e.Time) && DocumentAt(tab, e.Time) is { } page && Match(s, page.Elements, UiaCounts(e)) is { } m && Alias(r, m.Ref, m.Rule, tab))
            return Rewrite(f, m.Ref, tab);
        return Rewrite(f, null, tab);
    }

    /// <summary>The document tab <paramref name="tab"/> showed at <paramref name="t"/>: started at or before it, and not
    /// ended by then. Null when unknown (older than the spans kept, or before the first).</summary>
    private Span? DocumentAt(string tab, DateTimeOffset t) =>
        _dom.TryGetValue(tab, out var spans) ? spans.LastOrDefault(x => x.Start <= t && (x.End == null || t < x.End)) : null;

    /// <summary>The UI Automation side's own counts (W1 <c>uniqueness</c> of a click), when it has them.</summary>
    private static (int? name, int? path) UiaCounts(RawEvent e) =>
        e.IsCause && e.Payload?["uniqueness"] is JsonObject u ? (Int(u["name"]), Int(u["path"])) : (null, null);

    /// <summary>The hook's and the page's description of one fused click agree enough to be one element.</summary>
    internal static bool FusedAgree(RawSubject page, RawSubject hook)
    {
        if (string.IsNullOrEmpty(page.ControlType) || page.ControlType != hook.ControlType) return false;
        if (hook.ControlType is "Document" or "Pane" or "Window") return false;
        var pageName = page.HasContentNames ? page.LabelOnlyName : page.Name;
        if (hook.ControlType == "Group" && string.IsNullOrEmpty(hook.Name) && string.IsNullOrEmpty(pageName)) return false;
        // the page's name was redacted by the extension (URLs, e-mail addresses, digit runs), the hook's is raw: compared
        // raw and redacted, as titles are
        return string.IsNullOrEmpty(pageName) ? string.IsNullOrEmpty(hook.Name)
            : pageName == hook.Name || (hook.Name != null && pageName == PrivacyFilter.Redact(hook.Name));
    }

    /// <summary>Records an alias; false when it was refused (banned ref, a conflict, the table is full).</summary>
    private bool Alias(string other, string dom, Rule rule, string tab)
    {
        if (other == dom || _banned.Contains(other) || _banned.Contains(dom)) return false;
        if (_canonical.TryGetValue(other, out var existing))
        {
            if (existing.dom == dom)
            {
                if (rule > existing.rule) _canonical[other] = (dom, rule, tab);
                return true;
            }
            if (rule > existing.rule) Unalias(other); // stronger evidence wins
            else { Conflict(other, existing.dom, dom); return false; }
        }
        var taken = AliasesOf(dom).FirstOrDefault(x => x != other);
        // the DOM ref is one DOM node (the extension's per-node key): another UI Automation ref for it, by a rule at
        // least as strong, is Chromium re-creating its accessibility object for the same node — the newer ref replaces
        // the older one (both stay listed); a weaker rule does not move it
        if (taken != null && rule < _canonical[taken].rule) return false;
        if (_canonical.Count >= MaxAliases) return false; // full: no new aliases (existing ones stay)
        _canonical[other] = (dom, rule, tab);
        if (!_aliases.TryGetValue(dom, out var list)) _aliases[dom] = list = [];
        list.Add(other);
        _changed.Add(dom);
        Matched++;
        return true;
    }

    private void Unalias(string other)
    {
        if (!_canonical.Remove(other, out var c)) return;
        if (_aliases.TryGetValue(c.dom, out var list) && list.Remove(other) && list.Count == 0) _aliases.Remove(c.dom);
        _changed.Add(c.dom);
    }

    /// <summary>Two incompatible matches: neither is trusted, and the refs involved are never aliased again.</summary>
    private void Conflict(params string[] refs)
    {
        foreach (var r in refs)
        {
            Unalias(r);
            if (_banned.Count < MaxAliases) _banned.Add(r);
        }
        Conflicts++;
    }

    private static FusedEvent Rewrite(FusedEvent f, string? canonical, string? tab)
    {
        if (canonical == null && tab == null) return f;
        var s = f.Event.Subject;
        var subject = s with
        {
            Ref = canonical ?? s.Ref,
            TopLevelRef = tab ?? s.TopLevelRef,
            AncestorRefs = canonical != null && s.Ref is { } own ? [.. s.AncestorRefs, own] : s.AncestorRefs,
        };
        return f with { Event = f.Event with { Subject = subject } };
    }

    /// <summary>The DOM element a UI Automation subject is, by the rules in order (null = none, or not certain).
    /// <paramref name="uia"/>: the UI Automation side's own counts of its name and path (null = not counted).</summary>
    internal static DomMatch? Match(RawSubject s, IEnumerable<DomElement> dom, (int? name, int? path) uia = default)
    {
        var list = dom.Where(d => d.ControlType == s.ControlType && !string.IsNullOrEmpty(s.ControlType)).ToList();
        // the page must have said the id is unique in the document (every element description carries the count)
        if (!string.IsNullOrEmpty(s.AutomationId) && Unique(list.Where(d => d.AutomationId == s.AutomationId)) is { PageIdCount: 1 } byId)
            return new DomMatch(byId.Ref, Rule.AutomationId);
        if (!string.IsNullOrEmpty(s.Path) && uia.path == 1 && Unique(list.Where(d => d.Path == s.Path)) is { PagePathCount: 1 } byPath)
            return new DomMatch(byPath.Ref, Rule.Path);
        if (!string.IsNullOrEmpty(s.Name) && uia.name == 1 && Unique(list.Where(d => d.Name == s.Name)) is { PageNameCount: 1 } byName)
            return new DomMatch(byName.Ref, Rule.Name);
        return null;
    }

    private static DomElement? Unique(IEnumerable<DomElement> found)
    {
        var two = found.Take(2).ToList();
        return two.Count == 1 ? two[0] : null;
    }
}

/// <summary>A match of <c>ElementAliases.Match</c>: the DOM ref and the rule that matched.</summary>
public sealed record DomMatch(string Ref, ElementAliases.Rule Rule);
