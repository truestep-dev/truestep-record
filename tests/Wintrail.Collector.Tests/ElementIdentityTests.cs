using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>One element identity for web content seen by UI Automation and by the browser probe
/// (docs/browser.md#one-element-identity): page-relative UIA paths, tab mapping, aliasing.</summary>
public class ElementIdentityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 11, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp Edge = new(6120, "msedge.exe", "受注 [number] - 受注管理", "Chromium");
    private static readonly RawApp EdgeWindow = new(6120, "msedge.exe", "受注 1234567 - 受注管理 - Microsoft Edge", "Chromium");
    private const int Button = UiaIds.ButtonType, Group = 50026, Doc = UiaIds.DocumentType, Pane = UiaIds.PaneType, Edit = UiaIds.EditType, ToolBar = 50021;

    // ---- paths: web content is Document-relative ----

    private static List<AncestorFact> WebButtonChain() =>
    [
        new(Button, "issue", "請求書発行", null, 0),
        new(Group, "invoiceForm", null, null, 0),
        new(Doc, null, "受注 [number] - 受注管理", "", 0, HasValue: true),
        new(Pane, null, null, "Chrome_RenderWidgetHostHWND", 0x20),
        new(Pane, null, "Microsoft Edge", "BrowserRootView", 0),
        new(UiaIds.WindowType, null, "受注 - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
    ];

    [Fact]
    public void WebContentPathsAreRebasedOntoTheDocumentInBrowsersOnly()
    {
        var web = PathBuilder.Build(WebButtonChain(), 0x10, browser: true, out bool isWeb)!;
        Assert.True(isWeb);
        Assert.Equal("/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']", PathStepInfo.Render(web));

        // the same chain outside a browser: window-relative as before
        var full = PathBuilder.Build(WebButtonChain(), 0x10, browser: false, out bool notWeb)!;
        Assert.False(notWeb);
        Assert.StartsWith("/Pane[@Name='Microsoft Edge']/Pane/Document/Group", PathStepInfo.Render(full));
        Assert.Equal(PathStepInfo.Render(full), PathStepInfo.Render(PathBuilder.Build(WebButtonChain(), 0x10)!));
    }

    [Fact]
    public void BrowserUiStaysWindowRelativeAndTheDocumentItselfIsThePage()
    {
        // the address bar: no Document above it
        List<AncestorFact> omnibox =
        [
            new(Edit, "view_1012", "Address and search bar", null, 0, HasValue: true),
            new(ToolBar, null, null, null, 0),
            new(Pane, null, "Microsoft Edge", "BrowserRootView", 0),
            new(UiaIds.WindowType, null, "x - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
        ];
        var bar = PathBuilder.Build(omnibox, 0x10, browser: true, out bool web)!;
        Assert.False(web);
        Assert.EndsWith("/Edit[@AutomationId='view_1012']", PathStepInfo.Render(bar));

        // the page itself (a click on the page's background)
        var page = PathBuilder.Build(WebButtonChain().Skip(2).ToList(), 0x10, browser: true, out bool pageWeb)!;
        Assert.True(pageWeb);
        Assert.Empty(page);

        // an iframe's content: the innermost Document is its root, like the probe's per-frame paths
        var frame = new List<AncestorFact> { new(Button, null, "OK", null, 0), new(Doc, null, null, null, 0), new(Group, "frameHost", null, null, 0) };
        frame.AddRange(WebButtonChain().Skip(2));
        Assert.Equal("/Button[@Name='OK']", PathStepInfo.Render(PathBuilder.Build(frame, 0x10, browser: true, out _)!));
    }

    [Fact]
    public void RegistryRemembersThatAPathIsPageRelative()
    {
        var refs = new RefRegistry();
        var info = new ElementInfo { Pid = 6120, RuntimeId = "42.7", ControlTypeId = Button, Name = "請求書発行", AutomationId = "issue" };
        var s0 = DesktopEvents.ElementSubject(info, refs, "w1", "msedge.exe");
        Assert.False(s0.WebContent);
        refs.SetPath(s0.Ref!, PathBuilder.Build(WebButtonChain(), 0x10, true, out bool web)!, web);
        // a later description without a path (a UIA subscription event) keeps the path and the flag
        var s1 = DesktopEvents.ElementSubject(info, refs, "w1", "msedge.exe");
        Assert.True(s1.WebContent);
        Assert.True(refs.IsWebContent(s1.Ref!));
        Assert.Equal("/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']", s1.Path);
    }

    // ---- which tab a browser window shows ----

    [Fact]
    public void WindowsAreMappedToTabsByTitleThenByRecency()
    {
        var tabs = new BrowserTabs();
        tabs.Note(6120, "t1", "受注一覧 - 受注管理", T0);
        tabs.Note(6120, "t2", "受注 [number] - 受注管理", T0.AddSeconds(5));
        tabs.Note(7000, "t3", "Other", T0.AddSeconds(9));
        Assert.Equal("t1", tabs.TabFor(6120, "受注一覧 - 受注管理 - Microsoft Edge"));
        // the window title is raw; the tab's title was redacted like every title (7+ digits): compared redacted
        Assert.Equal("t2", tabs.TabFor(6120, "受注 1234567 - 受注管理 - Microsoft Edge"));
        Assert.Null(tabs.TabFor(6120, "Settings - Microsoft Edge"));      // a title that matches no tab: unknown
        Assert.Equal("t2", tabs.TabFor(6120, null));                       // no title: the tab acted in last
        Assert.Null(tabs.TabFor(1234, "x"));
    }

    // ---- aliasing ----

    private static RawEvent DomClick(string elementRef = "e5", string? name = "請求書発行", string? id = "issue",
        string path = "/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']") =>
        new(SourceNames.Browser, T0, "click", new RawSubject("Element")
        {
            Ref = elementRef, TopLevelRef = "t1", ControlType = "Button", Name = name, AutomationId = id, Path = path,
            Url = "https://orders.example.com/orders/:id",
        })
        { App = Edge, Payload = new JsonObject { ["kind"] = "Input" } };

    private static FusedEvent Uia(string verb, string elementRef, string? name, string? id, string? path, bool web = true, int ms = 50) =>
        new(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(ms), verb, new RawSubject("Element")
        {
            Ref = elementRef, TopLevelRef = "w9", ControlType = "Button", Name = name, AutomationId = id, Path = path, WebContent = web,
        })
        { App = EdgeWindow }, [SourceNames.Uia], 1);

    [Fact]
    public void AUiaElementOfWebContentTakesTheDomRefAndTheTab()
    {
        var a = new ElementAliases();
        a.Learn(new RawEvent(SourceNames.Browser, T0.AddSeconds(-5), "tab_activate", new RawSubject("Window") { Ref = "t1", Name = Edge.Title }) { App = Edge });
        a.Learn(DomClick());
        var invoke = a.Apply(Uia("invoke", "e4", "請求書発行", "issue", "/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']"));
        Assert.Equal("e5", invoke.Event.Subject.Ref);
        Assert.Equal("t1", invoke.Event.Subject.TopLevelRef);
        Assert.Contains("e4", invoke.Event.Subject.AncestorRefs);
        Assert.Equal(["e4"], a.AliasesOf("e5"));
        Assert.Equal("e5", a.CanonicalOf("e4"));
        // from now on, events of the UIA element use the DOM ref, also when they do not say they are web content
        var focus = a.Apply(Uia("focus", "e4", null, null, null, web: false, ms: 900));
        Assert.Equal("e5", focus.Event.Subject.Ref);
        Assert.Equal(1, a.Matched);
    }

    [Theory]
    [InlineData("/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']", null, null, "path")]
    [InlineData("/Pane/Group/Button", "issue", null, "automationId")]
    [InlineData(null, null, "請求書発行", "name")]
    public void MatchRulesInOrder(string? path, string? id, string? name, string rule)
    {
        var s = new RawSubject("Element") { Ref = "e4", ControlType = "Button", Path = path, AutomationId = id, Name = name };
        var m = ElementAliases.Match(s, [("e5", "Button", "issue", "請求書発行", "/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']"),
                                         ("e6", "Button", null, "削除", "/Group[@AutomationId='invoiceForm']/Button[@Name='削除']")]);
        Assert.Equal(new DomMatch("e5", rule), m);
    }

    [Fact]
    public void AmbiguousOrOtherTypedCandidatesAreNotMatched()
    {
        var dom = new List<(string, string?, string?, string?, string?)>
        {
            ("e5", "Button", null, "削除", "/Table/DataItem/Button[@Name='削除']"),
            ("e6", "Button", null, "削除", "/Table/DataItem/Button[@Name='削除']"),
            ("e7", "Hyperlink", "help", "Help", "/Hyperlink[@AutomationId='help']"),
        };
        Assert.Null(ElementAliases.Match(new RawSubject("Element") { ControlType = "Button", Name = "削除", Path = "/Table/DataItem/Button[@Name='削除']" }, dom));
        Assert.Null(ElementAliases.Match(new RawSubject("Element") { ControlType = "Button", AutomationId = "help" }, dom));
        Assert.Null(ElementAliases.Match(new RawSubject("Element") { ControlType = "Button" }, dom));
    }

    [Fact]
    public void ContentNamesAreNeverUsedToMatch()
    {
        // a link named by its text inside the value window: outside it the name is page data
        var a = new ElementAliases();
        a.Learn(DomClick("e5", name: "佐藤 太郎", id: null, path: "/Table/Hyperlink[@Name='佐藤 太郎']") with
        {
            Subject = DomClick().Subject with
            {
                Ref = "e5", ControlType = "Hyperlink", Name = "佐藤 太郎", AutomationId = null, Path = "/Table/Hyperlink[@Name='佐藤 太郎']",
                HasContentNames = true, LabelOnlyName = null, LabelOnlyPath = "/Table/Hyperlink",
            },
        });
        var uia = Uia("focus", "e4", "佐藤 太郎", null, "/Table/Hyperlink[@Name='佐藤 太郎']") is var f
            ? f with { Event = f.Event with { Subject = f.Event.Subject with { ControlType = "Hyperlink" } } } : null!;
        Assert.Equal("e4", a.Apply(uia).Event.Subject.Ref);
    }

    [Fact]
    public void NonWebElementsAndOtherApplicationsAreLeftAlone()
    {
        var a = new ElementAliases();
        a.Learn(DomClick());
        var bar = Uia("focus", "e8", "請求書発行", "issue", "/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']", web: false);
        Assert.Same(bar, a.Apply(bar));                                  // browser UI: not web content
        var other = new FusedEvent(new RawEvent(SourceNames.Uia, T0, "invoke", new RawSubject("Element") { Ref = "e9", ControlType = "Button", AutomationId = "issue", WebContent = true })
            { App = new RawApp(3172, "SampleOrderApp.exe") }, [SourceNames.Uia], 1);
        Assert.Equal("e9", a.Apply(other).Event.Subject.Ref);           // no tab of that process
    }

    [Fact]
    public void AFusedClickMakesTheHookRefAnAliasAndTheUiaInvokeIsTheSamePress()
    {
        var fusion = new FusionStage();
        fusion.Push(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", WebContent = true })
            { App = EdgeWindow, AlsoFrom = [SourceNames.Uia], Payload = new JsonObject { ["kind"] = "Input" } });
        fusion.Push(DomClick() with { Time = T0.AddMilliseconds(5) });
        var click = Assert.Single(fusion.FlushAll());
        Assert.Equal(["e4"], click.Event.Subject.AliasRefs);

        var a = new ElementAliases();
        var enc = new EventEncoder("rec-x");
        var c = enc.Encode(a.Apply(click));
        Assert.Equal("e5", (string?)c["subject"]!["ref"]);
        Assert.Equal(["e4"], a.AliasesOf("e5"));
        // UI Automation's invoke of the same button (not web content as far as the registry knows yet)
        var invoke = enc.Encode(a.Apply(Uia("invoke", "e4", "請求書発行", null, null, web: false)));
        Assert.Equal("e5", (string?)invoke["subject"]!["ref"]);
        Assert.Equal("sameElement", (string?)invoke["causeConfidence"]);
    }

    private sealed class Catalog : IElementCatalog
    {
        public ElementDescription? Describe(string localRef) => localRef switch
        {
            "e5" => new ElementDescription("issue", "請求書発行", "Button", null, "DOM",
                [new PathStepInfo("Group", AutomationId: "invoiceForm"), new PathStepInfo("Button", AutomationId: "issue")], "msedge.exe"),
            "e4" => new ElementDescription("issue", "請求書発行", "Button", null, "Chrome",
                [new PathStepInfo("Group", AutomationId: "invoiceForm"), new PathStepInfo("Button", AutomationId: "issue")], "msedge.exe", WebContent: true),
            _ => null,
        };
    }

    [Fact]
    public async Task ThePipelineWritesCanonicalRefsAndTheElementTableListsAliases()
    {
        var saved = new List<Wintrail.Schema.ElementEntry>();
        var events = new List<RawEvent>
        {
            new(SourceNames.Browser, T0.AddSeconds(-1), "tab_activate", new RawSubject("Window") { Ref = "t1", Name = Edge.Title, Url = "https://orders.example.com/orders/:id" }) { App = Edge },
            DomClick(),
            // the catalog knows e4 is web content; the event itself does not say so (a UIA subscription event)
            new(SourceNames.Uia, T0.AddMilliseconds(40), "invoke", new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", AutomationId = "issue" }) { App = EdgeWindow },
        };
        var sw = new StringWriter();
        using (var writer = new JsonlWriter(sw))
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await new RecordingPipeline([new ListSource(events)], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, AllowedDomains = new Wintrail.Browser.DomainList(["orders.example.com"]) },
                Elements = new Catalog(),
                SaveElements = t => saved.AddRange(t.elements),
            }, writer).RunAsync(cts.Token);
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        var click = lines.Single(l => (string?)l["verb"] == "click");
        var invoke = lines.Single(l => (string?)l["verb"] == "invoke");
        Assert.Equal("e5", (string?)invoke["subject"]!["ref"]);
        Assert.Equal("t1", (string?)invoke["subject"]!["topLevelRef"]);
        Assert.Equal((long)click["seq"]!, (long)invoke["causedBy"]!);
        Assert.Equal("sameElement", (string?)invoke["causeConfidence"]);
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        var e5 = Assert.Single(saved, e => e.@ref == "e5");
        Assert.Equal(["e4"], e5.aliases.Value);
        Assert.DoesNotContain(saved, e => e.@ref == "e4");     // never written under its own ref
    }

    private sealed class ListSource(IReadOnlyList<RawEvent> events) : ISource
    {
        public string Name => SourceNames.Browser;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events) await output.WriteAsync(e, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
