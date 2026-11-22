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

        // a field typed in for longer than MaxBurst is written then, but the states in the middle of the typing are not:
        // the cut's after and the next event's before are "not read", the final value is kept
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { MaxBurst = TimeSpan.FromSeconds(2) };
        var outp = new List<FusedEvent>();
        for (int i = 0; i <= 10; i++) outp.AddRange(f.Push(Typed(i * 500, i == 0 ? "" : "t" + (i - 1), "t" + i)));
        outp.AddRange(f.FlushAll());
        Assert.Equal([new RawValue.Plain(""), RawValue.NotReadValue, RawValue.NotReadValue], outp.Select(x => x.Event.Before));
        Assert.Equal([RawValue.NotReadValue, RawValue.NotReadValue, new RawValue.Plain("t10")], outp.Select(x => x.Event.After));
        Assert.Equal(T0.AddMilliseconds(2500), outp[1].Event.Time);
        // the same when the next change is reported before the held burst is written
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(3000)) { MaxBurst = TimeSpan.FromSeconds(1) };
        outp = [];
        for (int i = 0; i <= 3; i++) outp.AddRange(f.Push(Typed(i * 400, i == 0 ? "" : "t" + (i - 1), "t" + i)));
        outp.AddRange(f.FlushAll());
        Assert.Equal([RawValue.NotReadValue, new RawValue.Plain("t3")], outp.Select(x => x.Event.After));
        Assert.Equal(RawValue.NotReadValue, outp[1].Event.Before);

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

        // nor across a lock (the window's end is applied only when the lock is written): the change after it is its own
        // event, dated after the lock — also within the fusion window, and also when the lock is reported late
        bool Locks(RawEvent e) => e.Verb == "session_lock";
        var session = new RawSubject("Session");
        foreach (var (lockAt, afterAt) in new[] { (600, 800), (450, 550) })
            foreach (bool late in new[] { false, true })
            {
                f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500)) { CutsBursts = Locks };
                f.Push(Typed(0, "", "a"));
                f.Push(Typed(400, "a", "ab"));
                if (!late) f.Push(Ev(SourceNames.Session, lockAt, "session_lock", session));
                f.Push(Typed(afterAt, "ab", "abc"));
                if (late) f.Push(Ev(SourceNames.Session, lockAt, "session_lock", session));  // reported after the change that followed it
                var cut = f.FlushAll();
                Assert.Equal(["ab", null, "abc"], cut.Select(x => (x.Event.After as RawValue.Plain)?.Text));
                Assert.Equal(T0.AddMilliseconds(afterAt), cut[2].Event.Time);
            }

        // nor into a pause: what was typed after the pause started is not written
        f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(800, "a", "ab"));
        var kept = Assert.Single(f.FlushBefore(T0.AddMilliseconds(600), out int dropped));
        Assert.Equal((0, new RawValue.Plain("a")), (dropped, kept.Event.After));
    }

    private static RawEvent Input(int ms, string verb, string? keys = null, RawApp? app = null) =>
        Ev(SourceNames.Input, ms, verb, new RawSubject("Element") { Ref = "e18" }, keys == null ? new JsonObject { ["kind"] = "Input" } : new JsonObject { ["kind"] = "Input", ["keys"] = keys })
            with { App = app ?? App };

    /// <summary>A paste (or a click, a shortcut, Enter) between typed changes: the change it caused gets its own event,
    /// so its cause and the lineage of the pasted value stay; typing after the paste is a burst of its own.</summary>
    [Fact]
    public void AnInputThatIsNotTypingEndsATypingBurst()
    {
        foreach (bool late in new[] { false, true })
        {
            var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
            f.Push(Typed(0, "", "a"));
            f.Push(Typed(300, "a", "ab"));
            if (!late) f.Push(Input(500, "paste", "Ctrl+V"));
            f.Push(Typed(505, "ab", "abPASTED"));
            f.Push(Typed(900, "abPASTED", "abPASTEDx"));
            f.Push(Typed(1200, "abPASTEDx", "abPASTEDxy"));
            if (late) f.Push(Input(500, "paste", "Ctrl+V"));   // the hook's paste is attributed 150 ms late
            var outp = f.FlushAll();
            Assert.Equal(["value_change", "paste", "value_change", "value_change"], outp.Select(x => x.Event.Verb));
            Assert.Equal(["ab", "abPASTED", "abPASTEDxy"], outp.Where(x => x.Event.Verb == "value_change").Select(x => ((RawValue.Plain)x.Event.After!).Text));
            Assert.Equal(T0.AddMilliseconds(505), outp[2].Event.Time);
        }
        // typing keys and other processes' inputs do not cut
        var g = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        g.Push(Typed(0, "", "a"));
        g.Push(Input(100, "key"));
        g.Push(Input(200, "click", app: new RawApp(99, "other.exe")));
        g.Push(Typed(500, "a", "ab"));
        Assert.Single(g.FlushAll(), x => x.Event.Verb == "value_change");
        // a click or a shortcut in the same process ends the burst; typing right after it starts a new burst
        g = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        g.Push(Typed(0, "", "a"));
        g.Push(Input(400, "shortcut", "Ctrl+A"));
        g.Push(Typed(450, "a", "x"));
        g.Push(Typed(800, "x", "xy"));
        g.Push(Typed(1100, "xy", "xyz"));
        Assert.Equal(["a", "xyz"], g.FlushAll().Where(x => x.Event.Verb == "value_change").Select(x => ((RawValue.Plain)x.Event.After!).Text));
    }

    [Fact]
    public void APasswordReportMakesTheEventAPasswordValueAndEndsTheBurst()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(Typed(0, "", "a"));
        f.Push(Typed(100, "a", "ab") with { After = new RawValue.Plain("ab", IsPassword: true) });
        f.Push(Typed(200, "ab", "abc"));
        f.Push(Typed(700, "abc", "abcd"));
        var outp = f.FlushAll();
        Assert.Equal(2, outp.Count);                                     // no burst: the window only
        Assert.True(((RawValue.Plain)outp[0].Event.After!).IsPassword);  // sticky
        Assert.True(((RawValue.Plain)outp[0].Event.Before!).IsPassword);   // the value before too
    }

    [Fact]
    public void ALatestReportWithoutTheValueIsNotRead()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        f.Push(Typed(0, "", "s"));
        f.Push(Typed(500, "s", "sa"));
        f.Push(Typed(900, null, "x") with { After = RawValue.NotReadValue });   // the same source could not read it
        Assert.Equal(RawValue.NotReadValue, Assert.Single(f.FlushAll()).Event.After);
    }

    [Fact]
    public void ATypingBurstHoldsLaterEventsAndKeepsItsLatestReadValue()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        var outp = new List<FusedEvent>();
        outp.AddRange(f.Push(Typed(0, "", "s")));
        outp.AddRange(f.Push(Ev(SourceNames.Input, 100, "click", new RawSubject("Element") { Ref = "e2" }) with { App = new RawApp(99, "other.exe") }));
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
