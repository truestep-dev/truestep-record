using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Xunit;

namespace Truestep.Record.Collector.Tests;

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
    public void AProbeClickWithNoTitleDoesNotInheritTheRawDesktopTitle()
    {
        var fusion = new FusionStage();
        var edge = new RawApp(3172, "msedge.exe", "Unreported page - Microsoft Edge");
        var button = new RawSubject("Element") { Ref = "e6", ControlType = "Button" };
        fusion.Push(Ev(SourceNames.Input, 0, "click", button) with { App = edge });
        fusion.Push(Ev(SourceNames.Browser, 100, "click", button) with { App = edge with { Title = null } });
        Assert.Equal("Microsoft Edge", Assert.Single(fusion.FlushAll()).Event.App!.Title);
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

    [Fact]
    public void ADesktopEventWaitsForItsBrowserWindowsTitleAndTheEventsAfterItWithIt()
    {
        bool known = false;
        var f = new FusionStage(hold: TimeSpan.FromMilliseconds(1500)) { WaitForTitle = e => !known && e.App?.Exe == "msedge.exe" };
        var edge = new RawApp(11940, "msedge.exe", "請求書の読み取り and 1 more page - Profile 1 - Microsoft\u200b Edge");
        f.Push(new RawEvent(SourceNames.Uia, T0, "value_change", new RawSubject("Element") { Ref = "e2" }) { App = edge });
        f.Push(Ev(SourceNames.WinEvent, 100, "foreground", new RawSubject("Window") { Ref = "w1" }));
        Assert.Empty(f.FlushExpired(T0.AddMilliseconds(2000))); // past the hold, the title is not reported yet
        known = true;                                           // the extension's report arrived
        Assert.Equal(["value_change", "foreground"], f.FlushExpired(T0.AddMilliseconds(2100)).Select(x => x.Event.Verb));
        // never longer than TitleWait
        known = false;
        f.Push(new RawEvent(SourceNames.Uia, T0.AddSeconds(10), "focus", new RawSubject("Element") { Ref = "e3" }) { App = edge });
        Assert.Empty(f.FlushExpired(T0.AddSeconds(15)));
        Assert.Single(f.FlushExpired(T0.AddSeconds(16.1)));
    }
}
