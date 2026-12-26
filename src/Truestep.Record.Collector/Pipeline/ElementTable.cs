using System.Text.Json.Nodes;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Truestep.Record.Schema;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>One step below the top-level window (schema <c>PathStep</c>). <see cref="Index"/> is 1-based.</summary>
public sealed record PathStepInfo(string ControlType, string? AutomationId = null, string? Name = null, string? ClassName = null, int? Index = null)
{
    internal PathStep ToSchema() => new(ControlType, Opt(AutomationId), Opt(Name), Opt(ClassName),
        Index is { } i ? FSharpOption<int>.Some(i) : FSharpOption<int>.None);

    private static FSharpOption<string> Opt(string? s) => string.IsNullOrEmpty(s) ? FSharpOption<string>.None : FSharpOption<string>.Some(s);

    /// <summary><c>subject.path</c> of a step list (<c>ElementPath.render</c>): "/Pane[@AutomationId='form']/Edit[@Name='Customer']".</summary>
    public static string Render(IEnumerable<PathStepInfo> steps) => ElementPath.render(ListModule.OfSeq(steps.Select(s => s.ToSchema())));
}

/// <summary>What a source knows about an element ref (schema <c>ElementDescriptor</c>, before the privacy filter).
/// <see cref="WebContent"/>: a UI Automation element of web content in a browser, whose <see cref="Path"/> is relative to
/// the tab's top-level document, like the browser probe's paths; <see cref="InFrame"/>: inside an iframe of it (the path
/// passes the iframe's Document); <see cref="WebRootName"/>: the name of that top-level document (the page title).</summary>
public sealed record ElementDescription(
    string? AutomationId, string? Name, string? ControlType, string? ClassName, string? FrameworkId,
    IReadOnlyList<PathStepInfo>? Path, string TopLevelExe, string? TopLevelClassName = null, string? TopLevelTitle = null,
    bool WebContent = false, bool InFrame = false, string? WebRootName = null, int TopLevelPid = 0);

/// <summary>Other refs of the same element (<see cref="ElementAliases"/>).</summary>
public interface IElementAliases
{
    IReadOnlyList<string> AliasesOf(string canonicalRef);
}

/// <summary>Maps recording-local element refs (<c>e12</c>) to descriptors. Implemented by the sources' ref registry.</summary>
public interface IElementCatalog
{
    ElementDescription? Describe(string localRef);
}

/// <summary>
/// Builds the element table (schema <c>ElementTable</c>; <c>elements.json</c> on export) from the events that were actually written: only refs that
/// survived the privacy filter appear, with their first and last <c>seq</c>. Names and titles go through the same
/// redaction and length cap as event labels; executables are reduced to file names. Single-threaded (pipeline consumer).
/// <para>Incremental: only the refs seen since the last <see cref="TakeChanges"/> are kept (and returned by it), so memory
/// and the work of a save are proportional to what changed, not to the length of the recording. The store merges a
/// saved entry with the one already there (earliest first <c>seq</c>, latest last <c>seq</c>).</para>
/// </summary>
public sealed class ElementTableWriter(string recordingId, IElementCatalog catalog, PrivacyFilter privacy, IElementAliases? aliases = null)
{
    private readonly Dictionary<string, (long first, long last)> _dirty = [];
    private readonly HashSet<string> _saved = [];
    private readonly List<string> _order = [];
    private int _head; // _order[.._head] were taken already

    /// <summary>Refs seen since the last <see cref="TakeChanges"/> (not yet returned by it).</summary>
    public int Pending => _dirty.Count;

    /// <summary>Records the element ref of an encoded event (subject.ref starting with 'e').</summary>
    public void Observe(JsonObject encoded)
    {
        if (encoded["subject"]?["ref"] is not JsonValue rv || !rv.TryGetValue<string>(out var r) || !r.StartsWith('e')) return;
        if (encoded["seq"] is not JsonValue sv) return;
        long seq = sv.TryGetValue<long>(out var l) ? l : sv.TryGetValue<int>(out var i) ? i : 0;
        if (_dirty.TryGetValue(r, out var s)) _dirty[r] = (s.first, seq);
        else { _dirty[r] = (seq, seq); _order.Add(r); }
    }

    /// <summary>The entries of up to <paramref name="max"/> refs seen since the last call, oldest first; they are
    /// forgotten here (seen again later, a ref is returned again with the new seq range). A ref whose descriptor the
    /// catalog no longer has is skipped.</summary>
    public ElementTable TakeChanges(int max = int.MaxValue)
    {
        var entries = new List<ElementEntry>();
        int taken = 0;
        while (_head < _order.Count && taken < max)
        {
            var r = _order[_head++];
            var (first, last) = _dirty[r];
            _dirty.Remove(r);
            taken++;
            if (_saved.Count < 200_000) _saved.Add(r);
            if (Entry(r, first, last) is { } e) entries.Add(e);
        }
        if (_head == _order.Count) { _order.Clear(); _head = 0; }
        else if (_head > 4096 && _head > _order.Count / 2) { _order.RemoveRange(0, _head); _head = 0; }
        return new ElementTable(SchemaVersion.Current, recordingId, ListModule.OfSeq(entries));
    }

    /// <summary>Saves an already saved entry again (its aliases changed). The store keeps the seq range it has (the
    /// range given here never widens it).</summary>
    public void Touch(string r)
    {
        if (!_saved.Contains(r) || _dirty.ContainsKey(r)) return;
        _dirty[r] = (long.MaxValue, long.MinValue);
        _order.Add(r);
    }

    private ElementEntry? Entry(string r, long first, long last)
    {
        var d = catalog.Describe(r);
        if (d == null) return null;
        var exe = Path.GetFileName(d.TopLevelExe.Replace('\\', '/'));
        // AI chat apps: message names and the conversation's title are content; the table keeps labels and the app name
        var ai = Sources.Lineage.ToolCatalog.Of(exe) is { Role: "ai_chat" } tool ? tool : null;
        var name = ai != null ? PrivacyFilter.AiAppName(d.ControlType, d.Name) : d.Name;
        bool browser = Sources.Desktop.ValuePolicy.IsBrowser(exe);
        // a browser: titles the extension has not reported are the browser's name (as in events)
        bool browserMain = browser && !Sources.Desktop.WinEventMap.IsDialogClass(d.TopLevelClassName)
            && !IsPictureInPicture(d.TopLevelTitle, d.TopLevelClassName);
        bool WindowCaption(string? caption, string? className) =>
            !Sources.Desktop.WinEventMap.IsDialogClass(className ?? d.TopLevelClassName)
            && !IsPictureInPicture(caption, className ?? d.TopLevelClassName)
            && (className != null || browserMain);
        if (browser)
            name = privacy.TableTitle(exe, name, d.ControlType == "Window" ? WindowCaption(name, d.ClassName)
                : d.ControlType == "TabItem" || browserMain && name == d.TopLevelTitle, d.TopLevelPid);
        var title = ai != null ? ai.Name
            : browser && privacy.AiSiteOfTitle(exe, d.TopLevelTitle, d.TopLevelPid) is { } site ? site
            : browser ? privacy.TableTitle(exe, d.TopLevelTitle, browserMain, d.TopLevelPid)
            : d.TopLevelTitle;
        // a browser: AI chat tab titles in its names are replaced by the site's name (the table is not time-boxed)
        var aiScrub = browser ? privacy.Options.AiTabTitles?.StoreKey(exe, d.TopLevelPid)
            : PrivacyFilter.IsShell(exe) ? Sources.Lineage.AiTabTitles.AnyBrowser : null;
        // the address-bar dropdown (history, open tabs, suggestions): no names at or below it
        int popup = d.Path?.ToList().FindIndex(p => PrivacyFilter.IsOmniboxPopup(exe, p.ClassName)) ?? -1;
        if (popup >= 0 || PrivacyFilter.IsOmniboxPopup(exe, d.ClassName)) name = null;
        var descriptor = new ElementDescriptor(
            Opt(privacy.Text(PrivacyFilter.DomId(exe, d.AutomationId))), Opt(privacy.Text(name, aiScrub)), Opt(d.ControlType), Opt(privacy.Text(d.ClassName)), Opt(d.FrameworkId),
            d.Path == null ? FSharpOption<FSharpList<PathStep>>.None
                : FSharpOption<FSharpList<PathStep>>.Some(ListModule.OfSeq(d.Path.Select((p, i) => privacy.RedactAiStep(popup >= 0 && i >= popup ? p with { Name = null }
                    : browser ? p with { Name = privacy.TableTitle(exe, p.Name, p.ControlType == "Window" ? WindowCaption(p.Name, p.ClassName)
                        : p.ControlType == "TabItem" || browserMain && (PrivacyFilter.IsBrowserRoot(i, p.ControlType) || p.Name == d.TopLevelTitle),
                        d.TopLevelPid) } : p, exe, aiScrub).ToSchema()))),
            new TopLevel(exe, Opt(d.TopLevelClassName), Opt(privacy.Text(title, aiScrub))));
        var others = aliases?.AliasesOf(r) is { Count: > 0 } a
            ? FSharpOption<FSharpList<string>>.Some(ListModule.OfSeq(a))
            : FSharpOption<FSharpList<string>>.None;
        return new ElementEntry(r, DurableRefModule.create(recordingId, r), descriptor, first, last, others);
    }

    private static bool IsPictureInPicture(string? title, string? className) =>
        className?.Contains("PictureInPicture", StringComparison.OrdinalIgnoreCase) == true
        || string.Equals(title, "Picture in picture", StringComparison.OrdinalIgnoreCase)
        || string.Equals(title, "Picture-in-picture", StringComparison.OrdinalIgnoreCase);

    private static FSharpOption<string> Opt(string? s) => string.IsNullOrEmpty(s) ? FSharpOption<string>.None : FSharpOption<string>.Some(s);
}
