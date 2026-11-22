using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>
/// A desktop event of a browser window whose title the extension has not reported yet waits for it
/// (<see cref="FusionStage.WaitForTitle"/>). A forced flush — the value window starts or ends, a pause, a resume, the
/// stop — writes such an event with the browser's name as its title, never the raw title (it may be an AI chat's).
/// </summary>
public class TitleWaitTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private const string Secret = "秘密の相談";
    private static readonly RawApp Edge = new(11940, "msedge.exe", Secret + " and 1 more page - Profile 1 - Microsoft​ Edge", "Chromium");

    private static RawEvent Foreground(double s = 0.2) =>
        new(SourceNames.WinEvent, T0.AddSeconds(s), "foreground", new RawSubject("Window") { Ref = "w1", Name = Edge.Title, ClassName = "Chrome_WidgetWin_1" })
        { App = Edge, Payload = new JsonObject { ["kind"] = "Window", ["hwnd"] = "0x17C05B4" } };

    private static RawEvent Focus(double s = 0.3) =>
        new(SourceNames.Uia, T0.AddSeconds(s), "focus", new RawSubject("Element")
        {
            Ref = "e2", TopLevelRef = "w1", ControlType = "Edit", Path = $"/Pane[@Name='{Secret} - Microsoft Edge']/Pane/ToolBar/Edit",
        })
        { App = Edge, Payload = new JsonObject { ["kind"] = "Element", ["frameworkId"] = "Chrome" } };

    [Fact]
    public void FlushAllAndFlushBeforeWriteAWaitingEventWithTheBrowsersName()
    {
        foreach (var forced in new Func<FusionStage, IReadOnlyList<FusedEvent>>[] { f => f.FlushAll(), f => f.FlushBefore(T0.AddSeconds(1), out _) })
        {
            var f = new FusionStage(hold: TimeSpan.FromMilliseconds(1500)) { WaitForTitle = e => e.App?.Exe == "msedge.exe" };
            f.Push(Foreground());
            f.Push(Focus());
            var other = new RawEvent(SourceNames.WinEvent, T0.AddSeconds(0.4), "foreground", new RawSubject("Window") { Ref = "w2", Name = "Book1 - Excel" })
            { App = new RawApp(9920, "EXCEL.EXE", "Book1 - Excel") };
            f.Push(other);
            var outp = forced(f);
            Assert.Equal(3, outp.Count);
            var fg = outp[0].Event;
            Assert.Equal("Microsoft Edge", fg.App!.Title);
            Assert.Equal("Microsoft Edge", fg.Subject.Name);
            Assert.Equal("/Pane/Pane/ToolBar/Edit", outp[1].Event.Subject.Path);
            Assert.Equal("Microsoft Edge", outp[1].Event.App!.Title);
            Assert.Equal("Book1 - Excel", outp[2].Event.App!.Title); // not a browser: as it is
        }
        // nothing waits: the title stays
        var known = new FusionStage { WaitForTitle = _ => false };
        known.Push(Foreground());
        Assert.Equal(Edge.Title, Assert.Single(known.FlushAll()).Event.App!.Title);
        // a title change's new title too
        var t = new FusionStage { WaitForTitle = _ => true };
        t.Push(new RawEvent(SourceNames.WinEvent, T0, "title_change", new RawSubject("Window") { Ref = "w1", Name = Edge.Title }) { App = Edge, After = new RawValue.Label(Edge.Title!) });
        Assert.Equal(new RawValue.Label("Microsoft Edge"), Assert.Single(t.FlushAll()).Event.After);
    }

    /// <summary>A window whose wait ran out (a page the extension never reports) does not wait again for 60 s: an AI
    /// chat opened in it meanwhile is written with the browser's name, never its raw title; a reported title is kept.</summary>
    [Fact]
    public void DuringAWindowsCooldownAnUnreportedTitleIsWrittenAsTheBrowsersName()
    {
        var clock = T0;
        var titles = new Sources.Lineage.AiTabTitles(() => clock);
        titles.NotePage("msedge.exe", "Dashboard");
        var f = new FusionStage(hold: TimeSpan.FromMilliseconds(1500))
        {
            WaitForTitle = e => e.App is { Title: { } t } a && titles.AwaitsTitle(a.Exe, e.Subject.Ref ?? e.Subject.TopLevelRef, t, TimeSpan.FromSeconds(3)),
            UnreportedTitle = e => e.App is { Title: { } t } a && !titles.IsReported(a.Exe, t),
        };
        RawEvent Fg(double s, string title) =>
            new(SourceNames.WinEvent, T0.AddSeconds(s), "foreground", new RawSubject("Window") { Ref = "w1", Name = title }) { App = Edge with { Title = title } };
        List<FusedEvent> At(double s) { clock = T0.AddSeconds(s); return [.. f.FlushExpired(clock)]; }

        // a page the extension never reports: waits 3 s from when the wait was first asked (past the hold, at 2 s),
        // then is written as the browser's name; the window's cooldown starts
        f.Push(Fg(0, "New tab - Microsoft Edge"));
        Assert.Empty(At(1.0));
        Assert.Empty(At(2.0));
        Assert.Empty(At(4.9));
        var first = Assert.Single(At(5.1));
        Assert.Equal("Microsoft Edge", first.Event.App!.Title);
        // within the cooldown an AI chat opens: no wait, and its unreported title is not written
        f.Push(Fg(6, Secret + " - Microsoft Edge"));
        var chat = Assert.Single(At(7.6));
        Assert.Equal("Microsoft Edge", chat.Event.App!.Title);
        Assert.Equal("Microsoft Edge", chat.Event.Subject.Name);
        // a reported title is written as it is, also within the cooldown
        f.Push(Fg(10, "Dashboard - Microsoft Edge"));
        Assert.Equal("Dashboard - Microsoft Edge", Assert.Single(At(11.6)).Event.App!.Title);
    }

    public enum Path { Stop, ValuesOn, ValuesOff, Pause }

    [Theory]
    [InlineData(Path.Stop)]
    [InlineData(Path.ValuesOn)]
    [InlineData(Path.ValuesOff)]
    [InlineData(Path.Pause)]
    public async Task EveryForcedFlushOfThePipelineWritesNoRawTitle(Path path)
    {
        var window = new ValuePermission();
        if (path == Path.ValuesOff) window.Grant(TimeSpan.FromMinutes(10), T0.AddMinutes(-1));
        var now = T0.AddSeconds(0.5);
        var src = new ScriptedSource([Foreground(), Focus()]);
        bool acted = false;
        DateTimeOffset Clock()
        {
            if (!src.Written.IsCompleted) return now;
            now = now.AddMilliseconds(100);
            if (!acted && now >= T0.AddSeconds(1.2))
            {
                acted = true;
                if (path == Path.ValuesOn) window.Grant(TimeSpan.FromMinutes(10), now);
                if (path == Path.ValuesOff) window.End(now);
            }
            return now;
        }
        var sw = new StringWriter();
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            Task until = path switch
            {
                Path.Stop => src.Written,
                Path.ValuesOn => watched.WhenWritten(o => (string?)o["verb"] == "values_on"),
                Path.ValuesOff => watched.WhenWritten(o => (string?)o["verb"] == "values_off"),
                _ => watched.WhenWritten(WatchedSink.State("Paused")),
            };
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, ValuePermission = window, HashKey = new byte[32] },
                Values = window,
                IsPaused = () => path == Path.Pause && acted,
                PausedSince = () => T0.AddSeconds(1),
                WaitForTitle = e => e.App?.Exe == "msedge.exe",
                Clock = path == Path.Pause ? () => { var t = Clock(); if (t >= T0.AddSeconds(1.2)) acted = true; return t; } : Clock,
                Tick = ValueSettleTests.FastTick,
            }, watched).RunUntilAsync(until);
        }
        var text = sw.ToString();
        Assert.DoesNotContain(Secret, text);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
        var fg = lines.Single(o => (string?)o["verb"] == "foreground");
        Assert.Equal("Microsoft Edge", (string?)fg["app"]!["title"]);
        Assert.Contains(lines, o => (string?)o["verb"] == "focus");
    }
}
