using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>
/// Value settle (docs/privacy.md, "Only settled values"): inside the value window a typed value is text only once it is
/// settled; the events themselves (count, order, causes, lineage) are the fusion stage's. Pipeline-level: fusion →
/// settle → privacy filter → encoder → JSON.
/// </summary>
public class ValueSettleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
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
        using (var jsonl = new JsonlWriter(sw))
        {
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions
                {
                    AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32],
                    AllowedDomains = browser ? BrowserEventMapTests.Domains : Wintrail.Browser.DomainList.None,
                },
                Values = window,
                IsPaused = () => pausedSince != null && src.Written.IsCompleted,
                PausedSince = () => pausedSince,
                Clock = () => now = now.AddMilliseconds(100),
                HealthInterval = health ?? TimeSpan.FromMinutes(1),
            }, jsonl).RunUntilAsync(src.Written);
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
        var (all, lines) = await Record([.. events, Later(9)]);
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
        var (all, lines) = await Record([.. events, Later(9)], health: TimeSpan.Zero, clockFrom: T0.AddSeconds(1.6));
        Assert.Contains(all, o => (string?)o["verb"] == "source_health");
        var changes = Changes(all);
        Assert.Equal(events.Count, changes.Count);
        Assert.All(changes.SkipLast(1), c => Assert.Equal("NotRead", Kind(c["after"])));
        Assert.Equal("1234567890", Text(changes[^1]["after"]));
    }

    [Theory]
    [InlineData("key", "Enter")]
    [InlineData("key", "Delete")]
    [InlineData("shortcut", "Ctrl+Z")]
    [InlineData("key", "Tab")]
    public async Task AKeyInTheMiddleOfAFieldWritesNoIntermediateValue(string verb, string keys)
    {
        var events = new List<RawEvent> { Typed(0, "", "1234"), Typed(0.4, "1234", "1234 5678"), Input(0.7, verb, keys),
            Typed(0.75, "1234 5678", "1234 5678 90"), Typed(1.1, "1234 5678 90", "1234 5678 9018"), Later(9) };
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
        var (all, lines) = await Record([.. events, Later(9)], window);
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
        var events = new List<RawEvent> { Typed(0, "", "a"), Typed(1.2, "a", "ab"), lockEvent, Typed(3.0, "ab", "abc"), Later(9) };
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
            Input(1.95, "key"), Typed(2.0, "abACME-42", "abACME-42x"), Typed(2.4, "abACME-42x", "abACME-42xy"), Later(9),
        };
        var (all, lines) = await Record(events);
        var changes = Changes(all);
        Assert.Equal(5, changes.Count);                                     // no event lost or merged
        var paste = all.Single(o => (string?)o["verb"] == "paste");
        var pasted = changes[2];
        Assert.Equal((long)paste["seq"]!, (long)pasted["causedBy"]!);
        Assert.Equal("NotRead", Kind(pasted["after"]));                     // typing went on within 1.5 s: not settled
        Assert.Equal("abACME-42xy", Text(changes[^1]["after"]));
        var lineage = Wintrail.Render.Lineage.LineageQuery.Run(lines, null!, (long)pasted["seq"]!, null!, "en", false);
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
        var (all, _) = await Record([.. events.OrderBy(e => e.Time), Later(9)]);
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
        var events = new List<RawEvent> { Page(0, "", "sa"), Page(0.4, "sa", "sato@e"), Page(0.8, "sato@e", "sato@example.com"), Later(9) };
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
        outp.AddRange(s.Push(Health(T0.AddSeconds(1.7)), fromFusion: false));
        outp.AddRange(s.Push(F(Typed(0.4, "1234", "12345"))));               // the next keystroke, released later
        outp.AddRange(s.Cut());
        Assert.Equal(["value_change", "source_health", "value_change"], outp.Select(f => f.Event.Verb));
        Assert.Equal(RawValue.NotReadValue, outp[0].Event.After);
        Assert.Equal(T0, s.Clock - TimeSpan.FromSeconds(0.4));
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
        Assert.Equal([new RawValue.Plain("abcd"), RawValue.NotReadValue], outp.Select(f => f.Event.After));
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
}
