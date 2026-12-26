using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>
/// Value settle (docs/privacy.md, "Only settled values"): inside the value window a typed value is text only once it is
/// settled; the events themselves (count, order, causes, lineage) are the fusion stage's. Pipeline-level: fusion →
/// settle → privacy filter → encoder → JSON.
/// </summary>
public class ValueSettleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));

    /// <summary>The pipeline's idle tick in these tests (the fake clock moves per call, not with real time).</summary>
    internal static readonly TimeSpan FastTick = TimeSpan.FromMilliseconds(5);
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry");
    private static readonly RawApp Other = new(4000, "other.exe", "Other");
    private static readonly RawSubject Field = new("Element") { Ref = "e18", ControlType = "Edit", AutomationId = "txtCustomer" };

    private static RawEvent Typed(double s, string? before, string after, RawSubject? field = null, RawApp? app = null) =>
        new(SourceNames.Uia, T0.AddSeconds(s), "value_change", field ?? Field)
        {
            App = app ?? App, Before = before == null ? null : new RawValue.Plain(before), After = new RawValue.Plain(after),
        };

    private static RawEvent Input(double s, string verb, string? keys = null) =>
        new(SourceNames.Input, T0.AddSeconds(s), verb, Field)
        {
            App = App, Payload = keys == null ? new JsonObject { ["kind"] = "Input" } : new JsonObject { ["kind"] = "Input", ["keys"] = keys },
        };

    /// <summary>Something much later in another application (the recording goes on): the last value is settled.</summary>
    private static RawEvent Later(double s) =>
        new(SourceNames.WinEvent, T0.AddSeconds(s), "title_change", new RawSubject("Window") { Ref = "w9" }) { App = Other, After = new RawValue.Label("x") };

    /// <summary>A typing run: a change every 0.4 s from <paramref name="from"/>, each value one character longer.</summary>
    private static List<RawEvent> Typing(double from, string start, string text)
    {
        var list = new List<RawEvent>();
        var before = start;
        for (int i = 0; i < text.Length; i++)
        {
            var after = start + text[..(i + 1)];
            list.Add(Typed(from + i * 0.4, before, after));
            before = after;
        }
        return list;
    }

    private static async Task<(List<JsonObject> all, List<string> lines)> Record(IEnumerable<RawEvent> events, ValuePermission? window = null,
        DateTimeOffset? pausedSince = null, bool browser = false, TimeSpan? health = null, DateTimeOffset? clockFrom = null)
    {
        window ??= Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var src = new ScriptedSource(events.ToList());
        // a pause noticed once everything is in, while the clock is past its start
        var now = clockFrom ?? (pausedSince is { } ps ? ps.AddSeconds(1) : T0);
        var sw = new StringWriter();
        // until everything is decided: the event that comes last (behind every held value) is written — the values
        // settle by the watermark only, not at the stop (a stop settles nothing)
        var last = events.MaxBy(e => e.Time)!;
        Func<WatchedSink, ScriptedSource, Task> until = pausedSince != null || last.Verb == "value_change"
            ? (_, s) => s.Written
            : (w, _) => w.WhenWritten(o => (string?)o["verb"] == last.Verb && (string?)o["subject"]?["ref"] == last.Subject.Ref);
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions
                {
                    AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32],
                    AllowedDomains = browser ? BrowserEventMapTests.Domains : Truestep.Record.Browser.DomainList.None,
                },
                Values = window,
                IsPaused = () => pausedSince != null && src.Written.IsCompleted,
                PausedSince = () => pausedSince,
                Clock = () => src.Written.IsCompleted ? now = now.AddMilliseconds(600) : now, // time runs once all is in
                Tick = FastTick,
                HealthInterval = health ?? TimeSpan.FromMinutes(1),
            }, watched).RunUntilAsync(until(watched, src));
        }
        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var all = lines.Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        foreach (var o in all) Assert.True(Repo.SchemaErrors(o) is { Count: 0 }, o.ToJsonString());
        Assert.Equal(all.Select((_, i) => (long)i + 1), all.Select(o => (long)o["seq"]!)); // nothing lost, seq in order
        return (all, lines);
    }

    private static ValuePermission Window(DateTimeOffset start, TimeSpan length)
    {
        var p = new ValuePermission();
        p.Grant(length, start);
        return p;
    }

    private static List<JsonObject> Changes(List<JsonObject> all, string? field = "e18") =>
        all.Where(o => (string?)o["verb"] == "value_change" && (field == null || (string?)o["subject"]!["ref"] == field)).ToList();

    private static string? Text(JsonNode? v) => v is JsonObject o && (string?)o["kind"] == "Text" ? (string?)o["text"] : null;

    private static string Kind(JsonNode? v) => v is JsonObject o ? (string)o["kind"]! : (string?)v ?? "absent";

    [Fact]
    public async Task TypingThenStoppingWritesTheFinalValueOnlyAndEveryEvent()
    {
        var events = Typing(0, "", "1234567890123");                       // 0 – 4.8 s, the 12-digit number and more
        var (all, lines) = await Record([.. events, Later(7)]);
        var changes = Changes(all);
        Assert.Equal(events.Count, changes.Count);                          // no event merged or lost
        Assert.All(changes.SkipLast(1), c => Assert.Equal("NotRead", Kind(c["after"])));
        Assert.Equal("1234567890123", Text(changes[^1]["after"]));
        Assert.Equal("NotRead", Kind(changes[^1]["before"]));               // the state before it was not settled
        Assert.Equal("", Text(changes[0]["before"]));                       // the field's value before it was typed in
        Assert.DoesNotContain(lines, l => l.Contains("\"12345678901\"") || l.Contains("\"1234567890\""));
    }

    /// <summary>Health ticks during typing (the recorder's events, stamped with the wall clock, which runs ahead of the
    /// held events' time) settle nothing.</summary>
    [Fact]
    public async Task HealthTicksDuringTypingSettleNothing()
    {
        var events = Typing(0, "", "1234567890");
        var (all, lines) = await Record([.. events, Later(7)], health: TimeSpan.Zero, clockFrom: T0.AddSeconds(1.6));
        Assert.Contains(all, o => (string?)o["verb"] == "source_health");
        var changes = Changes(all);
        Assert.Equal(events.Count, changes.Count);
        Assert.All(changes.SkipLast(1), c => Assert.Equal("NotRead", Kind(c["after"])));
        Assert.Equal("1234567890", Text(changes[^1]["after"]));
    }

    /// <summary>A source that writes each event once the pipeline's clock has passed its time plus a lag (a backlog in
    /// front of the channel); with <paramref name="publish"/> it says which stamped event it has not written yet.</summary>
    private sealed class LaggingSource(List<RawEvent> events, Func<DateTimeOffset> clock, TimeSpan lag, bool publish) : ISource
    {
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        private int _next;
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            if (publish) Health.OldestPending = () => Volatile.Read(ref _next) < events.Count && events[_next].Time <= clock() ? events[_next].Time : null;
            while (_next < events.Count)
            {
                if (clock() >= events[_next].Time + lag) { await output.WriteAsync(events[_next], ct); Interlocked.Increment(ref _next); }
                else await Task.Delay(5, ct);
            }
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    /// <summary>A source running seconds behind its own time stamps: the watermark waits for it (its lag, or what it
    /// says it has not written), so the changes still to come decide the earlier ones.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaggingSourceSettlesNothingEarly(bool publish)
    {
        var events = new List<RawEvent> { Typed(0, "", "1234"), Typed(0.6, "1234", "1234 5678"), Typed(1.2, "1234 5678", "1234 5678 9012") };
        var window = Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var now = T0;
        var gate = new Lock();
        DateTimeOffset Read() { lock (gate) return now; }
        var src = new LaggingSource(events, Read, TimeSpan.FromSeconds(3.2), publish);
        var sw = new StringWriter();
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                Clock = () => { lock (gate) return now = now.AddMilliseconds(250); },
                Tick = FastTick,
            }, watched).RunUntilAsync(watched.WhenWritten(WatchedSink.Verb("value_change"), 3));
        }
        var all = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        var changes = Changes(all);
        Assert.Equal(3, changes.Count);
        Assert.Equal(["NotRead", "NotRead"], changes.Take(2).Select(c => Kind(c["after"])));
        Assert.Equal("1234 5678 9012", Text(changes[2]["after"]));
    }

    /// <summary>Typing stops and nothing else happens: the final value is written once the watermark (the clock minus the
    /// reorder hold) has passed it by the gap — not before, and not much later.</summary>
    [Fact]
    public async Task TypingThatStopsWithNothingAfterIsWrittenByTheWatermark()
    {
        var events = Typing(0, "", "12345");                                  // 0 – 1.6 s
        var window = Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var now = T0;
        var sw = new StringWriter();
        DateTimeOffset? writtenAt = null;
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            var last = watched.WhenWritten(o => (string?)o["verb"] == "value_change" && Text(o["after"]) == "12345");
            _ = last.ContinueWith(_ => writtenAt = now, TaskScheduler.Default);
            var source = new ScriptedSource(events);
            await new RecordingPipeline([source], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                Clock = () => source.Written.IsCompleted ? now = now.AddMilliseconds(200) : now,
                Tick = FastTick,
            }, watched).RunUntilAsync(last);
        }
        var changes = Changes(sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList());
        Assert.Equal("12345", Text(changes[^1]["after"]));
        // decided when the clock passed the last change + reorder hold (1.5 s) + gap (1.5 s): 1.6 + 3.0 = 4.6 s
        Assert.InRange(writtenAt!.Value - T0, TimeSpan.FromSeconds(4.6), TimeSpan.FromSeconds(6.5));
    }

    /// <summary>`truestep-record values --stop` 2.6 s after the last change, with a source about 0.8 s late: like a lock, the watermark
    /// up to the window's end settles the value before the rest is cut (the cut used to be taken from the clock when the
    /// stop was noticed minus the hold and the lag: a value typed 3 s before the stop was written not read).</summary>
    [Fact]
    public async Task AUserStopSettlesWhatTheWatermarkSettlesUpToTheWindowsEnd()
    {
        var window = Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var now = T0.AddSeconds(0.5);                                         // the change arrives 0.5 s late
        bool ended = false;
        var sw = new StringWriter();
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            var off = watched.WhenWritten(o => (string?)o["verb"] == "values_off");
            var source = new ScriptedSource([Typed(0, "", "ACME-42")]);
            await new RecordingPipeline([source], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                Clock = () =>
                {
                    if (!source.Written.IsCompleted) return now;
                    now = now.AddMilliseconds(100);
                    if (!ended && now >= T0.AddSeconds(2.6)) { ended = true; window.End(T0.AddSeconds(2.6)); }
                    return now;
                },
                Tick = FastTick,
            }, watched).RunUntilAsync(off);
        }
        var all = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        Assert.Equal("stopped", (string?)all.Single(o => (string?)o["verb"] == "values_off")["payload"]!["reason"]);
        Assert.Equal("ACME-42", Text(Assert.Single(Changes(all))["after"]));
    }

    [Theory]
    [InlineData("key", "Enter")]
    [InlineData("key", "Delete")]
    [InlineData("shortcut", "Ctrl+Z")]
    [InlineData("key", "Tab")]
    public async Task AKeyInTheMiddleOfAFieldWritesNoIntermediateValue(string verb, string keys)
    {
        var events = new List<RawEvent> { Typed(0, "", "1234"), Typed(0.4, "1234", "1234 5678"), Input(0.7, verb, keys),
            Typed(0.75, "1234 5678", "1234 5678 90"), Typed(1.1, "1234 5678 90", "1234 5678 9018"), Later(7) };
        var (all, lines) = await Record(events);
        var changes = Changes(all);
        Assert.Equal(4, changes.Count);
        Assert.DoesNotContain(lines, l => l.Contains("1234 5678 90\"") || l.Contains("\"1234 5678\""));
        Assert.Equal("[my-number]", Text(changes[^1]["after"]));            // settled, then masked by the value rule
        Assert.Equal(events.Single(e => e.Verb == verb).Time, DateTimeOffset.Parse((string)all.Single(o => (string?)o["verb"] == verb)["t"]!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task TheWindowsEndInTheMiddleOfTypingLeavesNoValueAsText()
    {
        var window = Window(T0.AddSeconds(-1), TimeSpan.FromSeconds(3));    // ends at 2 s
        var events = Typing(0, "", "sato@example.com");                     // 0 – 6 s
        var (all, lines) = await Record([.. events, Later(7)], window);
        var changes = Changes(all);
        Assert.Equal(events.Count, changes.Count);
        Assert.All(changes, c => Assert.Null(Text(c["after"])));            // inside: not settled; outside: masked
        Assert.DoesNotContain(lines, l => l.Contains("sato@"));
    }

    [Fact]
    public async Task APauseInTheMiddleOfTypingLosesNoEventBeforeIt()
    {
        var events = Typing(0, "", "12345678");                            // 0 – 2.8 s
        var (all, _) = await Record(events, pausedSince: T0.AddSeconds(2));
        var changes = Changes(all);
        var t = (JsonObject c) => DateTimeOffset.Parse((string)c["t"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(events.Count(e => e.Time < T0.AddSeconds(2)), changes.Count(c => t(c) < T0.AddSeconds(2)));
        Assert.All(changes, c => Assert.Equal("NotRead", Kind(c["after"])));  // the last one before it: cut by the pause
    }

    [Fact]
    public async Task ALockSettlesNothing()
    {
        var lockEvent = new RawEvent(SourceNames.Session, T0.AddSeconds(1.4), "session_lock", new RawSubject("Session")) { Payload = new JsonObject { ["kind"] = "Session" } };
        var events = new List<RawEvent> { Typed(0, "", "a"), Typed(1.2, "a", "ab"), lockEvent, Typed(3.0, "ab", "abc"), Later(7) };
        var (all, lines) = await Record(events);
        var changes = Changes(all);
        Assert.Equal(3, changes.Count);
        Assert.Equal(["NotRead", "NotRead", "Masked"], changes.Select(c => Kind(c["after"])));
        Assert.DoesNotContain(lines, l => l.Contains("\"ab\""));
    }

    /// <summary>A paste in the middle of typing in one field: every change keeps its own event, the pasted one is
    /// caused by the paste and lineage links it (the link needs no text).</summary>
    [Theory]
    [InlineData(0.005)]                                                     // the effect at once
    [InlineData(0.6)]                                                       // a slow application
    public async Task APasteInsideTypingKeepsItsEventCauseAndLineage(double effectAfter)
    {
        var events = new List<RawEvent>
        {
            Input(0, "key"), Typed(0.01, "", "a"), Typed(0.4, "a", "ab"),
            Input(0.9, "paste", "Ctrl+V"), Typed(0.9 + effectAfter, "ab", "abACME-42"),
            Input(1.95, "key"), Typed(2.0, "abACME-42", "abACME-42x"), Typed(2.4, "abACME-42x", "abACME-42xy"), Later(7),
        };
        var (all, lines) = await Record(events);
        var changes = Changes(all);
        Assert.Equal(5, changes.Count);                                     // no event lost or merged
        var paste = all.Single(o => (string?)o["verb"] == "paste");
        var pasted = changes[2];
        Assert.Equal((long)paste["seq"]!, (long)pasted["causedBy"]!);
        Assert.Equal("NotRead", Kind(pasted["after"]));                     // typing went on within 1.5 s: not settled
        Assert.Equal("abACME-42xy", Text(changes[^1]["after"]));
        var lineage = Truestep.Record.Render.Lineage.LineageQuery.Run(lines, null!, (long)pasted["seq"]!, null!, "en", false);
        Assert.True(lineage.Ok, lineage.Text);
        Assert.Contains("paste", lineage.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ASelfUpdatingFieldIsWrittenOnlyWhenSettledAndOtherFieldsAreNotHeldBack()
    {
        var clock = new RawSubject("Element") { Ref = "e30", ControlType = "Edit", AutomationId = "txtClock" };
        var other = new RawSubject("Element") { Ref = "e31", ControlType = "Edit", AutomationId = "txtNote" };
        var events = new List<RawEvent>();
        for (int i = 0; i <= 5; i++) events.Add(Typed(i, $"0{i}", $"0{i + 1}", clock));
        events.Add(Typed(0.5, "", "note", other));
        var (all, _) = await Record([.. events.OrderBy(e => e.Time), Later(7)]);
        var ticks = Changes(all, "e30");
        Assert.Equal(6, ticks.Count);
        Assert.All(ticks.SkipLast(1), c => Assert.Equal("NotRead", Kind(c["after"])));
        Assert.Equal("06", Text(ticks[^1]["after"]));
        Assert.Equal("note", Text(Assert.Single(Changes(all, "e31"))["after"]));
    }

    [Fact]
    public async Task BrowserExtensionValuesAreSettledToo()
    {
        RawEvent Page(double s, string before, string after) =>
            new(SourceNames.Browser, T0.AddSeconds(s), "value_change", new RawSubject("Element") { Ref = "e40", Url = "https://orders.example.com/orders/1" })
            { App = new RawApp(5000, "msedge.exe", "Orders"), Before = new RawValue.Plain(before), After = new RawValue.Plain(after),
              Payload = new JsonObject { ["kind"] = "Element", ["property"] = "value", ["frameworkId"] = "DOM" } };
        var events = new List<RawEvent> { Page(0, "", "sa"), Page(0.4, "sa", "sato@e"), Page(0.8, "sato@e", "sato@example.com"), Later(7) };
        var (all, lines) = await Record(events, browser: true);
        var changes = Changes(all, "e40");
        Assert.Equal(3, changes.Count);
        Assert.Equal([null, null, "[email]"], changes.Select(c => Text(c["after"])));
        Assert.DoesNotContain(lines, l => l.Contains("sato@e\""));
    }

    // ---- the stage alone ----

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    private static FusedEvent Health(DateTimeOffset wall) =>
        new(new RawEvent(SourceNames.Recorder, wall, "source_health", new RawSubject("Source") { Name = "Uia" }) { Payload = new JsonObject { ["kind"] = "SourceHealth" } }, [SourceNames.Recorder], 1);

    [Fact]
    public void HeldValuesHoldTheEventsAfterThemUntilTheEventTimePassesTheGap()
    {
        var s = new ValueSettle(_ => true);
        Assert.Empty(s.Push(F(Typed(0, "", "a"))));
        Assert.Empty(s.Push(F(Later(0.1))));                                // behind the held value: waits
        Assert.Empty(s.Advance(T0.AddMilliseconds(1400)));
        var outp = s.Advance(T0.AddMilliseconds(1600));                    // fusion's watermark passed the gap: settled
        Assert.Equal(["value_change", "title_change"], outp.Select(f => f.Event.Verb));
        Assert.Equal(new RawValue.Plain("a"), outp[0].Event.After);
        // outside the window: nothing is held
        var off = new ValueSettle(_ => false);
        Assert.Single(off.Push(F(Typed(0, "", "a"))));
    }

    /// <summary>The recorder's own events carry the wall clock, ahead of the event time of what fusion still holds: a
    /// health tick during typing must not settle a value (the next keystroke is still in fusion).</summary>
    [Fact]
    public void TheRecordersOwnEventsDoNotMoveTheEventTime()
    {
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Typed(0, "", "1234"))));                      // released by fusion at wall 1.6 s
        outp.AddRange(s.Push(Health(T0.AddSeconds(1.7))));
        outp.AddRange(s.Push(F(Later(5))));                                  // nor do fusion's: only the watermark
        outp.AddRange(s.Push(F(Typed(0.4, "1234", "12345"))));               // the next keystroke, released later
        outp.AddRange(s.Cut());
        Assert.Equal(["value_change", "source_health", "title_change", "value_change"], outp.Select(f => f.Event.Verb));
        Assert.Equal(RawValue.NotReadValue, outp[0].Event.After);
        Assert.Equal(DateTimeOffset.MinValue, s.Clock);
    }

    /// <summary>A change of the field later than the gap decides nothing: a report in between may still come (late).
    /// Only the watermark settles.</summary>
    [Fact]
    public void ALateReportBetweenTwoChangesUnsettlesTheFirst()
    {
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Typed(0, "", "sato@e"))));
        outp.AddRange(s.Push(F(Typed(2.0, "sato@exa", "sato@example.com"))));
        Assert.Empty(outp);
        outp.AddRange(s.Push(F(Typed(1.0, "sato@e", "sato@exa"))));          // reported late
        outp.AddRange(s.Advance(T0.AddSeconds(10)));
        // the late report also unsettles the later value held when it came (a change from before it)
        Assert.Equal([RawValue.NotReadValue, RawValue.NotReadValue, RawValue.NotReadValue], outp.Select(f => f.Event.After));
    }

    [Fact]
    public void AChangeAtTheSameTimeUnsettles()
    {
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Typed(0, "", "sato@e"))));
        outp.AddRange(s.Push(F(Typed(0, "sato@e", "sato@ex"))));
        outp.AddRange(s.Advance(T0.AddSeconds(10)));
        Assert.All(outp, f => Assert.Equal(RawValue.NotReadValue, f.Event.After));
    }

    /// <summary>A step of the wall clock is not time that passed: back by more than the gap, or ahead of the monotonic
    /// time by more than it, settles nothing (a cut).</summary>
    [Fact]
    public void AStepOfTheClockIsACut()
    {
        var s = new ValueSettle(_ => true);
        s.Advance(T0.AddSeconds(100));
        var older = s.Push(F(Typed(0, "", "sato@e")));                       // older than the watermark: the clock stepped
        Assert.Equal(RawValue.NotReadValue, Assert.Single(older).Event.After);
        s.Push(F(Typed(101, "sato@e", "sato@ex")));
        var back = s.Advance(T0.AddSeconds(1));                              // the watermark stepped back by 99 s
        Assert.Equal(RawValue.NotReadValue, Assert.Single(back).Event.After);

        var real = TimeSpan.Zero;
        var t = new ValueSettle(_ => true, elapsed: () => real);
        t.Advance(T0.AddSeconds(-1));
        t.Push(F(Typed(0, "", "sato@e")));
        real = TimeSpan.FromSeconds(0.2);
        var ahead = t.Advance(T0.AddSeconds(30.2));                         // +30 s on the wall clock in 0.2 s
        Assert.Equal(RawValue.NotReadValue, Assert.Single(ahead).Event.After);
        t.Push(F(Typed(31, "sato@e", "sato@example.com")));
        real = TimeSpan.FromSeconds(3);
        var settled = t.Advance(T0.AddSeconds(33));                          // time that passed: settled
        Assert.Equal(new RawValue.Plain("sato@example.com"), Assert.Single(settled).Event.After);
    }

    /// <summary>After field states were evicted, a field without one is unknown: its value before is not read.</summary>
    [Fact]
    public void AfterAnEvictionAFieldWithoutStateIsUnknown()
    {
        var s = new ValueSettle(_ => true);
        RawEvent In(int field, double t, string before, string after) =>
            Typed(t, before, after, new RawSubject("Element") { Ref = "e" + field });
        s.Push(F(In(0, 0, "", "x")));
        Assert.Equal(new RawValue.Plain(""), Assert.Single(s.Advance(T0.AddSeconds(2))).Event.Before);  // never seen: kept
        for (int i = 1; i <= 10_001; i++) s.Push(F(In(i, 3, "", "v")));
        s.Advance(T0.AddSeconds(5));
        s.Push(F(In(0, 6, "x", "xy")));                                       // e0's state was evicted (least recent)
        Assert.Equal(RawValue.NotReadValue, Assert.Single(s.Advance(T0.AddSeconds(8))).Event.Before);
        s.Push(F(In(20_000, 9, "z", "zz")));                                  // a field never seen, but states were evicted
        Assert.Equal(RawValue.NotReadValue, Assert.Single(s.Advance(T0.AddSeconds(11))).Event.Before);
    }

    /// <summary>A focus moving away from the field does not settle its value (focus blips while typing are common):
    /// only the time rule does; a cut does not.</summary>
    [Fact]
    public void OnlyTimeSettlesAValueAndACutDoesNot()
    {
        var s = new ValueSettle(_ => true);
        s.Push(F(Typed(0, "", "ab")));
        var focus = new RawEvent(SourceNames.Uia, T0.AddSeconds(0.3), "focus", new RawSubject("Element") { Ref = "e19" }) { App = App };
        Assert.Empty(s.Push(F(focus)));                                     // still held
        var outp = s.Advance(T0.AddSeconds(1.6));
        Assert.Equal(new RawValue.Plain("ab"), outp[0].Event.After);
        // the next change starts from the settled value: its value before is kept
        s.Push(F(Typed(2, "ab", "abc")));
        var cut = s.Cut();
        Assert.Equal((new RawValue.Plain("ab"), RawValue.NotReadValue), (cut[0].Event.Before, cut[0].Event.After));
        // after a value that was not settled, the value before is not read either
        s.Push(F(Typed(5, "abc", "abcd")));
        Assert.Equal(RawValue.NotReadValue, s.Cut()[0].Event.Before);
    }

    /// <summary>A change that comes out of order (a late report of an earlier state) is never settled and does not
    /// decide the value held before it.</summary>
    [Fact]
    public void ALateEarlierChangeIsNotSettled()
    {
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Typed(1.0, "abc", "abcd"))));
        outp.AddRange(s.Push(F(Typed(0.5, "ab", "abc"))));                  // reported late
        outp.AddRange(s.Advance(T0.AddSeconds(3)));
        Assert.Equal([RawValue.NotReadValue, RawValue.NotReadValue], outp.Select(f => f.Event.After));   // both
        // also after the later one was written
        outp.Clear();
        outp.AddRange(s.Push(F(Typed(0.8, "abc", "abcX"))));
        outp.AddRange(s.Advance(T0.AddSeconds(5)));
        Assert.Equal(RawValue.NotReadValue, Assert.Single(outp).Event.After);
    }

    /// <summary>The name of an edit / document / value element can be its content (a name_change with the value read):
    /// held and settled like a value change, per field and verb.</summary>
    [Fact]
    public void ANameThatIsTheValueIsSettledToo()
    {
        RawEvent Named(double t, string name) =>
            new(SourceNames.WinEvent, T0.AddSeconds(t), "name_change", Field) { App = App, After = new RawValue.Plain(name) };
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Named(0, "sato@e"))));
        outp.AddRange(s.Push(F(Typed(0.2, "", "x"))));                       // another verb: another field
        outp.AddRange(s.Push(F(Named(0.4, "sato@example.com"))));
        outp.AddRange(s.Advance(T0.AddSeconds(3)));
        Assert.Equal([RawValue.NotReadValue, new RawValue.Plain("x"), new RawValue.Plain("sato@example.com")], outp.Select(f => f.Event.After));
        Assert.False(new ValueSettle(_ => true).Holds(F(Named(0, "x") with { After = new RawValue.Label("x") })));  // a label: not held
    }

    // ---- clock steps smaller than the gap, lag onset, a stalled source ----

    /// <summary>The wall clock steps back by 1.2 s (less than the gap) between two keystrokes: noticed against the
    /// monotonic time, a cut — the intermediate value is not written.</summary>
    [Fact]
    public void ASmallBackStepOfTheClockIsACut()
    {
        var real = TimeSpan.FromSeconds(10);
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        var wall = T0.AddSeconds(10);
        outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        outp.AddRange(s.Push(F(Typed(10.0, "sato", "sato@e"))));
        real = TimeSpan.FromSeconds(10.2); wall = T0.AddSeconds(9.0);
        outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        outp.AddRange(s.Push(F(Typed(9.2, "sato@e", "sato@ex"))));
        outp.AddRange(s.Push(F(Typed(9.6, "sato@ex", "sato@ex.com"))));
        for (int i = 0; i < 30; i++)
        {
            real += TimeSpan.FromMilliseconds(250); wall += TimeSpan.FromMilliseconds(250);
            outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        }
        Assert.Equal(RawValue.NotReadValue, outp[0].Event.After);
        Assert.DoesNotContain(outp.Take(2), f => f.Event.After is RawValue.Plain);
        Assert.Equal(new RawValue.Plain("sato@ex.com"), outp[^1].Event.After);   // after the step: settled again
    }

    /// <summary>The wall clock steps ahead by 1.4 s in 0.4 s of real time: a cut too.</summary>
    [Fact]
    public void ASmallForwardStepOfTheClockIsACut()
    {
        var real = TimeSpan.FromSeconds(10);
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        var wall = T0.AddSeconds(10);
        outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        outp.AddRange(s.Push(F(Typed(10.0, "sato", "sato@e"))));
        real = TimeSpan.FromSeconds(10.4); wall = T0.AddSeconds(11.8);
        outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        outp.AddRange(s.Push(F(Typed(11.8, "sato@e", "sato@ex.com"))));
        for (int i = 0; i < 30; i++)
        {
            real += TimeSpan.FromMilliseconds(250); wall += TimeSpan.FromMilliseconds(250);
            outp.AddRange(s.Advance(wall.AddSeconds(-1.5), wall, real));
        }
        Assert.Equal(RawValue.NotReadValue, outp[0].Event.After);
        Assert.Equal(new RawValue.Plain("sato@ex.com"), outp[^1].Event.After);
        // time that passed is no step: 250 ms of wall clock in 250 ms of real time, with 200 ms of tolerance
        var t = new ValueSettle(_ => true);
        t.Advance(T0, T0, TimeSpan.Zero);
        t.Push(F(Typed(0.1, "", "a")));
        Assert.Empty(t.Advance(T0.AddSeconds(1.4), T0.AddSeconds(1.5), TimeSpan.FromSeconds(1.4)));
        Assert.Equal(new RawValue.Plain("a"), Assert.Single(t.Advance(T0.AddSeconds(1.7), T0.AddSeconds(1.8), TimeSpan.FromSeconds(1.7))).Event.After);
    }

    /// <summary>A change of the field from before a held value, arriving while it is held, unsettles it.</summary>
    [Fact]
    public void AnEarlierChangeArrivingLateUnsettlesTheHeldValue()
    {
        var s = new ValueSettle(_ => true);
        var outp = new List<FusedEvent>();
        outp.AddRange(s.Push(F(Typed(5, "abc", "abcd"))));
        outp.AddRange(s.Push(F(Typed(1, "ab", "abc"))));                  // 4 s earlier, arriving late
        outp.AddRange(s.Advance(T0.AddSeconds(20)));
        Assert.All(outp, f => Assert.Equal(RawValue.NotReadValue, f.Event.After));
    }

    /// <summary>A source on time and then lagging by 2.5 s, publishing nothing (a source that stamps right before it
    /// writes cannot lag behind its stamps; this one does): the lag is measured when its first late event arrives, and
    /// the intermediate values are not written as text, the final one is.</summary>
    private sealed class OnsetSource(List<(RawEvent e, TimeSpan lag)> events, Func<DateTimeOffset> clock) : ISource
    {
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            int i = 0;
            while (i < events.Count)
            {
                if (clock() >= events[i].e.Time + events[i].lag) { await output.WriteAsync(events[i].e, ct); i++; }
                else await Task.Delay(2, ct);
            }
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task ALagOnsetWithoutAPublishedPendingTimeWritesNoIntermediateValue()
    {
        var lag = TimeSpan.FromSeconds(2.5);
        var events = new List<(RawEvent, TimeSpan)>
        {
            (Typed(0, "", "1234"), TimeSpan.Zero), (Typed(0.4, "1234", "12345678"), TimeSpan.Zero),
            (Typed(0.8, "12345678", "1234567890"), lag), (Typed(1.2, "1234567890", "1234567890123"), lag),
        };
        var window = Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var now = T0; var gate = new Lock();
        DateTimeOffset Read() { lock (gate) return now; }
        var sw = new StringWriter();
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            await new RecordingPipeline([new OnsetSource(events, Read)], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                Clock = () => { lock (gate) return now = now.AddMilliseconds(100); },
                Tick = FastTick,
            }, watched).RunUntilAsync(watched.WhenWritten(WatchedSink.Verb("value_change"), 4));
        }
        var changes = Changes(sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList());
        Assert.Equal(4, changes.Count);
        Assert.All(changes.Take(3), c => Assert.Null(Text(c["after"])));
        Assert.Equal("1234567890123", Text(changes[3]["after"]));
    }

    /// <summary>A source whose oldest unwritten event never moves (stuck): after the stall limit it is reported degraded
    /// and no longer holds anything back — the events after a held value flow again, the value is not read.</summary>
    private sealed class StuckSource(DateTimeOffset at) : ISource
    {
        public string Name => SourceNames.WinEvent;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            Health.OldestPending = () => at;
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task AStalledSourceHoldsEventsBackOnlyUntilTheLimit()
    {
        var window = Window(T0.AddMinutes(-1), TimeSpan.FromMinutes(10));
        var now = T0;
        var evs = new List<RawEvent> { Typed(1, "", "x") };
        for (int i = 0; i < 20; i++)
            evs.Add(new RawEvent(SourceNames.WinEvent, T0.AddSeconds(2 + i), "title_change", new RawSubject("Window") { Ref = "w9" }) { App = App, After = new RawValue.Label("t" + i) });
        var stuck = new StuckSource(T0.AddSeconds(0.5));
        var sw = new StringWriter();
        DateTimeOffset? flowing = null;
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            var first = watched.WhenWritten(WatchedSink.Verb("title_change"));
            _ = first.ContinueWith(_ => flowing = now, TaskScheduler.Default);
            var scripted = new ScriptedSource(evs);
            await new RecordingPipeline([scripted, stuck], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                Clock = () => scripted.Written.IsCompleted ? now = now.AddMilliseconds(200) : now,
                Tick = FastTick,
            }, watched).RunUntilAsync(watched.WhenWritten(WatchedSink.Verb("title_change"), 20));
        }
        var all = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        Assert.Equal("NotRead", Kind(Assert.Single(Changes(all))["after"]));
        Assert.Equal(20, all.Count(o => (string?)o["verb"] == "title_change"));
        // flowing again once the source was stalled for 15 s (its oldest event at 0.5 s), not later than a tick after
        Assert.InRange(flowing!.Value - T0, TimeSpan.FromSeconds(15.5), TimeSpan.FromSeconds(18));
        Assert.Contains(all, o => (string?)o["verb"] == "source_health" && (string?)o["payload"]!["source"] == "WinEvent" && (string?)o["payload"]!["state"] == "Degraded");
    }
}
