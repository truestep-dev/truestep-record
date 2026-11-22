using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

public class FusionStageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry");

    private static RawEvent Ev(string source, int ms, string verb, RawSubject subject, JsonObject? payload = null, string? partial = null) =>
        new(source, T0.AddMilliseconds(ms), verb, subject) { App = App, Payload = payload, PartialReason = partial };

    private static readonly RawSubject Dialog = new("Dialog") { Ref = "w5", ClassName = "#32770" };

    [Fact]
    public void WinEventAndUiaReportsOfOneDialogAreFusedAndUiaFillsTheContent()
    {
        var f = new FusionStage();
        Assert.Empty(f.Push(Ev(SourceNames.WinEvent, 0, "dialog_open", Dialog, partial: "uia_pending")));
        Assert.Empty(f.Push(Ev(SourceNames.Uia, 120, "dialog_open", Dialog with { Name = "Confirm" },
            new JsonObject { ["kind"] = "Dialog", ["buttons"] = new JsonArray("Yes", "No"), ["text"] = new JsonArray() })));
        var outp = f.FlushExpired(T0.AddMilliseconds(400));
        var e = Assert.Single(outp);
        Assert.Equal([SourceNames.Uia, SourceNames.WinEvent], e.Sources);
        Assert.Equal(1, e.Count);
        Assert.Equal("Confirm", e.Event.Subject.Name);
        Assert.Equal("#32770", e.Event.Subject.ClassName);
        Assert.Null(e.Event.PartialReason); // UIA delivered the content
        Assert.Equal("Dialog", (string?)e.Event.Payload!["kind"]);
    }

    [Fact]
    public void StaysPartialWhenNoSourceCouldReadTheContent()
    {
        var f = new FusionStage();
        f.Push(Ev(SourceNames.WinEvent, 0, "dialog_open", Dialog, partial: "uia_timeout"));
        var e = Assert.Single(f.FlushAll());
        Assert.Equal("uia_timeout", e.Event.PartialReason);
    }

    [Fact]
    public void RepeatsFromOneSourceAreCoalescedKeepingFirstBeforeAndLastAfter()
    {
        var f = new FusionStage();
        var field = new RawSubject("Element") { Ref = "e12" };
        for (int i = 0; i < 5; i++)
            f.Push(Ev(SourceNames.Uia, i * 50, "value_change", field) with { Before = new RawValue.Plain("v" + i), After = new RawValue.Plain("v" + (i + 1)) });
        var e = Assert.Single(f.FlushAll());
        Assert.Equal(5, e.Count);
        Assert.Equal(new RawValue.Plain("v0"), e.Event.Before);
        Assert.Equal(new RawValue.Plain("v5"), e.Event.After);
    }

    private static RawEvent Typed(int ms, string? before, string after, string source = SourceNames.Uia) =>
        Ev(source, ms, "value_change", new RawSubject("Element") { Ref = "e18" }) with
        {
            Before = before == null ? null : new RawValue.Plain(before), After = after.Length == 0 ? RawValue.EmptyValue : new RawValue.Plain(after),
        };

    /// <summary>The states a field passes through while it is typed are prefixes of the final value ("MyNumber
    /// 1234567890" on the way to a 12-digit My Number, "sato@e" on the way to an address) that no masking rule can
    /// recognise: a typing burst is one event with the value before it and the value it ended with.</summary>
    [Fact]
    public void ATypingBurstKeepsOnlyTheValueBeforeAndTheFinalValue()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        var outp = new List<FusedEvent>();
        string[] states = ["MyNumber ", "MyNumber 1234567890", "MyNumber 123456789018 sato@e", "MyNumber 123456789018 sato@example.com"];
        string before = "INV-2026-0042";
        for (int i = 0; i < states.Length; i++)
        {
            outp.AddRange(f.Push(Typed(i * 320, before, states[i])));     // farther apart than the fusion window
            before = states[i];
        }
        outp.AddRange(f.FlushExpired(T0.AddMilliseconds(960 + 1400)));   // the burst may still go on
        Assert.Empty(outp);
        outp.AddRange(f.FlushExpired(T0.AddMilliseconds(960 + 1600)));
        var e = Assert.Single(outp);
        Assert.Equal(new RawValue.Plain("INV-2026-0042"), e.Event.Before);
        Assert.Equal(new RawValue.Plain("MyNumber 123456789018 sato@example.com"), e.Event.After);
        Assert.Equal(T0, e.Event.Time);                                  // dated at its start, like every coalesced event
        Assert.Equal(4, e.Count);
        Assert.Equal("MyNumber [my-number] [email]", PrivacyFilter.RedactValue(((RawValue.Plain)e.Event.After!).Text));
    }

    [Fact]
    public void ATypingBurstEndsAtAPauseAtItsLimitAndAtTheValueWindowsEdge()
    {
        // a pause longer than the gap: two events
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        var paused = new List<FusedEvent>();
        paused.AddRange(f.Push(Typed(0, "", "12")));
        paused.AddRange(f.Push(Typed(1600, "12", "1234")));
        paused.AddRange(f.FlushAll());
        Assert.Equal(["12", "1234"], paused.Select(x => ((RawValue.Plain)x.Event.After!).Text));

        // a field that keeps changing is still written after MaxBurst
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { MaxBurst = TimeSpan.FromSeconds(2) };
        var outp = new List<FusedEvent>();
        for (int i = 0; i <= 10; i++) outp.AddRange(f.Push(Typed(i * 500, null, "t" + i)));
        outp.AddRange(f.FlushAll());
        Assert.Equal(["t4", "t9", "t10"], outp.Select(x => ((RawValue.Plain)x.Event.After!).Text));

        // never across the value window's end: what was typed after it is not dated inside it
        var end = T0.AddMilliseconds(500);
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { ValueWindowAt = t => t < end };
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(400, "a", "ab"));
        f.Push(Typed(800, "ab", "abc"));
        f.Push(Typed(1100, "abc", "abcd"));
        var parts = f.FlushAll();
        Assert.Equal(["ab", "abcd"], parts.Select(x => ((RawValue.Plain)x.Event.After!).Text));
        Assert.Equal(T0.AddMilliseconds(800), parts[1].Event.Time);
        Assert.Equal(T0.AddMilliseconds(400), parts[0].Event.ValueTime);  // the privacy filter checks the window then too

        // nor across a lock (the window's end is applied only when the lock is written, after the burst): a value the
        // burst took from after the lock is not kept
        bool Locks(RawEvent e) => e.Verb == "session_lock";
        var session = new RawSubject("Session");
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { CutsBursts = Locks };
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(400, "a", "ab"));
        f.Push(Ev(SourceNames.Session, 600, "session_lock", session));
        f.Push(Typed(800, "ab", "abc"));
        Assert.Equal(["ab", null, "abc"], f.FlushAll().Select(x => (x.Event.After as RawValue.Plain)?.Text));
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { CutsBursts = Locks };
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(800, "a", "ab"));
        f.Push(Ev(SourceNames.Session, 600, "session_lock", session));  // reported after the change that followed it
        var cut = f.FlushAll();
        Assert.Equal(RawValue.NotReadValue, cut[0].Event.After);

        // nor into a pause: what was typed after the pause started is not written
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(800, "a", "ab"));
        var kept = Assert.Single(f.FlushBefore(T0.AddMilliseconds(600), out int dropped));
        Assert.Equal((0, RawValue.NotReadValue), (dropped, kept.Event.After));
    }

    [Fact]
    public void ATypingBurstHoldsLaterEventsAndKeepsItsLatestReadValue()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        var outp = new List<FusedEvent>();
        outp.AddRange(f.Push(Typed(0, "", "s")));
        outp.AddRange(f.Push(Ev(SourceNames.Input, 100, "click", new RawSubject("Element") { Ref = "e2" })));
        outp.AddRange(f.Push(Typed(1000, "s", "sato")));
        // a report of the same change without the value (a source that did not read it), and a late report of an
        // earlier state: neither replaces the latest value read
        outp.AddRange(f.Push(Typed(1100, null, "x", SourceNames.WinEvent) with { After = RawValue.NotReadValue }));
        outp.AddRange(f.Push(Typed(900, "s", "sat", SourceNames.WinEvent)));
        outp.AddRange(f.FlushExpired(T0.AddMilliseconds(2000)));
        Assert.Empty(outp);                                              // the click waits for the burst before it
        outp.AddRange(f.FlushExpired(T0.AddMilliseconds(2700)));
        Assert.Equal(["value_change", "click"], outp.Select(x => x.Event.Verb));
        Assert.Equal(new RawValue.Plain("sato"), outp[0].Event.After);

        // values that were not read keep the fusion window: no burst
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        var masked = Ev(SourceNames.Uia, 0, "value_change", new RawSubject("Element") { Ref = "e18" }) with { After = new RawValue.Masked("string", 3) };
        f.Push(masked);
        f.Push(masked with { Time = T0.AddMilliseconds(400) });
        Assert.Equal(2, f.FlushAll().Count);
    }

    [Fact]
    public void EventsOutsideTheWindowOrAboutOtherSubjectsStaySeparate()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300));
        var a = new RawSubject("Element") { Ref = "e1" };
        var b = new RawSubject("Element") { Ref = "e2" };
        var ready = new List<FusedEvent>();
        ready.AddRange(f.Push(Ev(SourceNames.Uia, 0, "focus", a)));
        ready.AddRange(f.Push(Ev(SourceNames.Uia, 100, "focus", b)));
        ready.AddRange(f.Push(Ev(SourceNames.Uia, 500, "focus", a)));
        ready.AddRange(f.FlushAll());
        Assert.Equal(["e1", "e2", "e1"], ready.Select(r => r.Event.Subject.Ref));
    }

    [Fact]
    public void EveryClickCounts()
    {
        var f = new FusionStage();
        var button = new RawSubject("Element") { Ref = "e6", ControlType = "Button" };
        f.Push(Ev(SourceNames.Input, 0, "click", button));
        f.Push(Ev(SourceNames.Input, 80, "click", button));
        Assert.Equal(2, f.FlushAll().Count);
    }

    [Fact]
    public void ComPayloadWinsOverUia()
    {
        var f = new FusionStage();
        var range = new RawSubject("Range") { Name = "$B$3" };
        f.Push(Ev(SourceNames.Uia, 0, "sheet_change", range, new JsonObject { ["kind"] = "Element" }));
        f.Push(Ev(SourceNames.Com, 30, "sheet_change", range, new JsonObject { ["kind"] = "Excel", ["sheet"] = "Invoice" }));
        var e = Assert.Single(f.FlushAll());
        Assert.Equal("Excel", (string?)e.Event.Payload!["kind"]);
        Assert.Equal(SourceNames.Com, e.Sources[0]);
    }

    [Fact]
    public void OutputIsOrderedByFirstTime()
    {
        var f = new FusionStage();
        f.Push(Ev(SourceNames.Uia, 0, "focus", new RawSubject("Element") { Ref = "e1" }));
        f.Push(Ev(SourceNames.WinEvent, 10, "foreground", new RawSubject("Window") { Ref = "w1" }));
        f.Push(Ev(SourceNames.Uia, 20, "focus", new RawSubject("Element") { Ref = "e1" }));
        Assert.Equal(["focus", "foreground"], f.FlushAll().Select(e => e.Event.Verb));
    }
}
