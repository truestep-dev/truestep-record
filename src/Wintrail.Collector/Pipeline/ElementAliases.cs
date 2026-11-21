namespace Wintrail.Collector.Pipeline;

/// <summary>
/// Which browser tab a browser window shows, from the browser probe's events (docs/browser.md#one-element-identity): per
/// browser process, the tabs with their page titles and when they were last active. A window is mapped to the tab
/// whose (redacted) title its window title starts with — Chromium titles its windows "&lt;page title&gt; - Google Chrome" —
/// preferring the most recently active tab; without a window title, the most recently active tab of the process.
/// Single-threaded (pipeline consumer).
/// </summary>
public sealed class BrowserTabs
{
    public const int MaxTabsPerProcess = 200;

    private sealed record Tab(string Ref, string? Title, DateTimeOffset LastActive);

    private readonly Dictionary<int, List<Tab>> _tabs = [];

    /// <summary>A browser event about tab <paramref name="tabRef"/> of process <paramref name="pid"/> (its page title
    /// as recorded, when the event has one): the tab is the one the user acts in now.</summary>
    public void Note(int pid, string tabRef, string? title, DateTimeOffset t)
    {
        if (pid <= 0) return;
        if (!_tabs.TryGetValue(pid, out var list)) _tabs[pid] = list = [];
        int i = list.FindIndex(x => x.Ref == tabRef);
        var old = i >= 0 ? list[i] : null;
        var tab = new Tab(tabRef, title ?? old?.Title, old != null && old.LastActive > t ? old.LastActive : t);
        if (i >= 0) list[i] = tab;
        else
        {
            if (list.Count >= MaxTabsPerProcess) list.RemoveAt(list.IndexOf(list.MinBy(x => x.LastActive)!));
            list.Add(tab);
        }
    }

    /// <summary>The tab a window of process <paramref name="pid"/> titled <paramref name="windowTitle"/> shows, or null
    /// when that cannot be told (no tab known, or a title that matches none of them).</summary>
    public string? TabFor(int pid, string? windowTitle)
    {
        if (!_tabs.TryGetValue(pid, out var list) || list.Count == 0) return null;
        var recent = list.OrderByDescending(x => x.LastActive);
        if (string.IsNullOrEmpty(windowTitle)) return recent.First().Ref;
        var redacted = PrivacyFilter.Redact(windowTitle);
        return recent.FirstOrDefault(x => !string.IsNullOrEmpty(x.Title)
            && (windowTitle.StartsWith(x.Title, StringComparison.Ordinal) || redacted.StartsWith(x.Title, StringComparison.Ordinal)))?.Ref;
    }

    public void Forget(int pid) => _tabs.Remove(pid);
}

/// <summary>
/// One element identity for web content (docs/browser.md#one-element-identity). The same web button is seen by UI
/// Automation (Chromium's accessibility tree, a ref such as <c>e12</c>) and by the browser probe (the DOM, <c>e40</c>).
/// This stage, between fusion and the privacy filter, makes them one element:
/// <list type="bullet">
/// <item>it learns the DOM elements of each tab from the probe's events (<see cref="Learn"/>, called when a raw event
/// enters the pipeline, so an element is known before the UI Automation events of the same moment are written);</item>
/// <item>a UI Automation element of web content in a browser window (a page-relative path, see
/// <see cref="ElementDescription.WebContent"/>) is matched against the DOM elements of the tab that window shows:
/// the same page-relative path, else the same AutomationId (= stable DOM id) and control type, else the same name and
/// control type when exactly one DOM element of the tab has them;</item>
/// <item>a click fused from the hook and the page (<see cref="RawSubject.AliasRefs"/>) is a match by itself.</item>
/// </list>
/// The DOM ref is canonical: events of either side carry it from the moment the match is known (the other ref is kept
/// as an ancestor ref, so <c>causeConfidence</c> stays <c>sameElement</c>), and the element table lists the other ref
/// under <c>aliases</c>. Names compared are the label-only names the privacy rules keep outside the value window (a
/// content name is never used to match). Web-content UI Automation subjects also get the tab as <c>topLevelRef</c>.
/// Single-threaded (pipeline consumer); memory is bounded per tab.
/// </summary>
public sealed class ElementAliases(IElementCatalog? catalog = null) : IElementAliases
{
    public const int MaxElementsPerTab = 500, MaxAliases = 20_000;

    private sealed record DomElement(string Ref, string? ControlType, string? AutomationId, string? Name, string? Path);

    private readonly BrowserTabs _tabs = new();
    private readonly Dictionary<string, List<DomElement>> _dom = [];
    private readonly Dictionary<string, string> _canonical = [];
    private readonly Dictionary<string, List<string>> _aliases = [];
    private readonly HashSet<string> _domRefs = [];

    public BrowserTabs Tabs => _tabs;

    /// <summary>Matches made so far (for health counters and tests).</summary>
    public long Matched { get; private set; }

    /// <summary>The canonical ref of <paramref name="localRef"/> (itself when it is not an alias).</summary>
    public string CanonicalOf(string localRef) => _canonical.GetValueOrDefault(localRef, localRef);

    /// <summary>The other refs of a canonical element (empty when it has none).</summary>
    public IReadOnlyList<string> AliasesOf(string canonicalRef) => _aliases.TryGetValue(canonicalRef, out var l) ? l : [];

    private static string? TabOf(RawSubject s) =>
        s.Kind == "Window" && s.Ref is { } r && r.StartsWith('t') ? r : s.TopLevelRef is { } t && t.StartsWith('t') ? t : null;

    /// <summary>Learns from a raw event as it enters the pipeline: the browser probe's tabs and DOM elements.</summary>
    public void Learn(RawEvent e)
    {
        if (e.Source != SourceNames.Browser || TabOf(e.Subject) is not { } tab) return;
        if (e.App is { } app && e.Verb != "ai_answer") _tabs.Note(app.Pid, tab, e.Subject.Kind == "Window" ? e.Subject.Name ?? app.Title : app.Title, e.Time);
        var s = e.Subject;
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return;
        if (_domRefs.Count > 100_000) _domRefs.Clear();
        _domRefs.Add(r);
        // the label-only description: names from page content (value window) are never used to match
        var dom = new DomElement(r, s.ControlType, s.AutomationId,
            s.HasContentNames ? s.LabelOnlyName : s.Name,
            s.HasContentNames ? s.LabelOnlyPath : s.Path);
        if (!_dom.TryGetValue(tab, out var list))
        {
            if (_dom.Count > 1000) _dom.Clear();
            _dom[tab] = list = [];
        }
        list.RemoveAll(x => x.Ref == r);
        list.Add(dom);
        if (list.Count > MaxElementsPerTab) list.RemoveAt(0);
    }

    /// <summary>Applies the identity to a fused event about to be written.</summary>
    public FusedEvent Apply(FusedEvent f)
    {
        var e = f.Event;
        var s = e.Subject;
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return f;

        // a click fused from the hook and the page: the page's element and the hook's are one
        if (f.Sources.Contains(SourceNames.Browser) && s.AliasRefs.Count > 0)
        {
            foreach (var other in s.AliasRefs) Alias(other, r);
            return f;
        }
        if (e.Source == SourceNames.Browser || _domRefs.Contains(r)) return f;

        // a UI Automation element of web content
        bool web = s.WebContent || catalog?.Describe(r)?.WebContent == true;
        if (!web || e.App is not { } app) return Rewrite(f, _canonical.GetValueOrDefault(r), null);
        var tab = TabOf(s) ?? _tabs.TabFor(app.Pid, app.Title);
        var canonical = _canonical.GetValueOrDefault(r);
        if (canonical == null && tab != null && _dom.TryGetValue(tab, out var candidates) && Match(s, candidates) is { } dom)
        {
            Alias(r, dom.Ref);
            canonical = dom.Ref;
        }
        return Rewrite(f, canonical, tab);
    }

    private void Alias(string other, string canonical)
    {
        if (other == canonical || _canonical.ContainsKey(other)) return;
        if (_canonical.Count >= MaxAliases) { _canonical.Clear(); _aliases.Clear(); }
        _canonical[other] = canonical;
        if (!_aliases.TryGetValue(canonical, out var list)) _aliases[canonical] = list = [];
        list.Add(other);
        Matched++;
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

    /// <summary>The DOM element a UI Automation subject is, by the rules in order (null = none, or not unique).</summary>
    internal static DomMatch? Match(RawSubject s, IEnumerable<(string Ref, string? ControlType, string? AutomationId, string? Name, string? Path)> dom)
    {
        var list = dom.ToList();
        if (!string.IsNullOrEmpty(s.Path) && Unique(list.Where(d => d.ControlType == s.ControlType && d.Path == s.Path)) is { } byPath)
            return new DomMatch(byPath.Ref, "path");
        if (!string.IsNullOrEmpty(s.AutomationId) && Unique(list.Where(d => d.ControlType == s.ControlType && d.AutomationId == s.AutomationId)) is { } byId)
            return new DomMatch(byId.Ref, "automationId");
        if (!string.IsNullOrEmpty(s.Name) && Unique(list.Where(d => d.ControlType == s.ControlType && d.Name == s.Name)) is { } byName)
            return new DomMatch(byName.Ref, "name");
        return null;
    }

    private static (string Ref, string? ControlType, string? AutomationId, string? Name, string? Path)? Unique(
        IEnumerable<(string Ref, string? ControlType, string? AutomationId, string? Name, string? Path)> found)
    {
        var two = found.Take(2).ToList();
        return two.Count == 1 ? two[0] : null;
    }

    private static DomElement? Match(RawSubject s, List<DomElement> candidates) =>
        Match(s, candidates.Select(d => (d.Ref, d.ControlType, d.AutomationId, d.Name, d.Path))) is { } m ? candidates.First(d => d.Ref == m.Ref) : null;
}

/// <summary>A match of <c>ElementAliases.Match</c>: the DOM ref and the rule that matched (path, automationId, name).</summary>
public sealed record DomMatch(string Ref, string Rule);
