using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Wintrail.Collector.Pipeline;

/// <summary>
/// Which browser tab a browser window shows, from the browser probe's events (docs/browser.md#one-element-identity).
/// Conservative: a window is mapped to a tab only when exactly one tab of that browser process has a title that is the
/// window's title, or the window's title followed by one of Chromium's suffixes (" - Google Chrome",
/// " - Profile 1 - Microsoft Edge", " and 2 more pages - Microsoft Edge", "、他 2 ページ - Microsoft Edge"). Two tabs with
/// that title (in one window or in two), or a window without a title: no mapping. Single-threaded (pipeline consumer).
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

    /// <summary>The recorded title of a tab, or null.</summary>
    public string? TitleOf(int pid, string tabRef) =>
        _tabs.TryGetValue(pid, out var list) ? list.FirstOrDefault(x => x.Ref == tabRef)?.Title : null;

    /// <summary>The tab a window of process <paramref name="pid"/> titled <paramref name="windowTitle"/> shows, or null
    /// when that cannot be told for certain.</summary>
    public string? TabFor(int pid, string? windowTitle)
    {
        if (string.IsNullOrEmpty(windowTitle) || !_tabs.TryGetValue(pid, out var list)) return null;
        var found = list.Where(x => !string.IsNullOrEmpty(x.Title) && TitleMatches(windowTitle, x.Title)).Take(2).ToList();
        return found.Count == 1 ? found[0].Ref : null;
    }

    /// <summary>The window title shows this page title: equal, or the title followed by a Chromium window-title suffix.
    /// The page title was redacted like every title (7+ digit runs, e-mail addresses): the raw window title is compared
    /// redacted too.</summary>
    public static bool TitleMatches(string windowTitle, string pageTitle)
    {
        foreach (var w in new[] { windowTitle, PrivacyFilter.Redact(windowTitle) })
        {
            if (w == pageTitle) return true;
            if (w.StartsWith(pageTitle, StringComparison.Ordinal) && WindowSuffix().IsMatch(w[pageTitle.Length..])) return true;
        }
        return false;
    }

    [GeneratedRegex(@"^(?: and \d+ more pages?|(?:、|,)?\s?(?:と)?(?:その)?他\s?\d+\s?(?:個の)?ページ)?(?: - .+)?$")]
    private static partial Regex WindowSuffix();

    public void Forget(int pid) => _tabs.Remove(pid);
}

/// <summary>
/// One element identity for web content (docs/browser.md#one-element-identity). The same web button is seen by UI
/// Automation (Chromium's accessibility tree, <c>e12</c>) and by the browser probe (the DOM, <c>e40</c>). This stage,
/// between fusion and the privacy filter, makes them one element — conservatively: a wrong merge is worse than none.
/// <list type="bullet">
/// <item>It learns the DOM elements of each tab's current top-level document from the probe's events
/// (<see cref="Learn"/>, as raw events enter the pipeline); a navigation or another document forgets them. Elements of
/// iframes are not kept.</item>
/// <item>A UI Automation element is a candidate only when it is certainly the page's web content: its path is relative
/// to the tab's top-level document (<see cref="ElementDescription.WebContent"/>, not inside an iframe), that
/// document's name is the tab's title, and the window maps to exactly one tab (<see cref="BrowserTabs"/>).</item>
/// <item>Rules, strongest first: a click fused from the hook and the page whose two descriptions agree (same control
/// type; names both empty or equal; never a Document / Pane / Window or an unnamed Group); the same AutomationId (=
/// stable DOM id) and control type, unique among the tab's elements and, where the page counted it, unique in the page;
/// the same page-relative path, or the same name, with the same control type — only when the page counted that locator
/// unique (W1 <c>uniqueness</c> = 1) and UI Automation did too.</item>
/// <item>A stronger rule replaces a weaker alias; a conflict (one UI Automation ref matched to two DOM refs, or one DOM
/// ref to two UI Automation refs, by rules of equal strength) drops the alias and both refs are never aliased again.</item>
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

    private readonly BrowserTabs _tabs = new();
    /// <summary>Per tab: the current top-level document and its elements.</summary>
    private readonly Dictionary<string, (string doc, List<DomElement> elements)> _dom = [];
    private readonly Dictionary<string, (string dom, Rule rule)> _canonical = [];
    private readonly Dictionary<string, List<string>> _aliases = [];
    private readonly HashSet<string> _banned = [];
    private readonly HashSet<string> _domRefs = [];
    private readonly HashSet<string> _changed = [];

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
        if (e.App is { } app && e.Verb != "ai_answer")
            _tabs.Note(app.Pid, tab, s.Kind == "Window" ? s.Name ?? app.Title : app.Title, e.Time, activated: e.Verb == "tab_activate");
        if (s.Frame is not 0 || string.IsNullOrEmpty(s.Document)) return; // iframes are not matched; tab_activate has no document
        var doc = s.Document;
        if (e.Verb == "navigate" || !_dom.TryGetValue(tab, out var page) || page.doc != doc)
        {
            if (_dom.Count > 1000) _dom.Clear();
            _dom[tab] = page = (doc, []); // another document, or a navigation inside one: its elements are new
        }
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return;
        if (_domRefs.Count > 100_000) _domRefs.Clear();
        _domRefs.Add(r);
        var old = page.elements.FirstOrDefault(x => x.Ref == r);
        var u = e.Verb is "click" or "double_click" ? e.Payload?["uniqueness"] as JsonObject : null;
        // the label-only description: names from page content (value window) are never used to match
        var dom = new DomElement(r, s.ControlType, s.AutomationId,
            s.HasContentNames ? s.LabelOnlyName : s.Name,
            s.HasContentNames ? s.LabelOnlyPath : s.Path,
            Int(u?["automationId"]) ?? old?.PageIdCount, Int(u?["name"]) ?? old?.PageNameCount, Int(u?["path"]) ?? old?.PagePathCount);
        page.elements.RemoveAll(x => x.Ref == r);
        page.elements.Add(dom);
        if (page.elements.Count > MaxElementsPerDocument) page.elements.RemoveAt(0);
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>Applies the identity to a fused event about to be written.</summary>
    public FusedEvent Apply(FusedEvent f)
    {
        var e = f.Event;
        var s = e.Subject;
        if (s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return f;

        // a click fused from the hook and the page: one element when both descriptions agree
        if (f.Sources.Contains(SourceNames.Browser) && s.FusedWith is { Ref: { } other } hook && other != r)
        {
            if (FusedAgree(s, hook)) Alias(other, r, Rule.FusedClick);
            return f;
        }
        if (e.Source == SourceNames.Browser || _domRefs.Contains(r)) return f;

        if (_canonical.TryGetValue(r, out var known)) return Rewrite(f, known.dom, TabOf(s));
        if (e.App is not { } app || catalog?.Describe(r) is not { WebContent: true, InFrame: false } d) return f;
        var tab = TabOf(s) ?? _tabs.TabFor(app.Pid, app.Title);
        if (tab == null) return f;
        // the element's document must be the tab's page (not DevTools, a side panel, another tab's page)
        if (_tabs.TitleOf(app.Pid, tab) is not { Length: > 0 } title || d.WebRootName is not { } root || !BrowserTabs.TitleMatches(root, title))
            return f;
        if (_dom.TryGetValue(tab, out var page) && Match(s, page.elements, UiaCounts(e)) is { } m && Alias(r, m.Ref, m.Rule))
            return Rewrite(f, m.Ref, tab);
        return Rewrite(f, null, tab);
    }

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
        return string.IsNullOrEmpty(pageName) ? string.IsNullOrEmpty(hook.Name) : pageName == hook.Name;
    }

    /// <summary>Records an alias; false when it was refused (banned ref, a conflict, the table is full).</summary>
    private bool Alias(string other, string dom, Rule rule)
    {
        if (other == dom || _banned.Contains(other) || _banned.Contains(dom)) return false;
        if (_canonical.TryGetValue(other, out var existing))
        {
            if (existing.dom == dom)
            {
                if (rule > existing.rule) _canonical[other] = (dom, rule);
                return true;
            }
            if (rule > existing.rule) Unalias(other); // stronger evidence wins
            else { Conflict(other, existing.dom, dom); return false; }
        }
        var taken = AliasesOf(dom).FirstOrDefault(x => x != other);
        if (taken != null)
        {
            if (rule > _canonical[taken].rule) Unalias(taken);
            else { Conflict(taken, dom, other); return false; }
        }
        if (_canonical.Count >= MaxAliases) return false; // full: no new aliases (existing ones stay)
        _canonical[other] = (dom, rule);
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
        if (!string.IsNullOrEmpty(s.AutomationId) && Unique(list.Where(d => d.AutomationId == s.AutomationId)) is { } byId
            && byId.PageIdCount is null or 1)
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
