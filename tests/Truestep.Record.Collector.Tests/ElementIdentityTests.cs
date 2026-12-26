using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>One element identity for web content seen by UI Automation and by the browser probe
/// (docs/browser.md#one-element-identity): page-relative UIA paths, tab mapping, conservative aliasing.</summary>
public class ElementIdentityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 11, 0, 0, TimeSpan.FromHours(9));
    private const string PageTitle = "受注 [number] - 受注管理";
    private static readonly RawApp Edge = new(6120, "msedge.exe", PageTitle, "Chromium");
    private static readonly RawApp EdgeWindow = new(6120, "msedge.exe", "受注 1234567 - 受注管理 - Microsoft Edge", "Chromium");
    private const int Button = UiaIds.ButtonType, Group = 50026, Doc = UiaIds.DocumentType, Pane = UiaIds.PaneType, Edit = UiaIds.EditType, ToolBar = 50021;
    private const string Rwhh = PathBuilder.RenderWidgetHostClass;
    private const string IssuePath = "/Group[@AutomationId='invoiceForm']/Button[@AutomationId='issue']";

    // ---- paths: web content is relative to the tab's top-level document ----

    private static List<AncestorFact> WebButtonChain() =>
    [
        new(Button, "issue", "請求書発行", null, 0),
        new(Group, "invoiceForm", null, null, 0),
        new(Doc, null, "受注 1234567 - 受注管理", "", 0, HasValue: true),
        new(Pane, null, null, Rwhh, 0x20),
        new(Pane, null, "Microsoft Edge", "BrowserRootView", 0),
        new(UiaIds.WindowType, null, "受注 - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
    ];

    [Fact]
    public void WebContentPathsAreRebasedOntoTheDocumentUnderTheRenderWidgetHost()
    {
        var web = PathBuilder.Build(WebButtonChain(), 0x10, browser: true, out var root)!;
        Assert.Equal(new WebRoot(false, "受注 1234567 - 受注管理"), root);
        Assert.Equal(IssuePath, PathStepInfo.Render(web));

        // the same chain outside a browser: window-relative as before
        var full = PathBuilder.Build(WebButtonChain(), 0x10, browser: false, out var none)!;
        Assert.Null(none);
        Assert.StartsWith("/Pane[@Name='Microsoft Edge']/Pane/Document/Group", PathStepInfo.Render(full));
    }

    [Fact]
    public void ADocumentNotDirectlyUnderTheRenderWidgetHostIsNotAPage()
    {
        // a role=document region, or a Document without Chromium's render widget host window above it: not certain
        List<AncestorFact> region =
        [
            new(Button, "ok", "OK", null, 0),
            new(Doc, null, "Help", null, 0),
            new(Pane, null, null, "SomeOtherHost", 0x20),
            new(UiaIds.WindowType, null, "x - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
        ];
        Assert.NotNull(PathBuilder.Build(region, 0x10, true, out var root));
        Assert.Null(root);                                            // window-relative, never aliased
        // the address bar: no Document at all
        List<AncestorFact> omnibox =
        [
            new(Edit, "view_1012", "Address and search bar", null, 0, HasValue: true),
            new(ToolBar, null, null, null, 0),
            new(Pane, null, "Microsoft Edge", "BrowserRootView", 0),
            new(UiaIds.WindowType, null, "x - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
        ];
        Assert.EndsWith("/Edit[@AutomationId='view_1012']", PathStepInfo.Render(PathBuilder.Build(omnibox, 0x10, true, out var bar)!));
        Assert.Null(bar);
    }

    // Edge 158: hit-testing reaches the page through the browser's view panes, the document has the root web area id
    private static List<AncestorFact> Edge158ClickChain() =>
    [
        new(Button, "issue", "請求書発行", null, 0),
        new(Group, "invoiceForm", null, null, 0),
        new(Doc, "RootWebArea", "受注 1234567 - 受注管理", null, 0, HasValue: true),
        new(Pane, null, null, "View", 0),
        new(Pane, null, null, "MultiContentsView", 0),
        new(Pane, null, null, "SidebarContentsSplitView", 0),
        new(Pane, null, null, "SidebarContentsSplitView", 0),
        new(Pane, null, null, "SidebarContentsSplitView", 0),
        new(Pane, null, null, "BrowserView", 0),
        new(Pane, null, null, "EdgeBrowserFrameViewWin", 0),
        new(Pane, null, null, "NonClientView", 0),
        new(Pane, null, "受注 1234567 - 受注管理 - Microsoft Edge", "BrowserRootView", 0),
        new(UiaIds.WindowType, null, "受注 1234567 - 受注管理 - Profile 1 - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
    ];

    // Edge 158: a UIA event raised on the render widget host window's own provider: the document is that window
    private static List<AncestorFact> Edge158EventChain() =>
    [
        new(Button, "issue", "請求書発行", null, 0),
        new(Group, "invoiceForm", null, null, 0),
        new(Doc, null, "受注 1234567 - 受注管理", Rwhh, 0x20, HasValue: true),
        new(UiaIds.WindowType, null, "受注 1234567 - 受注管理 - Profile 1 - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
    ];

    [Fact]
    public void Edge158PathsAreRebasedOntoThePageWhicheverWayTheDocumentWasReached()
    {
        var click = PathBuilder.Build(Edge158ClickChain(), 0x10, browser: true, out var clickRoot)!;
        var value = PathBuilder.Build(Edge158EventChain(), 0x10, browser: true, out var valueRoot)!;
        Assert.Equal(IssuePath, PathStepInfo.Render(click));
        Assert.Equal(IssuePath, PathStepInfo.Render(value));          // one path for click and value events
        Assert.Equal(new WebRoot(false, "受注 1234567 - 受注管理"), clickRoot);
        Assert.Equal(clickRoot, valueRoot);
        // the browser's own UI in the same wrapper panes (no root web area): window-relative
        var toolbar = Edge158ClickChain().Skip(3).ToList();
        toolbar.Insert(0, new(Button, null, "Settings and more", "BrowserAppMenuButton", 0));
        Assert.NotNull(PathBuilder.Build(toolbar, 0x10, true, out var ui));
        Assert.Null(ui);
    }

    [Fact]
    public void Edge158FramesAndFakeRootIdsStayStepsOfThePath()
    {
        // an iframe's document is a root web area too: the outermost one is the page, the frame is marked
        var frame = new List<AncestorFact> { new(Button, null, "OK", null, 0), new(Doc, "RootWebArea", "Frame", null, 0), new(Group, "frameHost", null, null, 0) };
        frame.AddRange(Edge158ClickChain().Skip(2));
        var path = PathBuilder.Build(frame, 0x10, browser: true, out var root)!;
        Assert.Equal("/Group[@AutomationId='frameHost']/Document[@AutomationId='RootWebArea']/Button[@Name='OK']", PathStepInfo.Render(path));
        Assert.True(root!.InFrame);
        Assert.Equal("受注 1234567 - 受注管理", root.Name);
        // a page's own role=document region with id="RootWebArea" under the real root: not the page
        var fake = new List<AncestorFact> { new(Button, null, "OK", null, 0), new(Doc, "RootWebArea", "Help", null, 0) };
        fake.AddRange(Edge158EventChain().Skip(2));
        PathBuilder.Build(fake, 0x10, true, out var real);
        Assert.Equal("受注 1234567 - 受注管理", real!.Name);
        // a web element's class name is not a window: without a window handle it is not the render widget host
        List<AncestorFact> spoof = [new(Button, null, "OK", null, 0), new(Doc, null, "x", Rwhh, 0), new(Pane, null, null, "View", 0), new(UiaIds.WindowType, null, "x - Microsoft Edge", "Chrome_WidgetWin_1", 0x10)];
        PathBuilder.Build(spoof, 0x10, true, out var none);
        Assert.Null(none);
    }

    /// <summary>A click both the hook (in window w9) and the page (in tab <paramref name="tab"/>, titled
    /// <paramref name="title"/>) reported.</summary>
    private static FusedEvent FusedClick(string tab = "t1", string title = PageTitle)
    {
        var click = Dom("click");
        click = click with
        {
            App = Edge with { Title = title },
            Subject = click.Subject with { TopLevelRef = tab, FusedWith = new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", Name = "請求書発行" } },
        };
        return new FusedEvent(click, [SourceNames.Browser, SourceNames.Input], 1);
    }

    private static RawEvent TitledTab(string tab, string title, double at = -5) =>
        new(SourceNames.Browser, T0.AddSeconds(at), "tab_activate", new RawSubject("Window") { Ref = tab, Name = title, Frame = 0, Document = "" }) { App = Edge with { Title = title } };

    [Fact]
    public void AProfileWindowIsMappedAndAliasedButNotAfterItsTitleShowsAnotherPage()
    {
        const string profileTitle = "受注 1234567 - 受注管理 - Profile 1 - Microsoft\u200b Edge";
        var a = new ElementAliases(new Catalog().Web("e4"));
        a.Learn(Tab());
        a.Apply(Foreground(title: profileTitle));
        // a tab activation alone does not establish a profile segment
        a.Apply(Fused(Tab()));
        Assert.Null(a.TabOfWindow("w9"));
        // a fused click does; then the window is linked and its UIA elements are aliased
        var click = FusedClick();
        a.Learn(click.Event);
        a.Apply(click);
        Assert.Equal("t1", a.TabOfWindow("w9"));
        a.Learn(Dom("click"));
        var profiled = Uia("invoke", "e4", "請求書発行", "issue", IssuePath);
        profiled = profiled with { Event = profiled.Event with { App = EdgeWindow with { Title = profileTitle } } };
        Assert.Equal(("e5", "t1"), (a.Apply(profiled).Event.Subject.Ref, a.Apply(profiled).Event.Subject.TopLevelRef));
        // once known, a tab activation in a window of that profile links it too
        a.Apply(Fused(TabLeave(-0.5)));
        a.Apply(Foreground(title: profileTitle, at: 0.5));
        a.Apply(Fused(Tab() with { Time = T0.AddSeconds(1) }));
        Assert.Equal("t1", a.TabOfWindow("w9"));

        // linked without a profile: a later title "<tab title> - X - Microsoft Edge" is another page ("… - X"), not a profile
        var b = Learned(new Catalog().Web("e4"), Dom("click"));
        Assert.Equal("t1", b.TabOfWindow("w9"));
        var other = Uia("invoke", "e4", "請求書発行", "issue", IssuePath);
        other = other with { Event = other.Event with { App = EdgeWindow with { Title = "受注 1234567 - 受注管理 - 印刷 - Microsoft Edge" } } };
        Assert.Equal(("e4", "w9"), (b.Apply(other).Event.Subject.Ref, b.Apply(other).Event.Subject.TopLevelRef));
    }

    [Fact]
    public void ALearnedProfileIsReportedAndForgottenWithTheBrowsersLastWindow()
    {
        var learned = new List<(string, string)>();
        var a = new ElementAliases(new Catalog().Web("e4", root: "Orders")) { ProfileLearned = (app, p) => learned.Add((app.Exe, p)) };
        a.Learn(TitledTab("t1", "Orders"));
        a.Apply(Foreground(title: "Orders - Profile 1 - Microsoft Edge"));
        var click = FusedClick("t1", "Orders");
        a.Learn(click.Event);
        a.Apply(click);
        Assert.Equal([("msedge.exe", "Profile 1")], learned);
        // known: a tab activation links another window of that profile
        a.Apply(Foreground("w7", "Orders - Profile 1 - Microsoft Edge", at: 0.5));
        a.Apply(Fused(TitledTab("t1", "Orders", at: 1)));
        Assert.Equal("t1", a.TabOfWindow("w7"));
        // both windows destroyed: the process may be gone (its pid reused), the profile is learned again
        foreach (var w in new[] { "w9", "w7" })
            a.Apply(new FusedEvent(new RawEvent(SourceNames.WinEvent, T0.AddSeconds(2), "window_destroy", new RawSubject("Window") { Ref = w }) { App = EdgeWindow }, [SourceNames.WinEvent], 1));
        a.Apply(Foreground("w5", "Orders - Profile 1 - Microsoft Edge", at: 3));
        a.Apply(Fused(TitledTab("t1", "Orders", at: 3.5)));
        Assert.Null(a.TabOfWindow("w5"));
    }

    [Fact]
    public void AnAmbiguousProfileSegmentDoesNotLinkAWindow()
    {
        // tab "Orders"; the window shows "Orders - Sato - Microsoft Edge": the page "Orders - Sato" or "Orders" in profile "Sato"
        var a = new ElementAliases(new Catalog().Web("e4", root: "Orders"));
        a.Learn(TitledTab("t1", "Orders"));
        a.Apply(Foreground(title: "Orders - Sato - Microsoft Edge"));
        a.Apply(Fused(TitledTab("t1", "Orders")));
        Assert.Null(a.TabOfWindow("w9"));                              // weak evidence, profile not known

        // another reported tab has the window's whole title: an exact match wins, even over a fused click
        var b = new ElementAliases(new Catalog().Web("e4", root: "Orders"));
        b.Learn(TitledTab("t2", "Orders - Sato", at: -7));
        b.Learn(TitledTab("t1", "Orders"));
        b.Apply(Foreground(title: "Orders - Sato - Microsoft Edge"));
        var click = FusedClick("t1", "Orders");
        b.Learn(click.Event);
        b.Apply(click);
        Assert.Null(b.TabOfWindow("w9"));

        // a process whose profile is known: another profile segment, or none, is not linked by weaker evidence
        var c = new ElementAliases(new Catalog().Web("e4", root: "Orders"));
        c.Learn(TitledTab("t1", "Orders"));
        c.Apply(Foreground(title: "Orders - Profile 1 - Microsoft Edge"));
        var first = FusedClick("t1", "Orders");
        c.Learn(first.Event);
        c.Apply(first);
        Assert.Equal("t1", c.TabOfWindow("w9"));
        foreach (var title in new[] { "Orders - Sato - Microsoft Edge", "Orders - Microsoft Edge" })
        {
            c.Apply(Foreground("w7", title, at: 0.5));
            c.Apply(Fused(TitledTab("t1", "Orders", at: 1)));
            Assert.Null(c.TabOfWindow("w7"));
        }
    }

    [Fact]
    public void TwoTabsWithTheSameTitleInAProfileWindowAreNotMergedWrongly()
    {
        // t1 "Dashboard" on an allowed site is linked; then a tab of a site that is not allowed, also titled "Dashboard",
        // comes to the front (the probe reports only that a tab it does not report is in front): no alias, no tab
        var a = new ElementAliases(new Catalog().Web("e4", root: "Dashboard").Web("e7", root: "Dashboard"));
        a.Learn(Tab(title: "Dashboard"));
        a.Apply(Foreground(title: "Dashboard - Profile 1 - Microsoft Edge"));
        var click = FusedClick("t1", "Dashboard");
        a.Learn(click.Event);
        a.Apply(click);
        Assert.Equal("t1", a.TabOfWindow("w9"));
        a.Learn(Dom("click") with { App = Edge with { Title = "Dashboard" } });
        a.Apply(Fused(TabLeave(-1)));
        Assert.Null(a.TabOfWindow("w9"));
        var invoke = Uia("invoke", "e7", "請求書発行", "issue", IssuePath);
        invoke = invoke with { Event = invoke.Event with { App = EdgeWindow with { Title = "Dashboard - Profile 1 - Microsoft Edge" } } };
        Assert.Equal(("e7", "w9"), (a.Apply(invoke).Event.Subject.Ref, a.Apply(invoke).Event.Subject.TopLevelRef));
    }

    private const string DashboardCaption = "Dashboard and 1 more page - Profile 1 - Microsoft​ Edge";
    private const string QPath = "/Group/Edit[@AutomationId='q']";

    private static FusedEvent Caption(string title, double at)
    {
        var f = Foreground(title: title, at: at);
        return f with { Event = f.Event with { Verb = "title_change" } };
    }

    private static FusedEvent DashboardInput(string verb, string element, int ms, string title = DashboardCaption, string? chord = null) =>
        Fused(new RawEvent(chord == null ? SourceNames.Uia : SourceNames.Input, T0.AddMilliseconds(ms), verb,
            new RawSubject("Element") { Ref = element, TopLevelRef = "w9", AutomationId = "q", Path = QPath, ControlType = "Edit" })
        { App = EdgeWindow with { Title = title }, Payload = chord == null ? null : new JsonObject { ["keys"] = chord } });

    private static ElementAliases LinkedDashboard()
    {
        var a = new ElementAliases(new Catalog().Web("e4", "Dashboard").Web("e7", "Dashboard").Web("e8", "Dashboard"));
        a.Apply(Foreground(title: DashboardCaption));
        a.Learn(TitledTab("t1", "Dashboard"));
        var fused = FusedClick("t1", "Dashboard");
        a.Apply(fused with { Event = fused.Event with { Subject = fused.Event.Subject with
        {
            FusedWith = fused.Event.Subject.FusedWith! with { Ref = "e99" },
        } } });
        a.Learn(Dom("focus", "e20", "Search", "q", QPath, "Edit", at: -1) with { App = Edge with { Title = "Dashboard" } });
        return a;
    }

    [Theory]
    [InlineData("Ctrl+Tab")]
    [InlineData("Ctrl+Shift+Tab")]
    [InlineData("Ctrl+PageUp")]
    [InlineData("Ctrl+PageDown")]
    [InlineData("Ctrl+W")]
    [InlineData("Ctrl+F4")]
    [InlineData("Ctrl+T")]
    [InlineData("Ctrl+Shift+T")]
    [InlineData("Ctrl+D1")]
    [InlineData("Ctrl+D2")]
    [InlineData("Ctrl+D3")]
    [InlineData("Ctrl+D4")]
    [InlineData("Ctrl+D5")]
    [InlineData("Ctrl+D6")]
    [InlineData("Ctrl+D7")]
    [InlineData("Ctrl+D8")]
    [InlineData("Ctrl+D9")]
    [InlineData("Ctrl+NumPad1")]
    [InlineData("Ctrl+NumPad2")]
    [InlineData("Ctrl+NumPad3")]
    [InlineData("Ctrl+NumPad4")]
    [InlineData("Ctrl+NumPad5")]
    [InlineData("Ctrl+NumPad6")]
    [InlineData("Ctrl+NumPad7")]
    [InlineData("Ctrl+NumPad8")]
    [InlineData("Ctrl+NumPad9")]
    public void SameTitleDashboardSwitchesWithMissingLeaveKeepInputOnTheCorrectTab(string chord)
    {
        var a = LinkedDashboard();
        void Check(string verb, string raw, int ms, string expected, string top)
        {
            var s = a.Apply(DashboardInput(verb, raw, ms)).Event.Subject;
            Assert.Equal((expected, top), (s.Ref, s.TopLevelRef));
        }

        Check("key", "e4", 0, "e20", "t1");
        // The unreported tab passes through a new-tab caption, then gets the same Dashboard caption.
        a.Apply(Caption("New tab and 1 more page - Profile 1 - Microsoft Edge", 0.2));
        a.Apply(Caption(DashboardCaption, 0.4));
        Check("click", "e7", 600, "e7", "w9");
        Check("key", "e7", 700, "e7", "w9");
        Assert.Empty(a.AliasesOf("e7"));

        var unreported = a.Apply(DashboardInput("shortcut", "e7", 1000, chord: "Ctrl+Shift+Tab")).Event.Subject;
        Assert.Equal(("e7", "w9"), (unreported.Ref, unreported.TopLevelRef));
        var activate = TitledTab("t1", "Dashboard", at: 1.2);
        a.Learn(activate);
        a.Apply(Fused(activate));
        Check("key", "e4", 1300, "e20", "t1");

        // Another switch has no title event or browser activation. Even a reused UIA ref stays window-scoped.
        var reported = a.Apply(DashboardInput("shortcut", "e4", 2000, chord: chord)).Event.Subject;
        Assert.Equal(("e20", "t1"), (reported.Ref, reported.TopLevelRef));
        Check("focus", "e4", 2100, "e4", "w9");
        Check("click", "e7", 2200, "e7", "w9");
        Check("key", "e7", 2300, "e7", "w9");
        Assert.Equal(["e4"], a.AliasesOf("e20"));
    }

    [Theory]
    [InlineData(1.1, 1.2, "title_change", "t2")]
    [InlineData(1.2, 1.1, "title_change", "t2")]
    [InlineData(1.1, 1.2, "focus", "t2")]
    [InlineData(1.1, 1.2, "click", "t2")]
    [InlineData(1.1, 3.1, "title_change", null)]
    public void TabSwitchCanPairTheActivationWithTheNewCaption(double activateAt, double captionAt, string verb, string? expected)
    {
        const string otherCaption = "Orders - Profile 1 - Microsoft Edge";
        var a = LinkedDashboard();
        a.Apply(DashboardInput("shortcut", "e4", 1000, chord: "Ctrl+Tab"));
        var activation = TitledTab("t2", "Orders", activateAt);
        a.Learn(activation);
        if (activateAt < captionAt)
        {
            a.Apply(Fused(activation));
            Assert.Null(a.TabOfWindow("w9"));
        }
        a.Apply(verb == "title_change" ? Caption(otherCaption, captionAt)
            : DashboardInput(verb, "e7", (int)(captionAt * 1000), title: otherCaption));
        if (captionAt < activateAt) a.Apply(Fused(activation));
        Assert.Equal(expected, a.TabOfWindow("w9"));
    }

    [Theory]
    [InlineData(1.3, "t2")]
    [InlineData(3.1, null)]
    public void PendingActivationSurvivesStaleFocusAndIntermediateCaptionUntilExpiry(double captionAt, string? expected)
    {
        var a = LinkedDashboard();
        a.Apply(DashboardInput("shortcut", "e4", 1000, chord: "Ctrl+Tab"));
        var activation = TitledTab("t2", "Orders", 1.1);
        a.Learn(activation);
        a.Apply(Fused(activation));
        a.Apply(DashboardInput("focus", "e4", 1150));
        Assert.Null(a.TabOfWindow("w9"));
        a.Apply(Caption("Loading - Profile 1 - Microsoft Edge", 1.2));
        Assert.Null(a.TabOfWindow("w9"));
        a.Apply(Caption("Orders - Profile 1 - Microsoft Edge", captionAt));
        Assert.Equal(expected, a.TabOfWindow("w9"));
    }

    [Theory]
    [InlineData("t1")]
    [InlineData("t2")]
    public void BrowserFocusWithAStaleWindowCaptionKeepsThePendingActivation(string focusedTab)
    {
        var a = LinkedDashboard();
        a.Apply(DashboardInput("shortcut", "e4", 1000, chord: "Ctrl+Tab"));
        var activation = TitledTab("t2", "Orders", 1.1);
        a.Learn(activation);
        a.Apply(Fused(activation));
        var focus = TitledTab(focusedTab, focusedTab == "t2" ? "Orders" : "Dashboard", 1.2) with { Verb = "focus" };
        a.Apply(Fused(focus));
        Assert.Null(a.TabOfWindow("w9"));
        a.Apply(Caption("Orders - Profile 1 - Microsoft Edge", 1.3));
        Assert.Equal("t2", a.TabOfWindow("w9"));
    }

    [Theory]
    [InlineData("t1")]
    [InlineData("t2")]
    public void TabLeaveInvalidatesThePendingActivation(string leavingTab)
    {
        var a = LinkedDashboard();
        a.Apply(DashboardInput("shortcut", "e4", 1000, chord: "Ctrl+Tab"));
        var activation = TitledTab("t2", "Orders", 1.1);
        a.Learn(activation);
        a.Apply(Fused(activation));
        a.Apply(Fused(TabLeave(1.15, leavingTab)));
        a.Apply(Caption("Orders - Profile 1 - Microsoft Edge", 1.3));
        Assert.Null(a.TabOfWindow("w9"));
        var key = a.Apply(DashboardInput("key", "e4", 1400)).Event.Subject;
        Assert.Equal(("e4", "w9"), (key.Ref, key.TopLevelRef));
    }

    [Theory]
    [InlineData("click", true, "t1")]
    [InlineData("double_click", true, "t1")]
    [InlineData("click", false, null)]
    [InlineData("selection_change", true, null)]
    public void OnlyATabStripSelectionChangeOrAnUnselectedTabClickDropsTheLink(string verb, bool selected, string? expected)
    {
        var a = LinkedDashboard();
        var input = DashboardInput(verb, "e30", 1000);
        a.Apply(input with { Event = input.Event with { Subject = input.Event.Subject with
        {
            ControlType = "TabItem", IsSelected = selected,
        } } });
        Assert.Equal(expected, a.TabOfWindow("w9"));
    }

    [Theory]
    [InlineData("foreground")]
    [InlineData("title_change")]
    [InlineData("tab_activate")]
    [InlineData("navigate")]
    public void FrontTabChangesInvalidateAnOldLinkDespiteIdenticalTitles(string transition)
    {
        var a = LinkedDashboard();
        if (transition is "foreground" or "title_change")
            a.Apply(transition == "foreground" ? Foreground(title: DashboardCaption, at: 1) : Caption(DashboardCaption, 1));
        else
        {
            var other = TitledTab("t2", "Dashboard", 1);
            other = other with { Verb = transition, Subject = other.Subject with { Document = "d2" } };
            a.Learn(other);
            a.Apply(Fused(other));
        }
        var click = a.Apply(DashboardInput("click", "e7", 1100)).Event.Subject;
        Assert.Equal(("e7", "w9"), (click.Ref, click.TopLevelRef));
    }

    [Theory]
    [InlineData(1.15, "t1")]
    [InlineData(1.30, "t1")]
    [InlineData(3.20, "w9")]
    public void ClosingAnUnreportedTabCanPairTheTitleAndActivationInEitherOrder(double activateAt, string expected)
    {
        const string newTab = "New tab and 2 more pages - Profile 1 - Microsoft Edge";
        var a = LinkedDashboard();
        Assert.Equal("e20", a.Apply(DashboardInput("key", "e4", 10)).Event.Subject.Ref);
        a.Apply(Caption(newTab, 0.5));
        a.Apply(DashboardInput("shortcut", "e8", 1000, title: newTab, chord: "Ctrl+W"));
        var activation = TitledTab("t1", "Dashboard", activateAt);
        a.Learn(activation); // the reorder hold has already received it
        if (activateAt < 1.2) a.Apply(Fused(activation));
        a.Apply(Caption(DashboardCaption, 1.2));
        var focus = a.Apply(DashboardInput("focus", "e4", 1250)).Event.Subject;
        if (activateAt is >= 1.2 and <= 1.6) a.Apply(Fused(activation));
        var shortcut = a.Apply(DashboardInput("shortcut", "e4", 1600, chord: "Ctrl+D1")).Event.Subject;
        Assert.Equal((expected == "t1" ? "e20" : "e4", expected), (focus.Ref, focus.TopLevelRef));
        Assert.Equal((expected == "t1" ? "e20" : "e4", expected), (shortcut.Ref, shortcut.TopLevelRef));
    }

    [Fact]
    public void TheFirstShortcutAfterClosingAnUnreportedSameTitleTabTargetsTheRemainingTab()
    {
        // Reduced from Edge evidence #394–#410 (2026-11-23): Ctrl+W on the unreported Dashboard's Go, focus back on the
        // reported tab's Go, Tab, a click into q, the late tab activation, then Ctrl+1 while q has focus.
        const string single = "Dashboard - Profile 1 - Microsoft​ Edge";
        var a = LinkedDashboard();
        FusedEvent Go(string verb, string raw, int ms, string title, string? chord = null) =>
            Fused(new RawEvent(chord == null ? SourceNames.Uia : SourceNames.Input, T0.AddMilliseconds(ms), verb,
                new RawSubject("Element") { Ref = raw, TopLevelRef = "w9", AutomationId = "go", Name = "Go", ControlType = "Button" })
            { App = EdgeWindow with { Title = title }, Payload = chord == null ? null : new JsonObject { ["keys"] = chord } });

        Assert.Equal("e20", a.Apply(DashboardInput("key", "e4", 0)).Event.Subject.Ref);
        a.Apply(Caption("New tab and 1 more page - Profile 1 - Microsoft Edge", 0.2));
        a.Apply(Caption(DashboardCaption, 0.4));
        Assert.Equal("w9", a.Apply(Go("click", "e8", 600, DashboardCaption)).Event.Subject.TopLevelRef);

        a.Apply(Go("shortcut", "e8", 1000, single, chord: "Ctrl+W"));
        var goFocus = Dom("focus", "e22", "Go", "go", "/Group/Button[@AutomationId='go']", at: 1.018) with { App = Edge with { Title = "Dashboard" } };
        a.Learn(goFocus);
        a.Apply(Fused(goFocus));
        a.Apply(Caption(single, 1.038));
        a.Apply(Go("focus", "e9", 1089, single));
        a.Apply(Go("key", "e9", 1185, single, chord: "Tab"));
        var click = Dom("click", "e20", "Search", "q", QPath, "Edit", at: 1.364) with { App = Edge with { Title = "Dashboard" } };
        a.Learn(click);
        a.Apply(new FusedEvent(click with { Subject = click.Subject with { FusedWith = new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Edit", AutomationId = "q" } } },
            [SourceNames.Uia, SourceNames.Browser, SourceNames.Input], 1));
        var focus = a.Apply(DashboardInput("focus", "e4", 1438, title: single)).Event.Subject;
        var activation = TitledTab("t1", "Dashboard", 1.792);
        a.Learn(activation);
        a.Apply(Fused(activation));

        var shortcut = a.Apply(DashboardInput("shortcut", "e4", 2716, title: single, chord: "Ctrl+D1")).Event.Subject;
        Assert.Equal(("e20", "t1"), (focus.Ref, focus.TopLevelRef));
        Assert.Equal(("e20", "t1"), (shortcut.Ref, shortcut.TopLevelRef));
    }

    [Fact]
    public void NestedDocumentsKeepTheTopDocumentAsRootAndMarkTheFrame()
    {
        // an iframe: the inner Document is a step of the path, and the element is marked as inside a frame
        var frame = new List<AncestorFact> { new(Button, null, "OK", null, 0), new(Doc, null, "Frame", null, 0), new(Group, "frameHost", null, null, 0) };
        frame.AddRange(WebButtonChain().Skip(2));
        var path = PathBuilder.Build(frame, 0x10, browser: true, out var root)!;
        Assert.Equal("/Group[@AutomationId='frameHost']/Document/Button[@Name='OK']", PathStepInfo.Render(path));
        Assert.True(root!.InFrame);
        // the page itself (a click on its background)
        Assert.Empty(PathBuilder.Build(WebButtonChain().Skip(2).ToList(), 0x10, true, out var page)!);
        Assert.False(page!.InFrame);
    }

    [Fact]
    public void RegistryRemembersThePageOfAPath()
    {
        var refs = new RefRegistry();
        var info = new ElementInfo { Pid = 6120, RuntimeId = "42.7", ControlTypeId = Button, Name = "請求書発行", AutomationId = "issue" };
        var s0 = DesktopEvents.ElementSubject(info, refs, "w1", "msedge.exe");
        Assert.False(s0.WebContent);
        refs.SetPath(s0.Ref!, PathBuilder.Build(WebButtonChain(), 0x10, true, out var root)!, root);
        // a later description without a path (a UIA subscription event) keeps the path and the page
        var s1 = DesktopEvents.ElementSubject(info, refs, "w1", "msedge.exe");
        Assert.True(s1.WebContent);
        Assert.Equal(root, refs.WebRootOf(s1.Ref!));
        Assert.Equal(IssuePath, s1.Path);
    }

    // ---- which tab a browser window shows ----

    [Theory]
    [InlineData("受注一覧 - 受注管理", true)]
    [InlineData("受注一覧 - 受注管理 - Microsoft Edge", true)]
    [InlineData("受注一覧 - 受注管理 - Microsoft\u200b Edge", true)]   // Edge's zero-width space
    [InlineData("受注一覧 - 受注管理 - Google Chrome", true)]
    [InlineData("受注一覧 - 受注管理 and 2 more pages - Microsoft Edge", true)]
    [InlineData("受注一覧 - 受注管理、他 2 ページ - Microsoft Edge", true)]
    [InlineData("受注一覧 - 受注管理 - Profile 1 - Microsoft Edge", true)]  // a profile's name (several profiles)
    [InlineData("受注一覧 - 受注管理 and 1 more page - Profile 1 - Microsoft​ Edge", true)] // Edge 158
    [InlineData("受注一覧 - 受注管理 - Person 1 - Google Chrome", true)]
    [InlineData("受注一覧 - 受注管理 - a - b - Microsoft Edge", false)]   // one profile segment only
    [InlineData("受注一覧 - 受注管理 - Profile 1", false)]                // a profile without the browser's name
    [InlineData("受注一覧 - 受注管理 - anything", false)]               // not a browser suffix
    [InlineData("受注一覧 - 受注管理X - Microsoft Edge", false)]        // a prefix is not a match
    [InlineData("Settings - Microsoft Edge", false)]
    public void AWindowTitleShowsAPageTitleOnlyWithLiteralBrowserSuffixes(string windowTitle, bool shows)
    {
        Assert.Equal(shows, BrowserTabs.TitleMatches(windowTitle, "受注一覧 - 受注管理"));
        Assert.True(BrowserTabs.TitleMatches("受注 1234567 - 受注管理 - Google Chrome", PageTitle)); // compared redacted
    }

    [Fact]
    public void TheProfileSegmentIsReported()
    {
        Assert.True(BrowserTabs.TitleMatches("Dashboard and 1 more page - Profile 1 - Microsoft​ Edge", "Dashboard", out var p));
        Assert.Equal("Profile 1", p);
        Assert.True(BrowserTabs.TitleMatches("Dashboard - Microsoft Edge", "Dashboard", out var none));
        Assert.Equal("", none);
        // ambiguous on its own: a page "Dashboard - Admin" or the page "Dashboard" in profile "Admin"
        Assert.True(BrowserTabs.TitleMatches("Dashboard - Admin - Microsoft Edge", "Dashboard", out var admin));
        Assert.Equal("Admin", admin);
        Assert.False(BrowserTabs.TitleMatches("Dashboard - Microsoft Edge", "", out _));
    }

    private static FusedEvent Foreground(string window = "w9", string title = "受注 1234567 - 受注管理 - Microsoft Edge", double at = -6) =>
        new(new RawEvent(SourceNames.WinEvent, T0.AddSeconds(at), "foreground", new RawSubject("Window") { Ref = window, Name = title }) { App = EdgeWindow with { Title = title } },
            [SourceNames.WinEvent], 1);

    private static FusedEvent Fused(RawEvent e) => new(e, [e.Source], 1);

    private static RawEvent TabLeave(double at, string tab = "t1") =>
        new(SourceNames.Browser, T0.AddSeconds(at), "tab_leave", new RawSubject("Window") { Ref = tab }) { App = Edge with { Title = null } };

    [Fact]
    public void ATitleAloneNeverMapsAWindowToATab()
    {
        // the tab's title matches the window, but nothing says the window shows that tab (another tab with the same
        // title on a site that is not allowed could be in front): no tab, no matching
        var a = new ElementAliases(new Catalog().Web("e4"));
        a.Learn(Tab());
        a.Learn(Dom("click"));
        var invoke = a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath));
        Assert.Equal(("e4", "w9"), (invoke.Event.Subject.Ref, invoke.Event.Subject.TopLevelRef));
        Assert.Null(a.TabOfWindow("w9"));
    }

    [Fact]
    public void ATabThatCameToTheFrontWhileTheWindowWasInFrontMapsIt()
    {
        var a = new ElementAliases(new Catalog().Web("e4"));
        a.Learn(Tab());
        a.Apply(Foreground());
        a.Apply(Fused(Tab()));
        Assert.Equal("t1", a.TabOfWindow("w9"));
        // a tab the probe does not report comes to the front (same title or not): the mapping is gone
        a.Apply(Fused(TabLeave(-1)));
        Assert.Null(a.TabOfWindow("w9"));
        // a tab_activate while another application's window is in front maps nothing
        var b = new ElementAliases(new Catalog().Web("e4"));
        b.Learn(Tab());
        b.Apply(new FusedEvent(new RawEvent(SourceNames.WinEvent, T0.AddSeconds(-4), "foreground", new RawSubject("Window") { Ref = "w2", Name = "Excel" }) { App = new RawApp(99, "EXCEL.EXE", "Excel") }, [SourceNames.WinEvent], 1));
        b.Apply(Fused(Tab()));
        Assert.Null(b.TabOfWindow("w2"));
        // the window's title must show the tab's title as well
        var c = new ElementAliases(new Catalog().Web("e4"));
        c.Learn(Tab());
        c.Apply(Foreground(title: "Other page - Microsoft Edge"));
        c.Apply(Fused(Tab()));
        Assert.Null(c.TabOfWindow("w9"));
    }

    [Fact]
    public void OnlyATabActivationRightAfterTheWindowCameToTheFrontLinksIt()
    {
        foreach (var (fgAt, linked) in new[] { (-6.0, true), (-8.0, false), (-4.0, false) }) // 1 s after; 3 s after; before it
        {
            var a = new ElementAliases(new Catalog().Web("e4"));
            a.Learn(Tab());
            a.Apply(Foreground(at: fgAt));
            a.Apply(Fused(Tab()));                                     // at -5
            Assert.Equal(linked ? "t1" : null, a.TabOfWindow("w9"));
        }
    }

    [Fact]
    public void ATabLeaveDropsEveryWindowLinkedToThatTabOnly()
    {
        var a = new ElementAliases(new Catalog().Web("e4"));
        a.Learn(Tab());
        a.Apply(Foreground("w9"));
        a.Apply(Fused(Tab()));
        var other = Tab() with { Subject = Tab().Subject with { Ref = "t2", Name = "Other" }, App = Edge with { Title = "Other" }, Time = T0.AddSeconds(-2) };
        a.Learn(other);
        a.Apply(Foreground("w7", "Other - Microsoft Edge", at: -2.5));
        a.Apply(Fused(other));
        Assert.Equal(("t1", "t2"), (a.TabOfWindow("w9"), a.TabOfWindow("w7")));
        a.Apply(Fused(TabLeave(-1, "t1")));                       // w7 is in front, but t1 is the tab that left
        Assert.Equal(((string?)null, "t2"), (a.TabOfWindow("w9"), a.TabOfWindow("w7")));
    }

    [Fact]
    public void ANewForegroundAndActivationSupersedeAnEarlierFusedClick()
    {
        var a = new ElementAliases(new Catalog().Web("e4"));
        a.Learn(Tab());
        var t3 = Tab() with { Subject = Tab().Subject with { Ref = "t3" }, Time = T0.AddSeconds(2) }; // same title, another tab
        a.Learn(t3);
        a.Apply(Foreground(at: -10));
        var click = Dom("click");
        a.Apply(new FusedEvent(click with { Subject = click.Subject with { FusedWith = new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", Name = "請求書発行" } } },
            [SourceNames.Browser, SourceNames.Input], 1));
        a.Apply(Foreground(at: 1.5));
        a.Apply(Fused(t3));
        Assert.Equal("t3", a.TabOfWindow("w9"));
    }

    [Fact]
    public void AFusedClickMapsTheHooksWindowToThePagesTab()
    {
        var a = new ElementAliases(new Catalog().Web("e8"));
        a.Learn(Tab());
        a.Apply(Foreground(at: -10));                                  // the window and its title, nothing about tabs
        var click = Dom("click");
        a.Learn(click);
        a.Apply(new FusedEvent(click with { Subject = click.Subject with { FusedWith = new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", Name = "請求書発行" } } },
            [SourceNames.Browser, SourceNames.Input], 1));
        Assert.Equal("t1", a.TabOfWindow("w9"));
        // and the id rule works for the window's other UIA elements now
        a.Learn(Dom("focus", "e6", "Other", "other", "/Button[@AutomationId='other']"));
        Assert.Equal("e6", a.Apply(Uia("focus", "e8", "Other", "other", "/Button[@AutomationId='other']")).Event.Subject.Ref);
    }

    [Fact]
    public void AnOldTitleCannotRestoreALinkAfterAMismatch()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click"));
        var other = Uia("invoke", "e4", "請求書発行", "issue", IssuePath);
        other = other with { Event = other.Event with { App = EdgeWindow with { Title = "Settings - Microsoft Edge" } } };
        Assert.Equal(("e4", "w9"), (a.Apply(other).Event.Subject.Ref, a.Apply(other).Event.Subject.TopLevelRef));
        var back = a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject;
        Assert.Equal(("e4", "w9"), (back.Ref, back.TopLevelRef));
        // a tab_leave ends it
        a.Apply(Fused(TabLeave(1)));
        Assert.Null(a.TabOfWindow("w9"));
        Assert.Equal("w9", a.Apply(Uia("invoke", "e7", "x", "x", "/Group/Button[@AutomationId='x']")).Event.Subject.TopLevelRef);
    }

    /// <summary>The extension was paused (or its service worker restarted) while the user switched the window to another
    /// tab: its tab_leave never came. The link is suspended only for a few seconds of mismatching titles, then dropped —
    /// a tab with the same title shown later is not taken for the linked one.</summary>
    [Fact]
    public void ASuspendedLinkIsDroppedAfterAFewSecondsSoAMissedTabLeaveDoesNotResurrectIt()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click"));
        FusedEvent At(int ms, string title)
        {
            var u = Uia("invoke", "e4", "請求書発行", "issue", IssuePath, ms: ms);
            return u with { Event = u.Event with { App = EdgeWindow with { Title = title } } };
        }
        Assert.Equal("t1", a.Apply(At(0, EdgeWindow.Title!)).Event.Subject.TopLevelRef);
        // another tab in front (no tab_leave): mismatching titles for longer than the suspension
        Assert.Equal("w9", a.Apply(At(1_000, "Settings - Microsoft Edge")).Event.Subject.TopLevelRef);
        Assert.Equal("t1", a.TabOfWindow("w9"));                                     // still suspended
        Assert.Equal("w9", a.Apply(At(1_000 + (int)ElementAliases.SuspendFor.TotalMilliseconds + 100, "Settings - Microsoft Edge")).Event.Subject.TopLevelRef);
        Assert.Null(a.TabOfWindow("w9"));                                            // dropped
        // later a tab with the linked tab's title is in front: no link without new evidence
        Assert.Equal("w9", a.Apply(At(9_000, EdgeWindow.Title!)).Event.Subject.TopLevelRef);

    }

    [Fact]
    public void AnEdgeWindowWithMorePagesStaysLinkedThroughANavigationAndAnAiTabRecordedAsTheSitesName()
    {
        // Edge 158 with two tabs and a profile: "<tab> and 1 more page - Profile 1 - Microsoft\u200b Edge"
        const string chat = "請求書の読み取り and 1 more page - Profile 1 - Microsoft\u200b Edge";
        var titles = new Truestep.Record.Collector.Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "請求書の読み取り", "ChatGPT");
        var a = new ElementAliases(new Catalog().Web("e4", root: "受注 48213 - テスト受注").Web("e8", root: "請求書の読み取り")) { TitleForTabs = (app, title) => titles.Scrub(app.Exe, title) };
        // the AI chat tab, recorded with the site's name (outside the value window)
        a.Learn(TitledTab("t1", "ChatGPT"));
        a.Apply(Foreground(title: chat));
        var click = FusedClick("t1", "ChatGPT");
        a.Learn(click.Event);
        a.Apply(click);
        Assert.Equal("t1", a.TabOfWindow("w9"));
        var inChat = Uia("focus", "e8", "Message ChatGPT", "prompt-textarea", "/Group/Edit[@AutomationId='prompt-textarea']");
        inChat = inChat with { Event = inChat.Event with { App = EdgeWindow with { Title = chat } } };
        Assert.Equal("t1", a.Apply(inChat).Event.Subject.TopLevelRef);
        // the tab navigates to an order page: the window title may change before the probe reports the new page
        const string order = "受注 48213 - テスト受注 and 1 more page - Profile 1 - Microsoft\u200b Edge";
        var early = Uia("value_change", "e4", null, "customer", "/Group/Edit[@AutomationId='customer']");
        early = early with { Event = early.Event with { App = EdgeWindow with { Title = order } } };
        Assert.Equal("w9", a.Apply(early).Event.Subject.TopLevelRef);
        a.Learn(TitledTab("t1", "受注 48213 - テスト受注", at: 0.2));
        var later = Uia("value_change", "e4", null, "customer", "/Group/Edit[@AutomationId='customer']", ms: 400);
        later = later with { Event = later.Event with { App = EdgeWindow with { Title = order } } };
        Assert.Equal("t1", a.Apply(later).Event.Subject.TopLevelRef);
    }

    [Fact]
    public void AroundAPageChangeNoIdMatching()
    {
        // the next document started 1 s after the UIA event: it may already show the new page
        var a = Learned(new Catalog().Web("e4"), Dom("click", doc: "d1"), Dom("focus", "e9", doc: "d2", at: 1));
        Assert.Equal("e4", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath, ms: 50)).Event.Subject.Ref);
    }

    [Fact]
    public void AnElementInsideAShadowRootIsNotMatchedById()
    {
        var shadow = Dom("click");
        var a = Learned(new Catalog().Web("e4"), shadow with { Subject = shadow.Subject with { InShadow = true } });
        Assert.Equal("e4", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    // ---- aliasing ----

    private static RawEvent Dom(string verb, string elementRef = "e5", string? name = "請求書発行", string? id = "issue", string path = IssuePath,
        string controlType = "Button", string doc = "d1", long frame = 0, JsonObject? payload = null, int? idCount = 1, double at = 0) =>
        new(SourceNames.Browser, T0.AddSeconds(at), verb, new RawSubject("Element")
        {
            Ref = elementRef, TopLevelRef = "t1", ControlType = controlType, Name = name, AutomationId = id, Path = path,
            Url = "https://orders.example.com/orders/:id", Frame = frame, Document = doc, IdCount = id == null ? null : idCount,
        })
        { App = Edge, Payload = payload ?? new JsonObject { ["kind"] = verb == "click" ? "Input" : "Element" } };

    private static RawEvent Tab(string verb = "tab_activate", string doc = "", string title = PageTitle) =>
        new(SourceNames.Browser, T0.AddSeconds(-5), verb, new RawSubject("Window") { Ref = "t1", Name = title, Frame = 0, Document = doc }) { App = Edge with { Title = title } };

    private static JsonObject ClickWith(int? id = null, int? name = null, int? path = null) =>
        ReplayFacts.WithFacts(null, ReplayFacts.Uniqueness(id, name, path, "page"), null);

    private static FusedEvent Uia(string verb, string elementRef, string? name, string? id, string? path, int ms = 50, string controlType = "Button", JsonObject? payload = null) =>
        new(new RawEvent(verb is "click" ? SourceNames.Input : SourceNames.Uia, T0.AddMilliseconds(ms), verb, new RawSubject("Element")
        {
            Ref = elementRef, TopLevelRef = "w9", ControlType = controlType, Name = name, AutomationId = id, Path = path,
        })
        { App = EdgeWindow, Payload = payload }, [SourceNames.Uia], 1);

    /// <summary>UI Automation descriptions of web elements (as the registry has them after their paths were computed).</summary>
    private sealed class Catalog : IElementCatalog
    {
        public Dictionary<string, ElementDescription> Map { get; } = [];
        public Catalog Web(string r, string? root = "受注 1234567 - 受注管理", bool inFrame = false)
        {
            Map[r] = new ElementDescription("issue", "請求書発行", "Button", null, "Chrome", null, "msedge.exe", WebContent: true, InFrame: inFrame, WebRootName: root);
            return this;
        }
        public Catalog Dom(string r)
        {
            Map[r] = new ElementDescription("issue", "請求書発行", "Button", null, "DOM", null, "msedge.exe");
            return this;
        }
        public ElementDescription? Describe(string localRef) => Map.GetValueOrDefault(localRef);
    }

    /// <summary>An identity that knows the tab and, by direct evidence (the tab came to the front while the browser
    /// window w9 was in front), that w9 shows it.</summary>
    private static ElementAliases Learned(Catalog catalog, params RawEvent[] dom)
    {
        var a = new ElementAliases(catalog);
        a.Learn(Tab());
        a.Apply(Foreground());
        a.Apply(Fused(Tab()));
        foreach (var e in dom) a.Learn(e);
        return a;
    }

    [Fact]
    public void AUiaElementOfThePageTakesTheDomRefAndTheTabByAutomationId()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click"));
        var invoke = a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath));
        Assert.Equal(("e5", "t1"), (invoke.Event.Subject.Ref, invoke.Event.Subject.TopLevelRef));
        Assert.Contains("e4", invoke.Event.Subject.AncestorRefs);
        Assert.Equal(["e4"], a.AliasesOf("e5"));
        Assert.Equal(ElementAliases.Rule.AutomationId, a.RuleOf("e4"));
        Assert.Equal(["e5"], a.TakeChanged());
        // from now on, events of the UIA element use the DOM ref
        Assert.Equal("e5", a.Apply(Uia("focus", "e4", null, null, null, ms: 900)).Event.Subject.Ref);
    }

    [Fact]
    public void ADocumentThatIsNotTheTabsPageIsNeverMatched()
    {
        // DevTools, a side panel: another document name than the tab's title
        var devtools = Learned(new Catalog().Web("e4", root: "DevTools - orders.example.com/orders/48213"), Dom("click"));
        Assert.Equal("e4", devtools.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        // inside an iframe
        var framed = Learned(new Catalog().Web("e4", inFrame: true), Dom("click"));
        Assert.Equal("e4", framed.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        // not known as web content (browser UI, or not certain)
        var ui = Learned(new Catalog(), Dom("click"));
        Assert.Equal("e4", ui.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void ANavigationOrAnotherDocumentForgetsTheElementsOfThePageBefore()
    {
        var a = Learned(new Catalog().Web("e4").Web("e8"), Dom("click", doc: "d1"));
        a.Learn(Tab("navigate", doc: "d2"));                          // the tab shows another page now
        Assert.Equal("e4", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        // an element event of a new document replaces the old document too
        var b = Learned(new Catalog().Web("e4"), Dom("click", doc: "d1"), Dom("focus", "e9", "Other", "other", "/Button[@AutomationId='other']", doc: "d3"));
        Assert.Equal("e4", b.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        // elements of iframes are not learned
        var c = Learned(new Catalog().Web("e4"), Dom("click", frame: 3));
        Assert.Equal("e4", c.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void AnIdThePageCountedTwiceIsNotAnIdentity()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click", payload: ClickWith(id: 2, name: 1, path: 1))); // the click's count says 2
        Assert.Equal("e4", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void NameAndPathMatchOnlyWhenBothSidesCountedThemUnique()
    {
        var withoutId = Dom("click", id: null, path: "/Group[@AutomationId='invoiceForm']/Button[@Name='請求書発行']", payload: ClickWith(name: 1, path: 1));
        var uiaPath = "/Group[@AutomationId='invoiceForm']/Button[@Name='請求書発行']";
        // UI Automation did not count (browsers are not counted on the desktop): no alias by name or path
        var a = Learned(new Catalog().Web("e4"), withoutId);
        Assert.Equal("e4", a.Apply(Uia("focus", "e4", "請求書発行", null, uiaPath)).Event.Subject.Ref);
        // both sides unique by path
        var b = Learned(new Catalog().Web("e4"), withoutId);
        var click = Uia("click", "e4", "請求書発行", null, uiaPath, payload: ReplayFacts.WithFacts(null, ReplayFacts.Uniqueness(null, 2, 1, "window"), null));
        Assert.Equal("e5", b.Apply(click).Event.Subject.Ref);
        Assert.Equal(ElementAliases.Rule.Path, b.RuleOf("e4"));
        // the page did not count it (never clicked): no alias
        var c = Learned(new Catalog().Web("e4"), Dom("focus", id: null, path: uiaPath));
        Assert.Equal("e4", c.Apply(click).Event.Subject.Ref);
    }

    [Theory]
    [InlineData("Button", "請求書発行", "Button", "請求書発行", true)]
    [InlineData("Button", "請求書発行", "Hyperlink", "請求書発行", false)]   // another control type
    [InlineData("Button", "請求書発行", "Button", "削除", false)]           // another name
    [InlineData("Custom", null, "Document", null, false)]                 // the page itself
    [InlineData("Custom", null, "Pane", null, false)]
    [InlineData("Group", null, "Group", null, false)]                     // an unnamed group
    [InlineData("Button", null, "Button", null, true)]                    // both unnamed, same type
    public void AFusedClickIsAMatchOnlyWhenBothDescriptionsAgree(string pageType, string? pageName, string hookType, string? hookName, bool alias)
    {
        var fusion = new FusionStage();
        fusion.Push(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e4", ControlType = hookType, Name = hookName }) { App = EdgeWindow, Payload = new JsonObject { ["kind"] = "Input" } });
        fusion.Push(Dom("click", controlType: pageType, name: pageName) with { Time = T0.AddMilliseconds(5) });
        var click = Assert.Single(fusion.FlushAll());
        Assert.Equal("e4", click.Event.Subject.FusedWith!.Ref);
        var a = new ElementAliases();
        Assert.Equal("e5", a.Apply(click).Event.Subject.Ref);
        Assert.Equal(alias ? ["e4"] : [], a.AliasesOf("e5"));
    }

    [Fact]
    public void AFusedClickOverridesAWeakerAliasAndEqualConflictsDropTheAlias()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click", "e6", payload: ClickWith(id: 1)));
        Assert.Equal("e6", a.Apply(Uia("focus", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref); // by id: e4 = e6
        // the hook and the page say e4 is e5: the stronger evidence wins
        var fused = new FusedEvent(Dom("click").Event() with { Subject = Dom("click").Subject with { FusedWith = new RawSubject("Element") { Ref = "e4", ControlType = "Button", Name = "請求書発行" } } },
            [SourceNames.Browser, SourceNames.Input], 1);
        a.Apply(fused);
        Assert.Equal(ElementAliases.Rule.FusedClick, a.RuleOf("e4"));
        Assert.Equal("e5", a.CanonicalOf("e4"));
        Assert.Empty(a.AliasesOf("e6"));
        // another fused click says e4 is e7: two equally strong answers — neither is kept, and e4 is never aliased again
        var other = new FusedEvent(Dom("click", "e7").Event() with { Subject = Dom("click", "e7").Subject with { FusedWith = new RawSubject("Element") { Ref = "e4", ControlType = "Button", Name = "請求書発行" } } },
            [SourceNames.Browser, SourceNames.Input], 1);
        a.Apply(other);
        Assert.Equal("e4", a.CanonicalOf("e4"));
        Assert.Equal(1, a.Conflicts);
        Assert.Equal("e4", a.Apply(Uia("focus", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void ARecreatedUiaElementOfTheSameDomNodeJoinsItsAliases()
    {
        // the DOM ref is one DOM node (the extension's per-node key); Chromium re-created its accessibility object
        var a = Learned(new Catalog().Web("e4").Web("e8"), Dom("click", payload: ClickWith(id: 1)));
        Assert.Equal("e5", a.Apply(Uia("focus", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        Assert.Equal("e5", a.Apply(Uia("focus", "e8", "請求書発行", "issue", IssuePath, ms: 900)).Event.Subject.Ref);
        Assert.Equal(["e4", "e8"], a.AliasesOf("e5"));
        Assert.Equal(0, a.Conflicts);
    }

    [Fact]
    public void AnIdIsAnIdentityOnlyWhenThePageSaidItIsUnique()
    {
        // every description carries the page's id count: without it (an old extension), or with 2, no alias
        var unknown = Learned(new Catalog().Web("e4"), Dom("focus", idCount: null));
        Assert.Equal("e4", unknown.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        var twice = Learned(new Catalog().Web("e4"), Dom("focus", idCount: 2));
        Assert.Equal("e4", twice.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
        var once = Learned(new Catalog().Web("e4"), Dom("focus", idCount: 1));
        Assert.Equal("e5", once.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void OnlyTheDocumentTheTabShowedAtTheUiaEventsTimeIsConsidered()
    {
        // learned before applied: the next page's document is known when an earlier UIA event is written
        var a = Learned(new Catalog().Web("e4").Web("e8"),
            Dom("click", doc: "d1"),
            Dom("click", "e9", doc: "d2", at: 10));                    // the same id on the next page
        Assert.Equal("e5", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath, ms: 50)).Event.Subject.Ref);      // during d1
        Assert.Equal("e9", a.Apply(Uia("invoke", "e8", "請求書発行", "issue", IssuePath, ms: 11_000)).Event.Subject.Ref); // during d2
        // before the first document the probe reported: unknown, no alias
        var b = Learned(new Catalog().Web("e4"), Dom("click", at: 5));
        Assert.Equal("e4", b.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath, ms: 50)).Event.Subject.Ref);
    }

    [Fact]
    public void TheDocumentNameMustBeTheTabTitleExactly()
    {
        var a = Learned(new Catalog().Web("e4", root: "受注 1234567 - 受注管理 (2)"), Dom("click"));
        Assert.Equal("e4", a.Apply(Uia("invoke", "e4", "請求書発行", "issue", IssuePath)).Event.Subject.Ref);
    }

    [Fact]
    public void ContentNamesAreNeverUsedToMatch()
    {
        // a link named by its text inside the value window: outside it the name is page data
        var link = Dom("click", name: "佐藤 太郎", id: null, path: "/Table/Hyperlink[@Name='佐藤 太郎']", controlType: "Hyperlink", payload: ClickWith(name: 1, path: 1));
        var a = Learned(new Catalog().Web("e4"), link with { Subject = link.Subject with { HasContentNames = true, LabelOnlyName = null, LabelOnlyPath = "/Table/Hyperlink" } });
        var uia = Uia("click", "e4", "佐藤 太郎", null, "/Table/Hyperlink[@Name='佐藤 太郎']", controlType: "Hyperlink",
            payload: ReplayFacts.WithFacts(null, ReplayFacts.Uniqueness(null, 1, 1, "window"), null));
        Assert.Equal("e4", a.Apply(uia).Event.Subject.Ref);
        // and a fused click compares the page's label-only name
        Assert.False(ElementAliases.FusedAgree(link.Subject with { HasContentNames = true, LabelOnlyName = null }, new RawSubject("Element") { ControlType = "Hyperlink", Name = "佐藤 太郎" }));
    }

    [Fact]
    public void AFusedClickComparesThePagesRedactedNameWithTheHooksRawNameRedacted()
    {
        // the extension reduced the URL in the link's text; UI Automation reports it raw
        var page = new RawSubject("Element") { ControlType = "Hyperlink", Name = "https://x.example/orders/:id" };
        Assert.True(ElementAliases.FusedAgree(page, new RawSubject("Element") { ControlType = "Hyperlink", Name = "https://x.example/orders/48213?tab=2" }));
        Assert.False(ElementAliases.FusedAgree(page, new RawSubject("Element") { ControlType = "Hyperlink", Name = "https://x.example/invoices/48213" }));
        Assert.False(ElementAliases.FusedAgree(page, new RawSubject("Element") { ControlType = "Hyperlink" }));
    }

    [Fact]
    public void EnabledAtFollowsAliases()
    {
        var a = Learned(new Catalog().Web("e4"), Dom("click", payload: ClickWith(id: 1)));
        var tracker = new EnabledTracker(a.AliasesOf);
        // the enabled_change was written under the UIA ref before the match was known
        tracker.Apply(new FusedEvent(new RawEvent(SourceNames.Uia, T0.AddSeconds(-2), "enabled_change", new RawSubject("Element") { Ref = "e4" }) { After = new RawValue.Label("enabled") }, [SourceNames.Uia], 1));
        a.Apply(Uia("focus", "e4", "請求書発行", "issue", IssuePath));
        var click = new FusedEvent(Dom("click").Event() with { Payload = ReplayFacts.WithFacts(null, null, ReplayFacts.Target(true, false, null, ["Invoke"])) }, [SourceNames.Browser], 1);
        Assert.NotNull(tracker.Apply(click).Event.Payload!["target"]!["enabledAt"]);
    }

    [Fact]
    public async Task ThePipelineWritesCanonicalRefsAndTheElementTableListsAliases()
    {
        var saved = new List<Truestep.Record.Schema.ElementEntry>();
        var events = new List<RawEvent>
        {
            Foreground().Event,
            Tab() with { Subject = Tab().Subject with { Url = "https://orders.example.com/orders/:id" } },
            TabLeave(-4, "t8"),                                      // another tab left: internal, never written
            Dom("click", payload: ClickWith(id: 1, name: 1, path: 1)),
            // the catalog knows e4 is the page's content; the event itself does not say so (a UIA subscription event)
            new(SourceNames.Uia, T0.AddMilliseconds(40), "invoke", new RawSubject("Element") { Ref = "e4", TopLevelRef = "w9", ControlType = "Button", AutomationId = "issue" }) { App = EdgeWindow },
        };
        var sw = new StringWriter();
        var src = new ScriptedSource(events, SourceNames.Browser);
        using (var writer = new JsonlWriter(sw))
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, AllowedDomains = new Truestep.Record.Browser.DomainList(["orders.example.com"]) },
                Elements = new Catalog().Web("e4").Dom("e5"),
                SaveElements = t => saved.AddRange(t.elements),
            }, writer).RunUntilAsync(src.Written); // the stop flushes what is held and saves the element table
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        var click = lines.Single(l => (string?)l["verb"] == "click");
        var invoke = lines.Single(l => (string?)l["verb"] == "invoke");
        Assert.Equal("e5", (string?)invoke["subject"]!["ref"]);
        Assert.Equal("t1", (string?)invoke["subject"]!["topLevelRef"]);
        Assert.Equal((long)click["seq"]!, (long)invoke["causedBy"]!);
        Assert.Equal("sameElement", (string?)invoke["causeConfidence"]);
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        Assert.DoesNotContain(lines, l => (string?)l["verb"] == "tab_leave");
        Assert.Contains(saved, e => e.@ref == "e5" && e.aliases != null && e.aliases.Value.Contains("e4"));
        Assert.DoesNotContain(saved, e => e.@ref == "e4");     // never written under its own ref
    }

    [Fact]
    public void AnEntryWhoseAliasesChangedIsSavedAgain()
    {
        var privacy = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } });
        var catalog = new Catalog();
        catalog.Map["e5"] = new ElementDescription("issue", "請求書発行", "Button", null, "DOM", null, "msedge.exe");
        var w = new ElementTableWriter("rec-x", catalog, privacy);
        w.Touch("e5");                                                 // never saved: nothing to save again
        Assert.Equal(0, w.Pending);
        w.Observe(new JsonObject { ["seq"] = 3, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = "e5" } });
        Assert.Single(w.TakeChanges().elements);
        w.Touch("e5");
        var again = Assert.Single(w.TakeChanges().elements);
        Assert.Equal((long.MaxValue, long.MinValue), (again.firstSeq, again.lastSeq)); // the store keeps its own range
    }
}

internal static class RawEventTestExtensions
{
    /// <summary>The event itself (readability in tests building fused events from a raw one).</summary>
    public static RawEvent Event(this RawEvent e) => e;
}
