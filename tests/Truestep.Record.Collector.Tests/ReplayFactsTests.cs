using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Browser;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>Replay facts (docs/event-schema.md#replay-facts): uniqueness, target state, enabledAt, dialog icon and
/// default button, env, app_seen, busy periods.</summary>
public class ReplayFactsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 11, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry", "Wpf");

    // ---- W1 uniqueness: path counting over a UIA-like tree ----

    private sealed record Node(string Id, string Type, string? AutomationId = null, string? Name = null, params Node[] Children);

    private static IReadOnlyList<Node> Matching(Node n, PathStepInfo step) =>
        n.Children.Where(c => c.Type == step.ControlType
            && (string.IsNullOrEmpty(step.AutomationId) ? string.IsNullOrEmpty(step.Name) || c.Name == step.Name : c.AutomationId == step.AutomationId)).ToList();

    private static readonly Node Window = new("w", "Window", null, null,
        new Node("p1", "Pane", "orderForm", null,
            new Node("b1", "Button", "btnSave", "Save"),
            new Node("b2", "Button", null, "Delete"),
            new Node("g1", "Group", null, null, new Node("b3", "Button", null, "Delete")),
            new Node("g2", "Group", null, null, new Node("b4", "Button", null, "Delete"))),
        new Node("p2", "Pane", null, null, new Node("b5", "Button", null, "Save")));

    [Fact]
    public void APathWithIdsIsUnique()
    {
        List<PathStepInfo> path = [new("Pane", AutomationId: "orderForm"), new("Button", AutomationId: "btnSave")];
        var r = UniquenessCounter.CountPath(Window, path, Matching, n => n.Id);
        Assert.Equal(1, r.Count);
    }

    [Fact]
    public void APathWithoutPositionsCountsEveryMatchAndLearnsTheSiblingIndex()
    {
        // /Pane[@AutomationId='orderForm']/Group/Button[@Name='Delete'] matches b3 and b4: ambiguous without an index
        List<PathStepInfo> path = [new("Pane", AutomationId: "orderForm"), new("Group"), new("Button", Name: "Delete")];
        var r = UniquenessCounter.CountPath(Window, path, Matching, n => n.Id, ["p1", "g2", "b4"]);
        Assert.Equal(2, r.Count);
        Assert.Equal(2, r.Steps[1].Index);                                  // g2 is the second Group of p1
        Assert.Equal("/Pane[@AutomationId='orderForm']/Group[2]/Button[@Name='Delete']", PathStepInfo.Render(r.Steps));
        Assert.Null(r.Steps[0].Index);                                     // steps with a predicate keep it
    }

    [Fact]
    public void PathCountsStopAndGiveUpWithinBounds()
    {
        List<PathStepInfo> path = [new("Pane"), new("Button", Name: "Nope")];
        Assert.Equal(0, UniquenessCounter.CountPath(Window, path, Matching, n => n.Id).Count);
        Assert.Equal(1, UniquenessCounter.CountPath(Window, [], Matching, n => n.Id).Count); // the root itself
        Assert.Null(UniquenessCounter.CountPath(Window, path, Matching, n => n.Id, maxQueries: 1).Count);
        var wide = new Node("w", "Window", null, null, Enumerable.Range(0, 60).Select(i => new Node($"x{i}", "Pane")).ToArray());
        Assert.Null(UniquenessCounter.CountPath(wide, [new("Pane"), new("Button")], Matching, n => n.Id).Count);
    }

    [Fact]
    public void UniquenessJsonIsCappedAndLeavesOutWhatWasNotCounted()
    {
        Assert.Equal("""{"automationId":1,"name":2}""", ReplayFacts.Uniqueness(1, 5, null)!.ToJsonString());
        Assert.Null(ReplayFacts.Uniqueness(null, null, null));
    }

    // ---- W1 on the desktop: a bounded walk around the element, never the whole window ----

    private static int Ct(string type) => UiaIds.ControlTypeId(type);

    private static NodeFacts F(Node n) => new(n.Id, Ct(n.Type), n.AutomationId, n.Name);

    private static (Node target, List<Node> ancestors) Find(Node root, string id)
    {
        var path = new List<Node>();
        bool Go(Node n)
        {
            if (n.Id == id) return true;
            foreach (var c in n.Children)
                if (Go(c)) { path.Add(n); return true; }
            return false;
        }
        Go(root);
        Node Self(Node n) => n.Id == id ? n : n.Children.Select(Self).FirstOrDefault(x => x != null)!;
        return (Self(root), path); // ancestors: parent first, the window last
    }

    private static ScopeCount? Scope(Node root, string id, int maxNodes, IReadOnlyList<PathStepInfo>? path = null)
    {
        var (target, ancestors) = Find(root, id);
        int queries = 0;
        var r = ScopeCounter.Count(target, ancestors, n => { queries++; return n.Children; }, F,
            target.AutomationId, target.Name, Ct(target.Type), path, maxNodes);
        Assert.True(queries <= maxNodes + ancestors.Count + 1, $"{queries} children queries");
        return r;
    }

    [Fact]
    public void ASmallWindowIsCountedWhole()
    {
        var r = Scope(Window, "b3", 100, [new("Pane", AutomationId: "orderForm"), new("Group"), new("Button", Name: "Delete")])!;
        Assert.Equal("window", r.Scope);
        Assert.Equal(2, r.Name);                                            // b2, b3, b4 are all "Delete": 2 = two or more
        Assert.Null(r.AutomationId);                                        // the element has none
        Assert.Equal(2, r.Path);                                            // /Pane/Group/Button[Delete] matches b3 and b4
        Assert.Equal(1, r.IndexedPath![1].Index);                           // g1 is the first Group
    }

    [Fact]
    public void ALargeWindowIsCountedInTheLargestSmallContainerOnly()
    {
        var big = new Node("w", "Window", null, null,
            new Node("p1", "Pane", "orderForm", null,
                new Node("b1", "Button", "btnSave", "Save"),
                new Node("b2", "Button", null, "Delete")),
            new Node("list", "List", null, null, Enumerable.Range(0, 300).Select(i => new Node($"i{i}", "ListItem", null, $"row {i}")).ToArray()));
        var r = Scope(big, "b1", 50)!;
        Assert.Equal("container", r.Scope);                                 // the list made the window too big to walk
        Assert.Equal(1, r.AutomationId);
        Assert.Equal(1, r.Name);
        Assert.Null(r.Path);                                                // paths are counted over the whole window only
        // an item of the list: never counted (the list's items are not read)
        Assert.Equal(ScopeCounter.SkippedLarge, Scope(big, "i3", 50)!.Scope);
        // a pane with too many children for the budget (not a list): nothing small enough to count in
        var wide = new Node("w", "Window", null, null, new Node("p", "Pane", null, null, Enumerable.Range(0, 80).Select(i => new Node($"b{i}", "Button", null, $"b{i}")).ToArray()));
        Assert.Null(Scope(wide, "b3", 50));
    }

    [Fact]
    public void ElementsInsideListsTreesAndGridsAreNotCounted()
    {
        var grid = new Node("w", "Window", null, null,
            new Node("p1", "Pane", null, null, new Node("ok", "Button", "ok", "OK")),
            new Node("g", "DataGrid", null, null, new Node("row", "DataItem", null, null, new Node("cell", "Button", null, "Edit"))));
        var inside = Scope(grid, "cell", 100)!;
        Assert.Equal((null, null, null, ScopeCounter.SkippedLarge), (inside.AutomationId, inside.Name, inside.Path, inside.Scope));
        Assert.Equal("""{"scope":"skipped-large"}""", ReplayFacts.Uniqueness(null, null, null, inside.Scope)!.ToJsonString());
        // an element next to a grid: the grid's items are never read, so the window is not complete
        var beside = Scope(grid, "ok", 100)!;
        Assert.Equal(("container", 1), (beside.Scope, beside.AutomationId));
    }

    [Fact]
    public void UniquenessJsonOmitsZeroAndRecordsTheScope()
    {
        Assert.Equal("""{"automationId":1,"name":2,"scope":"container"}""", ReplayFacts.Uniqueness(1, 5, 0, "container")!.ToJsonString());
        Assert.Null(ReplayFacts.Uniqueness(0, null, null, "window"));
    }

    [Fact]
    public void OnlyANameTheRecordKeepsIsCounted()
    {
        Assert.Equal("Save", ReplayFacts.KeptName("Save"));
        Assert.Null(ReplayFacts.KeptName("Send to a@b.example"));          // redacted in the record: not counted
        Assert.Null(ReplayFacts.KeptName("Order 1234567"));
        Assert.Null(ReplayFacts.KeptName(null));
    }

    [Fact]
    public void EveryPageElementCarriesItsIdCount()
    {
        var map = new BrowserEventMap(new RefRegistry(), BrowserEventMapTests.Domains, () => BrowserEventMapTests.Now);
        RawSubject With(JsonNode? count)
        {
            var focus = BrowserEventMapTests.Click("focus");
            ((JsonObject)focus["el"]!)["idCount"] = count;
            return map.Map(focus, BrowserEventMapTests.Edge)!.Subject;
        }
        Assert.Equal(2, With(2).IdCount);
        Assert.Equal(1, With(1).IdCount);
        Assert.Null(With(5).IdCount);
        Assert.Null(With(null).IdCount);
        // an element inside a shadow root: never an id count
        var shadow = BrowserEventMapTests.Click("focus");
        ((JsonObject)shadow["el"]!)["idCount"] = 1;
        ((JsonObject)shadow["el"]!)["inShadow"] = true;
        var ss = map.Map(shadow, BrowserEventMapTests.Edge)!.Subject;
        Assert.Equal((true, (int?)null), (ss.InShadow, ss.IdCount));
        // tab_leave: no URL needed, no title — the tab that left, for the recorder's window mapping only
        var leave = map.Map(new JsonObject { ["verb"] = "tab_leave", ["t"] = BrowserEventMapTests.Ms(BrowserEventMapTests.Now), ["tab"] = 99, ["doc"] = "" }, BrowserEventMapTests.Edge)!;
        Assert.Equal(("tab_leave", 't', (string?)null, (string?)null), (leave.Verb, leave.Subject.Ref![0], leave.Subject.Url, leave.App!.Title)); // the tab that left
        Assert.Equal("d1", With(1).Document);
        Assert.Equal(0L, With(1).Frame);
    }

    [Fact]
    public void PageNameCountsAreKeptOnlyForLabelNames()
    {
        var map = new BrowserEventMap(new RefRegistry(), BrowserEventMapTests.Domains, () => BrowserEventMapTests.Now);
        var click = BrowserEventMapTests.Click();
        click["uniq"] = new JsonObject { ["automationId"] = 1, ["name"] = 1, ["path"] = 0 };
        ((JsonObject)click["el"]!).Remove("name");                          // the record keeps no name
        Assert.Equal("""{"automationId":1,"scope":"page"}""", map.Map(click, BrowserEventMapTests.Edge)!.Payload!["uniqueness"]!.ToJsonString());
    }

    // ---- W2 target ----

    [Fact]
    public void TargetComesFromCachedPropertiesOnly()
    {
        var button = new ElementInfo { IsEnabled = false, IsOffscreen = false, HasInvoke = true, HasScrollItem = true, IsActionable = true };
        Assert.Equal("""{"enabled":false,"offscreen":false,"patterns":["Invoke","ScrollItem"]}""", TargetFacts.Of(button)!.ToJsonString());
        var edit = new ElementInfo { IsEnabled = true, HasValue = true, IsReadOnly = true };
        Assert.Equal("""{"enabled":true,"readOnly":true,"patterns":["Value"]}""", TargetFacts.Of(edit)!.ToJsonString()); // IsOffscreen not read: left out
        Assert.Null(TargetFacts.Of(new ElementInfo { HasInvoke = true }));   // IsEnabled not read: no target
    }

    [Fact]
    public void EnabledAtIsTheLatestDisabledToEnabledChangeOfTheTarget()
    {
        var tracker = new EnabledTracker();
        FusedEvent Ev(string verb, string r, double s, RawValue? after = null, JsonObject? payload = null) =>
            new(new RawEvent(verb == "click" ? SourceNames.Input : SourceNames.Uia, T0.AddSeconds(s), verb, new RawSubject("Element") { Ref = r }) { App = App, After = after, Payload = payload }, [SourceNames.Uia], 1);
        JsonObject Click() => ReplayFacts.WithFacts(null, null, ReplayFacts.Target(true, false, null, ["Invoke"]));
        tracker.Apply(Ev("enabled_change", "e2", 1, new RawValue.Label("enabled")));
        tracker.Apply(Ev("enabled_change", "e2", 2, new RawValue.Label("disabled")));
        tracker.Apply(Ev("enabled_change", "e2", 3, new RawValue.Label("enabled")));
        var click = tracker.Apply(Ev("click", "e2", 4.5, payload: Click()));
        var o = JsonNode.Parse(new EventEncoder("rec-x").Encode(click).ToJsonString())!;
        Assert.Equal(T0.AddSeconds(3), DateTimeOffset.Parse((string)o["payload"]!["target"]!["enabledAt"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(Repo.SchemaErrors(o));
        // another element, or no target: unchanged
        Assert.Null(tracker.Apply(Ev("click", "e9", 5, payload: Click())).Event.Payload!["target"]!["enabledAt"]);
        Assert.Null(tracker.Apply(Ev("click", "e2", 5, payload: new JsonObject { ["kind"] = "Input" })).Event.Payload!["target"]);
    }

    // ---- W5 dialogs ----

    [Fact]
    public void DialogDefaultButtonAndIconFromQueries()
    {
        Assert.Equal(6, DialogFacts.DefaultId((0x534BL << 16) | 6));
        Assert.Null(DialogFacts.DefaultId(6));                               // no DC_HASDEFID
        Assert.Equal("Yes", DialogFacts.ButtonName("&Yes"));
        Assert.Equal("はい(Y)", DialogFacts.ButtonName("はい(&Y)"));
        Assert.Equal("Save & close", DialogFacts.ButtonName("Save && close"));
        Assert.Null(DialogFacts.ButtonName("  "));
        var icons = new Dictionary<nint, string> { [0x10011] = "Question" };
        Assert.Equal("Question", DialogFacts.IconName(0x10011, icons));
        Assert.Null(DialogFacts.IconName(0x10099, icons));
        Assert.Null(DialogFacts.IconName(0, icons));
    }

    /// <summary>A message box may show its own copy of a system icon (another handle, another size): the icon is told
    /// by its picture, the nearest system icon when it is clearly the nearest.</summary>
    [Fact]
    public void MessageBoxIconFromItsPicture()
    {
        const int n = DialogFacts.IconSize * DialogFacts.IconSize;
        static uint[] Disc(uint colour, uint glyph, int glyphFrom, int glyphTo)
        {
            var p = new uint[n];
            for (int i = 0; i < n; i++) p[i] = i % 32 is > 4 and < 28 && i / 32 is > 4 and < 28 ? colour : 0xFFFFFF;
            for (int i = glyphFrom; i < glyphTo; i++) p[i] = glyph;
            return p;
        }
        var warning = Disc(0xFFCC00, 0x000000, 400, 440);
        var error = Disc(0xE81123, 0xFFFFFF, 400, 440);
        var information = Disc(0x0063B1, 0xFFFFFF, 300, 340);
        var question = Disc(0x0063B1, 0xFFFFFF, 600, 640);
        List<(string, uint[])> system = [("Error", error), ("Question", question), ("Warning", warning), ("Information", information)];

        // the same artwork drawn from another copy: a little off everywhere
        var copy = warning.Select(px => px == 0xFFFFFF ? px : px ^ 0x000101).ToArray();
        Assert.Equal("Warning", DialogFacts.NearestIcon(copy, system));
        Assert.Equal("Question", DialogFacts.NearestIcon(question, system));
        Assert.Equal("Information", DialogFacts.NearestIcon(information, system));
        // a custom icon (far from all) and a picture between two (no clear nearest): unknown
        Assert.Null(DialogFacts.NearestIcon(Disc(0x00A000, 0xFFFFFF, 0, 0), system));
        var between = information.Select((px, i) => i is >= 300 and < 340 ? 0x7FB1D8u : i is >= 600 and < 640 ? 0x7FB1D8u : px).ToArray();
        Assert.Null(DialogFacts.NearestIcon(between, system));
        Assert.Null(DialogFacts.NearestIcon([], system));
        Assert.Equal(0, DialogFacts.Distance(warning, warning));
        // between Information and Question (a blue disc each) the nearest must be clearly nearer: else no icon
        Assert.Equal("Question", DialogFacts.NearestIcon([("Information", 10.0), ("Question", 1.0), ("Warning", 40.0), ("Error", 40.0)]));
        Assert.Null(DialogFacts.NearestIcon([("Information", 7.0), ("Question", 2.0), ("Warning", 40.0), ("Error", 40.0)]));   // margin 5 < 8
        Assert.Null(DialogFacts.NearestIcon([("Information", 11.0), ("Question", 6.0), ("Warning", 40.0), ("Error", 40.0)]));  // not half as far
        Assert.Equal("Warning", DialogFacts.NearestIcon([("Information", 30.0), ("Question", 31.0), ("Warning", 2.0), ("Error", 6.5)]));
        Assert.StartsWith("dialog icon: size=48 byHandle=False Information=10.0 Question=1.0 -> Question",
            DialogFacts.IconDiagnostic(48, false, [("Information", 10.0), ("Question", 1.0)], "Question"));
        Assert.Equal(255, DialogFacts.Distance([0x000000u], [0xFFFFFFu]));

        // several pictures per icon (the shell's stock icon, the user32 one): the nearest of them counts — a message box
        // showing the stock artwork is far from the user32 artwork (35–50 measured) but equal to the stock one
        var oldWarning = Disc(0xFFE000, 0x202020, 360, 480);
        List<(string, uint[])> sources = [("Error@oem", error), ("Warning@oem", oldWarning), ("Warning@stock", warning), ("Question@stock", question), ("Information@stock", information)];
        var d = DialogFacts.IconDistances(warning, sources);
        Assert.Equal(["Error", "Warning", "Question", "Information"], d.Select(x => x.name));
        Assert.Equal(0, d.Single(x => x.name == "Warning").distance);
        Assert.Equal("Warning", DialogFacts.NearestIcon(warning, sources));
        Assert.Equal(5, DialogFacts.IconSourceDistances(warning, sources).Count);
        Assert.EndsWith("-> Warning [Warning@oem=1.0 Warning@stock=0.0]",
            DialogFacts.IconDiagnostic(32, false, [("Warning", 0.0)], "Warning", [("Warning@oem", 1.0), ("Warning@stock", 0.0)]));
        Assert.Equal(78u, DialogFacts.StockIconId("Warning"));
        Assert.Equal(23u, DialogFacts.StockIconId("Question"));
    }

    /// <summary>A message box with only OK reports no default id that names a control (its OK button is IDCANCEL):
    /// its single button is its default — only for a message box whose DM_GETDEFID answered, and only when every
    /// button is known.</summary>
    [Fact]
    public void SingleButtonOfAMessageBoxIsItsDefault()
    {
        var box = new DialogQuery(null, null, DefIdAnswered: true, MessageBox: true);
        DialogChild[] ok = [new(UiaIds.ButtonType, "OK"), new(UiaIds.TextType, "Enter a customer name")];
        DialogChild[] yesNo = [new(UiaIds.ButtonType, "Yes"), new(UiaIds.ButtonType, "No")];
        Assert.Equal("OK", DialogFacts.DefaultButton(box, ok));
        Assert.Equal("No", DialogFacts.DefaultButton(box with { DefaultButton = "No" }, yesNo));
        Assert.Null(DialogFacts.DefaultButton(box, yesNo));
        Assert.Null(DialogFacts.DefaultButton(box with { DefIdAnswered = false }, ok));   // DM_GETDEFID timed out
        Assert.Null(DialogFacts.DefaultButton(box with { MessageBox = false }, ok));      // another kind of dialog
        Assert.Null(DialogFacts.DefaultButton(box, [.. ok, new(UiaIds.ButtonType, " ")])); // a button without a name
        var many = Enumerable.Range(0, DesktopEvents.MaxDialogItems).Select(i => new DialogChild(UiaIds.TextType, "t" + i)).Append(ok[0]).ToList();
        Assert.Null(DialogFacts.DefaultButton(box, many));                                // cut at the item limit
        Assert.Equal("OK", (string?)DesktopEvents.DialogPayload("Input error", "#32770", ok, App, true, box)["defaultButton"]);
        Assert.Null(DesktopEvents.DialogPayload("Input error", "#32770", ok, App, true)["defaultButton"]);   // not queried
        Assert.Null(DesktopEvents.DialogPayload("Save", "NUIDialog", ok, App, true, box)["defaultButton"]);  // only #32770
    }

    [Fact]
    public void AMessageBoxIsTheIconStaticOrOkCancelWithoutInputControls()
    {
        Assert.True(DialogFacts.IsIconStatic("Static", 0x50020003));         // WS_CHILD|WS_VISIBLE|SS_ICON
        Assert.False(DialogFacts.IsIconStatic("Static", 0x50020000));        // SS_LEFT: a text
        Assert.False(DialogFacts.IsIconStatic("Button", 0x50010003));
        Assert.True(DialogFacts.IsMessageBox(iconStatic: true, okCancel: false, ["Static", "Edit"]));
        Assert.True(DialogFacts.IsMessageBox(false, true, ["Button", "Static"]));
        Assert.False(DialogFacts.IsMessageBox(false, false, ["Button", "Static"]));    // neither
        foreach (var input in new[] { "Edit", "ComboBoxEx32", "SysDateTimePick32", "RichEdit20A", "RICHEDIT50W", "msctls_updown32", "SysIPAddress32", "SysListView32" })
            Assert.False(DialogFacts.IsMessageBox(false, true, ["Button", input]), input);  // a form
        Assert.False(DialogFacts.IsMessageBox(iconStatic: true, okCancel: true, ["Button", "#32770"]));  // a property sheet
    }

    [Fact]
    public void DialogPayloadCarriesIconAndDefaultButtonThroughThePrivacyRules()
    {
        var refs = new RefRegistry();
        var w = new WindowFact(0x500, "#32770", "Confirm", App, 0x400, true);
        var e = DesktopEvents.Window(SourceNames.WinEvent, T0, "dialog_open", w, refs,
            [new DialogChild(UiaIds.ButtonType, "Yes"), new DialogChild(UiaIds.ButtonType, "No"), new DialogChild(UiaIds.TextType, "Delete order 12345678?")],
            App, new DialogQuery("Question", "Send to a@b.example"));
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } });
        var o = new EventEncoder("rec-x").Encode(p.Apply(new FusedEvent(e, [e.Source], 1))!);
        Assert.Equal("Question", (string?)o["payload"]!["icon"]);
        Assert.Equal("Send to [email]", (string?)o["payload"]!["defaultButton"]); // a label: redacted like the buttons
        Assert.Empty(Repo.SchemaErrors(o));
    }

    // ---- W7 busy ----

    [Fact]
    public void BusyPeriodsOfAtLeast300msStartAtTheFirstBusyPoll()
    {
        var b = new BusyTracker();
        Assert.Empty(b.Observe(T0, 0x10, 7, "wait"));
        Assert.Empty(b.Observe(T0.AddMilliseconds(200), 0x10, 7, "wait"));
        var start = Assert.Single(b.Observe(T0.AddMilliseconds(300), 0x10, 7, "appstarting"));
        Assert.Equal(("busy_start", T0, "wait", (int?)null), (start.Verb, start.Time, start.Cursor, start.DurationMs));
        Assert.Empty(b.Observe(T0.AddMilliseconds(900), 0x10, 7, "wait"));
        var end = Assert.Single(b.Observe(T0.AddMilliseconds(1300), 0x10, 7, null));
        Assert.Equal(("busy_end", T0.AddMilliseconds(1300), 1300), (end.Verb, end.Time, end.DurationMs));
        Assert.Equal("""{"kind":"Busy","cursor":"wait","durationMs":1300}""", BusyTracker.Payload(end).ToJsonString());
    }

    [Fact]
    public void ShortWaitsAreNotReportedAndAForegroundChangeEndsAPeriod()
    {
        var b = new BusyTracker();
        Assert.Empty(b.Observe(T0, 0x10, 7, "wait"));
        Assert.Empty(b.Observe(T0.AddMilliseconds(100), 0x10, 7, null));       // 100 ms: nothing
        b.Observe(T0.AddSeconds(1), 0x10, 7, "wait");
        Assert.Single(b.Observe(T0.AddSeconds(1.5), 0x10, 7, "wait"));
        var changes = b.Observe(T0.AddSeconds(2), 0x20, 8, "wait");            // another window in front, also busy
        var end = Assert.Single(changes);
        Assert.Equal(("busy_end", 0x10L), (end.Verb, end.Hwnd));
        Assert.Single(b.Observe(T0.AddSeconds(2.4), 0x20, 8, "wait"), c => c.Verb == "busy_start" && c.Hwnd == 0x20);
    }

    [Fact]
    public void BusyIsNotRecordedForBrowsersNorExplorersAppStartingCursor()
    {
        Assert.False(BusyTracker.Watched("msedge.exe"));
        Assert.True(BusyTracker.Watched("EXCEL.EXE"));
        Assert.Null(BusyTracker.Cursor(@"C:\Windows\explorer.exe", "appstarting"));
        Assert.Equal("wait", BusyTracker.Cursor("explorer.exe", "wait"));
        Assert.Equal("appstarting", BusyTracker.Cursor("EXCEL.EXE", "appstarting"));
    }

    [Fact]
    public void ABusyEndHasNoCause()
    {
        var enc = new EventEncoder("rec-x");
        enc.Encode(new FusedEvent(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e1" }) { App = App }, [SourceNames.Input], 1));
        var start = enc.Encode(new FusedEvent(new RawEvent(SourceNames.Win32, T0.AddMilliseconds(100), "busy_start", new RawSubject("Window") { Ref = "w1" }) { App = App, Payload = BusyTracker.Payload(new BusyChange("busy_start", 1, 1, "wait", T0, null)) }, [SourceNames.Win32], 1));
        var end = enc.Encode(new FusedEvent(new RawEvent(SourceNames.Win32, T0.AddMilliseconds(900), "busy_end", new RawSubject("Window") { Ref = "w1" }) { App = App, Payload = BusyTracker.Payload(new BusyChange("busy_end", 1, 1, "wait", T0, 800)) }, [SourceNames.Win32], 1));
        Assert.Equal(1L, (long)start["causedBy"]!);
        Assert.Null(end["causedBy"]);
        Assert.Equal(("app", "app"), ((string?)start["actor"], (string?)end["actor"]));
    }

    [Fact]
    public void TheCliRecorderIsPerMonitorDpiAware()
    {
        // like the tray app (ApplicationHighDpiMode PerMonitorV2): UI Automation coordinates and env are physical pixels
        var cli = Path.Combine(Repo.Root, "src", "Truestep.Record.Cli");
        Assert.Contains("<ApplicationManifest>app.manifest</ApplicationManifest>", File.ReadAllText(Path.Combine(cli, "Truestep.Record.Cli.csproj")));
        var manifest = System.Xml.Linq.XDocument.Load(Path.Combine(cli, "app.manifest"));
        var awareness = manifest.Descendants().Single(e => e.Name.LocalName == "dpiAwareness").Value;
        Assert.StartsWith("PerMonitorV2", awareness);
    }

    // ---- W6 env and app_seen ----

    [Fact]
    public void EnvironmentRoundsScreensAndNamesNoMachine()
    {
        var env = EnvironmentFacts.Json("Microsoft Windows 10.0.26100", 144, [(2559, 1441), (1920, 1080)], "ja-JP");
        Assert.Equal("""{"os":"Microsoft Windows 10.0.26100","dpi":144,"screens":[{"width":2560,"height":1440},{"width":1920,"height":1080}],"uiLanguage":"ja-JP"}""", env.ToJsonString());
        Assert.Equal(0, EnvironmentFacts.Round8(-3));
    }

    [Fact]
    public void AppSeenOncePerExecutableWithoutPaths()
    {
        var t = new AppSeenTracker((pid, exe) => new AppVersionInfo("2.4.1.0", @"C:\build\2.4.1", 64)) { Wait = Wait.Generous };
        var first = new FusedEvent(new RawEvent(SourceNames.WinEvent, T0, "foreground", new RawSubject("Window") { Ref = "w1" }) { App = App }, [SourceNames.WinEvent], 1);
        var seen = t.FirstOf(first)!;
        Assert.Equal("app_seen", seen.Event.Verb);
        Assert.Equal("""{"kind":"AppSeen","exe":"SampleOrderApp.exe","fileVersion":"2.4.1.0","bitness":64,"tech":"Wpf"}""", seen.Event.Payload!.ToJsonString()); // a path-like version is dropped
        Assert.Null(t.FirstOf(first));
        Assert.Null(t.FirstOf(first with { Event = first.Event with { App = App with { Exe = "sampleorderapp.exe" } } }));
        var o = new EventEncoder("rec-x").Encode(seen);
        Assert.Equal("system", (string?)o["actor"]);
        Assert.Empty(Repo.SchemaErrors(o));
    }

    [Fact]
    public async Task PipelineWritesEnvAppSeenBeforeTheFirstEventAndNoCauseForIt()
    {
        var sw = new StringWriter();
        RawEvent[] events =
        [
            new(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e1", ControlType = "Button" }) { App = App, Payload = new JsonObject { ["kind"] = "Input" } },
            new(SourceNames.Uia, T0.AddMilliseconds(50), "invoke", new RawSubject("Element") { Ref = "e1" }) { App = App },
            new(SourceNames.WinEvent, T0.AddMilliseconds(80), "window_show", new RawSubject("Window") { Ref = "w5" }) { App = new RawApp(99, @"C:\x\Other.exe") },
        ];
        var src = new ScriptedSource(events, SourceNames.Input);
        using (var writer = new JsonlWriter(sw))
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } },
                Environment = () => EnvironmentFacts.Json("Microsoft Windows 10.0.26100", 96, [(1920, 1080)], "en-US"),
                AppVersion = (_, _) => new AppVersionInfo("1.0", "1.0", 64),
            }, writer).RunUntilAsync(src.Written); // the stop flushes what is held
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        Assert.Equal(96, (int)lines[0]["payload"]!["env"]!["dpi"]!);
        var verbs = lines.Where(l => (string?)l["verb"] is not ("source_health" or "recording_state")).Select(l => (string)l["verb"]! + ":" + (string?)l["app"]?["exe"]).ToList();
        Assert.Equal(["app_seen:SampleOrderApp.exe", "click:SampleOrderApp.exe", "invoke:SampleOrderApp.exe", "app_seen:Other.exe", "window_show:Other.exe"], verbs);
        Assert.All(lines.Where(l => (string?)l["verb"] == "app_seen"), l => Assert.Null(l["causedBy"]));
        var invoke = lines.Single(l => (string?)l["verb"] == "invoke");
        Assert.Equal("sameElement", (string?)invoke["causeConfidence"]);    // app_seen did not break the click's star
    }

    // ---- the browser probe's replay facts ----

    [Fact]
    public void PageClicksCarryThePagesCountsAndStateAndMalformedFactsAreDropped()
    {
        var map = new BrowserEventMap(new RefRegistry(), BrowserEventMapTests.Domains, () => BrowserEventMapTests.Now);
        var click = BrowserEventMapTests.Click();
        click["uniq"] = new JsonObject { ["automationId"] = 1, ["name"] = 9, ["path"] = "x" };
        click["target"] = new JsonObject { ["enabled"] = false, ["offscreen"] = false, ["readOnly"] = true, ["patterns"] = new JsonArray("Invoke", "Click") };
        var raw = map.Map(click, BrowserEventMapTests.Edge)!;
        Assert.Equal("""{"kind":"Input","uniqueness":{"automationId":1,"name":2,"scope":"page"},"target":{"enabled":false,"offscreen":false,"readOnly":true,"patterns":["Invoke"]}}""", raw.Payload!.ToJsonString());
        var bad = BrowserEventMapTests.Click();
        bad["target"] = new JsonObject { ["enabled"] = "yes" };
        bad["uniq"] = "1";
        Assert.Equal("""{"kind":"Input"}""", map.Map(bad, BrowserEventMapTests.Edge)!.Payload!.ToJsonString());
    }

    [Fact]
    public void AFusedClickKeepsThePagesFactsAndTheHooksLineage()
    {
        var page = ReplayFacts.WithFacts(null, ReplayFacts.Uniqueness(1, 1, 1), ReplayFacts.Target(true, false, null, ["Invoke"]));
        var hook = ReplayFacts.WithFacts(new JsonObject { ["kind"] = "Input", ["clipSeq"] = 7 }, ReplayFacts.Uniqueness(null, 2, null), null);
        var merged = FusionStage.MergePayload(page, hook)!;
        Assert.Equal(1, (int)merged["uniqueness"]!["name"]!);
        Assert.Equal(7, (int)merged["clipSeq"]!);
    }
}
