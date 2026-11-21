using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>Pipeline features the desktop sources rely on: contributor lists, source-side counts, labels, the
/// reorder hold, and the element table.</summary>
public class PipelineExtensionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry", "Wpf");

    [Fact]
    public void AlsoFromContributorsAppearInSourceAndRankThePayload()
    {
        var f = new FusionStage();
        f.Push(new RawEvent(SourceNames.WinEvent, T0, "focus", new RawSubject("Element") { Ref = "e1" })
            { App = App, AlsoFrom = [SourceNames.Uia, SourceNames.Msaa], Payload = new JsonObject { ["kind"] = "Element", ["frameworkId"] = "Win32" } });
        f.Push(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(30), "focus", new RawSubject("Element") { Ref = "e1", TopLevelRef = "w2" })
            { App = App, Payload = new JsonObject { ["kind"] = "Element", ["frameworkId"] = "WPF" } });
        var e = Assert.Single(f.FlushAll());
        Assert.Equal([SourceNames.Uia, SourceNames.Msaa, SourceNames.WinEvent], e.Sources);
        Assert.Equal(1, e.Count);                                     // two reports of one fact, not a repeat
        Assert.Equal("Win32", (string?)e.Event.Payload!["frameworkId"]); // same rank (UIA): the first payload stays
        Assert.Equal("w2", e.Event.Subject.TopLevelRef);              // missing subject fields are filled in
    }

    [Fact]
    public void SourceSideCountBecomesTheEventCountAndInputsStayUnmerged()
    {
        var f = new FusionStage();
        f.Push(new RawEvent(SourceNames.Input, T0, "key", new RawSubject("Element") { Ref = "e1" }) { App = App, Count = 7 });
        f.Push(new RawEvent(SourceNames.Input, T0.AddMilliseconds(100), "key", new RawSubject("Element") { Ref = "e1" }) { App = App, Count = 3 });
        var outp = f.FlushAll();
        Assert.Equal([7, 3], outp.Select(o => o.Count));
        var enc = new EventEncoder("rec-x");
        Assert.Equal(7, (int)enc.Encode(outp[0])["count"]!);
    }

    [Fact]
    public void HoldLetsALateClickBeWrittenBeforeItsEffect()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        // the invoke (UIA event) reaches the pipeline first; the click needed 400 ms to identify its element
        Assert.Empty(f.Push(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(20), "invoke", new RawSubject("Element") { Ref = "e6" }) { App = App }));
        Assert.Empty(f.FlushExpired(T0.AddMilliseconds(400)));
        Assert.Empty(f.Push(new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e6" }) { App = App }));
        var outp = f.FlushExpired(T0.AddMilliseconds(1600));
        Assert.Equal(["click", "invoke"], outp.Select(o => o.Event.Verb));
        var enc = new EventEncoder("rec-x");
        var lines = outp.Select(enc.Encode).ToList();
        Assert.Equal("sameElement", (string?)lines[1]["causeConfidence"]);
    }

    [Fact]
    public void LabelsAreKeptAsRedactedText()
    {
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, HashKey = new byte[32] });
        var raw = new RawEvent(SourceNames.Uia, T0, "itemstatus_change", new RawSubject("Element") { Ref = "e3" })
        {
            App = App, Before = RawValue.EmptyValue, After = new RawValue.Label("Call 03-1234-5678 or mail a@b.example"),
        };
        var o = new EventEncoder("rec-x").Encode(p.Apply(new FusedEvent(raw, [raw.Source], 1))!);
        Assert.Equal("Text", (string?)o["after"]!["kind"]);
        Assert.Equal("Call [number] or mail [email]", (string?)o["after"]!["text"]);
        Assert.Equal("Empty", (string?)o["before"]);
        Assert.Empty(Repo.SchemaErrors(o));
    }

    private sealed class Catalog : IElementCatalog
    {
        public ElementDescription? Describe(string localRef) => localRef switch
        {
            "e1" => new ElementDescription("txtAmount", "Amount for a@b.example", "Edit", "TextBox", "WPF",
                [new PathStepInfo("Pane", AutomationId: "orderForm"), new PathStepInfo("Edit", AutomationId: "txtAmount")],
                @"C:\Apps\SampleOrderApp.exe", "HwndWrapper[SampleOrderApp]", "Order entry"),
            "e2" => new ElementDescription(null, null, "Button", null, null, [new PathStepInfo("Pane", Index: 2), new PathStepInfo("Button")], "legacy.exe"),
            _ => null,
        };
    }

    [Fact]
    public void ElementTableHasWrittenRefsWithSeqRangeAndPrivacyRules()
    {
        var privacy = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } });
        var w = new ElementTableWriter("rec-20261201-090000-7f3a", new Catalog(), privacy);
        w.Observe(new JsonObject { ["seq"] = 3, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = "e1" } });
        w.Observe(new JsonObject { ["seq"] = 4, ["subject"] = new JsonObject { ["kind"] = "Window", ["ref"] = "w1" } });
        w.Observe(new JsonObject { ["seq"] = 9, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = "e2" } });
        w.Observe(new JsonObject { ["seq"] = 12, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = "e1" } });
        w.Observe(new JsonObject { ["seq"] = 13, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = "e404" } });
        var json = Wintrail.Schema.Json.serializeIndented(w.TakeChanges());
        var table = Wintrail.Schema.Json.deserialize<Wintrail.Schema.ElementTable>(json);
        Assert.Equal(["e1", "e2"], table.elements.Select(e => e.@ref));
        var e1 = table.elements.Head;
        Assert.Equal((3L, 12L), (e1.firstSeq, e1.lastSeq));
        Assert.Equal("rec-20261201-090000-7f3a:e1", Wintrail.Schema.DurableRefModule.value(e1.durableRef));
        Assert.Equal("SampleOrderApp.exe", e1.descriptor.topLevel.exe);              // file name only
        Assert.Equal("Amount for [email]", e1.descriptor.name.Value);               // labels are redacted
        Assert.Equal("/Pane[@AutomationId='orderForm']/Edit[@AutomationId='txtAmount']",
            Wintrail.Schema.ElementPath.render(e1.descriptor.path.Value));
        var e2 = table.elements.Tail.Head;
        Assert.Equal("/Pane[2]/Button", Wintrail.Schema.ElementPath.render(e2.descriptor.path.Value));
        Assert.Equal(2, e2.descriptor.path.Value.Head.index.Value);                  // 1-based
        Assert.Equal(json, Wintrail.Schema.Json.serializeIndented(table));           // round trip
    }
}

/// <summary>Review 2, minor 3: the pipeline noticed a pause up to a second late and wrote what happened meanwhile.</summary>
public class PauseCutoffTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(1, "app.exe");

    [Fact]
    public void FusionDiscardsWhatIsHeldFromThePauseOn()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(new RawEvent(SourceNames.Input, T0, "key", new RawSubject("Element") { Ref = "e1" }) { App = App });
        f.Push(new RawEvent(SourceNames.Input, T0.AddMilliseconds(600), "key", new RawSubject("Element") { Ref = "e1" }) { App = App });
        f.Push(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(700), "value_change", new RawSubject("Element") { Ref = "e1" }) { App = App });
        var kept = f.FlushBefore(T0.AddMilliseconds(500), out int dropped);
        Assert.Equal([T0], kept.Select(k => k.Event.Time));
        Assert.Equal(2, dropped);
        Assert.Equal(0, f.PendingCount);
    }

    private sealed class Typing(DateTimeOffset[] times) : ISource
    {
        public string Name => SourceNames.Input;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var t in times) await output.WriteAsync(new RawEvent(SourceNames.Input, t, "key", new RawSubject("Element") { Ref = "e1" }) { App = App }, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task EventsAfterThePauseBeganAreNotWrittenAlthoughThePauseIsNoticedLater()
    {
        var now = T0;
        var pausedAt = T0.AddMilliseconds(400);
        var src = new Typing([T0.AddMilliseconds(100), T0.AddMilliseconds(500), T0.AddMilliseconds(800)]);
        var sw = new StringWriter();
        using (var writer = new JsonlWriter(sw))
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-x",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } },
                Clock = () => now = now.AddMilliseconds(100),
                IsPaused = () => now >= T0.AddMilliseconds(1200),   // noticed 800 ms after the pause began
                PausedSince = () => pausedAt,
            }, writer).RunAsync(cts.Token);
        var keys = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => System.Text.Json.Nodes.JsonNode.Parse(l)!)
            .Where(n => (string)n["verb"]! == "key").ToList();
        var key = Assert.Single(keys);                                  // only the key before the pause
        Assert.Equal(T0.AddMilliseconds(100), DateTimeOffset.Parse((string)key["t"]!, System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>Review 3, minor 2: the cutoff fell back to "now" when the pause start was unknown or in the future.</summary>
public class PauseFallbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintrail-pause-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static readonly DateTimeOffset Now = new(2026, 11, 21, 12, 0, 0, TimeSpan.FromHours(9));

    [Fact]
    public void CutoffIsThePauseStartOrEverythingHeld()
    {
        Assert.Equal(Now.AddSeconds(-1), RecordingPipeline.PauseCutoff(Now.AddSeconds(-1), Now));
        Assert.Equal(DateTimeOffset.MinValue, RecordingPipeline.PauseCutoff(null, Now));               // unknown: drop all held
        Assert.Equal(DateTimeOffset.MinValue, RecordingPipeline.PauseCutoff(Now.AddMinutes(5), Now));  // future: drop all held
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(new RawEvent(SourceNames.Input, Now.AddMilliseconds(-900), "key", new RawSubject("Element") { Ref = "e1" }) { App = new RawApp(1, "a.exe") });
        Assert.Empty(f.FlushBefore(RecordingPipeline.PauseCutoff(null, Now), out int dropped));
        Assert.Equal(1, dropped);
    }

    [Fact]
    public void PausedSinceIsTheFlagsWriteTimeWhenSensible()
    {
        var store = new Wintrail.Collector.Recording.RecordingStore(_root);
        Assert.Null(store.PausedSince());                                         // not paused
        store.SetPaused(true);
        var since = store.PausedSince();
        Assert.NotNull(since);
        Assert.InRange(DateTimeOffset.Now - since!.Value, TimeSpan.FromSeconds(-1), TimeSpan.FromMinutes(1));
        File.SetLastWriteTimeUtc(store.ControlFile, DateTime.UtcNow.AddHours(1));  // clock skew / copied file
        Assert.Null(store.PausedSince());
        store.SetPaused(false);
        Assert.Null(store.PausedSince());
    }
}
