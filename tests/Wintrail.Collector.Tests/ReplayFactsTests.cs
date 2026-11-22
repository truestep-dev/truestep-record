using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Browser;
using Wintrail.Collector.Sources.Desktop;
using Xunit;

namespace Wintrail.Collector.Tests;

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

    // ---- W2 target ----

    [Fact]
    public void TargetComesFromCachedPropertiesOnly()
    {
        var button = new ElementInfo { IsEnabled = false, IsOffscreen = false, HasInvoke = true, HasScrollItem = true, IsActionable = true };
        Assert.Equal("""{"enabled":false,"offscreen":false,"patterns":["Invoke","ScrollItem"]}""", TargetFacts.Of(button)!.ToJsonString());
        var edit = new ElementInfo { IsEnabled = true, HasValue = true, IsReadOnly = true };
        Assert.Equal("""{"enabled":true,"offscreen":false,"readOnly":true,"patterns":["Value"]}""", TargetFacts.Of(edit)!.ToJsonString());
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

    [Fact]
    public void DialogPayloadCarriesIconAndDefaultButtonThroughThePrivacyRules()
    {
        var refs = new RefRegistry();
        var w = new WindowFact(0x500, "#32770", "Confirm", App, 0x400, true);
        var e = DesktopEvents.Window(SourceNames.WinEvent, T0, "dialog_open", w, refs,
            [new DialogChild(UiaIds.ButtonType, "Yes"), new DialogChild(UiaIds.ButtonType, "No"), new DialogChild(UiaIds.TextType, "Delete order 12345678?")],
            App, ("Question", "Send to a@b.example"));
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
        var t = new AppSeenTracker((pid, exe) => new AppVersionInfo("2.4.1.0", @"C:\build\2.4.1", 64));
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
        using (var writer = new JsonlWriter(sw))
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await new RecordingPipeline([new ListSource(events)], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } },
                Environment = () => EnvironmentFacts.Json("Microsoft Windows 10.0.26100", 96, [(1920, 1080)], "en-US"),
                AppVersion = (_, _) => new AppVersionInfo("1.0", "1.0", 64),
            }, writer).RunAsync(cts.Token);
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        Assert.Equal(96, (int)lines[0]["payload"]!["env"]!["dpi"]!);
        var verbs = lines.Where(l => (string?)l["verb"] is not ("source_health" or "recording_state")).Select(l => (string)l["verb"]! + ":" + (string?)l["app"]?["exe"]).ToList();
        Assert.Equal(["app_seen:SampleOrderApp.exe", "click:SampleOrderApp.exe", "invoke:SampleOrderApp.exe", "app_seen:Other.exe", "window_show:Other.exe"], verbs);
        Assert.All(lines.Where(l => (string?)l["verb"] == "app_seen"), l => Assert.Null(l["causedBy"]));
        var invoke = lines.Single(l => (string?)l["verb"] == "invoke");
        Assert.Equal("sameElement", (string?)invoke["causeConfidence"]);    // app_seen did not break the click's star
    }

    private sealed class ListSource(IReadOnlyList<RawEvent> events) : ISource
    {
        public string Name => SourceNames.Input;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events) await output.WriteAsync(e, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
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
        Assert.Equal("""{"kind":"Input","uniqueness":{"automationId":1,"name":2},"target":{"enabled":false,"offscreen":false,"readOnly":true,"patterns":["Invoke"]}}""", raw.Payload!.ToJsonString());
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
