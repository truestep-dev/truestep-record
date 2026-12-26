using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Xunit;

namespace Truestep.Record.Collector.Tests;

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

    private sealed class Catalog(Dictionary<string, ElementDescription> map) : IElementCatalog
    {
        public ElementDescription? Describe(string localRef) => map.GetValueOrDefault(localRef);
    }

    /// <summary>Runs the pipeline over <paramref name="events"/> with the extension connected, the titles it reported in
    /// <paramref name="titles"/>, until the source is written and then stopped (the stop flushes what is held and saves the
    /// element table). Returns the written lines and the saved element entries.</summary>
    private static async Task<(string text, List<JsonObject> lines, List<Truestep.Record.Schema.ElementEntry> table)> Run(
        List<RawEvent> events, Sources.Lineage.AiTabTitles titles, Func<DateTimeOffset> clock, IElementCatalog? catalog = null,
        Func<RawEvent, bool>? waitForTitle = null, Func<Task, WatchedSink, Task>? until = null,
        Func<string, int, TimeSpan, DateTimeOffset?, bool>? connected = null)
    {
        var saved = new List<Truestep.Record.Schema.ElementEntry>();
        var sw = new StringWriter();
        var src = new ScriptedSource(events);
        using (var jsonl = new JsonlWriter(sw))
        {
            var watched = new WatchedSink(jsonl);
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = "rec-test",
                Privacy = new PrivacyOptions
                {
                    AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, HashKey = new byte[32], AiTabTitles = titles,
                    BrowserConnected = connected ?? ((exe, _, _, _) => exe == "msedge.exe"),
                },
                Elements = catalog,
                SaveElements = catalog == null ? null : t => saved.AddRange(t.elements),
                WaitForTitle = waitForTitle,
                Clock = clock,
                Tick = ValueSettleTests.FastTick,
            }, watched).RunUntilAsync(until?.Invoke(src.Written, watched) ?? src.Written);
        }
        var text = sw.ToString();
        return (text, text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList(), saved);
    }

    private static RawEvent Fg(double s, string title) =>
        new(SourceNames.WinEvent, T0.AddSeconds(s), "foreground", new RawSubject("Window") { Ref = "w1", Name = title, ClassName = "Chrome_WidgetWin_1" })
        { App = Edge with { Title = title }, Payload = new JsonObject { ["kind"] = "Window", ["hwnd"] = "0x17C05B4" } };

    [Fact]
    public async Task AnEvictedAiTitleUsesTheBrowserNameUntilReportedAgain()
    {
        var titles = new Sources.Lineage.AiTabTitles(() => T0);
        titles.Add("msedge.exe", Secret, "ChatGPT");
        for (int i = 1; i <= 200; i++) titles.Add("msedge.exe", $"Conversation {i}", "ChatGPT");
        var e = Fg(0, Secret + " - Microsoft Edge");

        var (text, lines, _) = await Run([e], titles, () => T0);
        Assert.DoesNotContain(Secret, text);
        var foreground = Assert.Single(lines, o => (string?)o["verb"] == "foreground");
        Assert.Equal("Microsoft Edge", (string?)foreground["app"]!["title"]);
        Assert.Equal("Microsoft Edge", (string?)foreground["subject"]!["name"]);

        titles.Add("msedge.exe", Secret, "ChatGPT");
        var (_, reportedLines, _) = await Run([e], titles, () => T0);
        Assert.Equal("ChatGPT", (string?)Assert.Single(reportedLines, o => (string?)o["verb"] == "foreground")["app"]!["title"]);
    }

    [Theory]
    [InlineData("brave.exe", "Brave", 42)]
    [InlineData("vivaldi.exe", "Vivaldi", 0)]
    [InlineData("opera.exe", "Opera", 0)]
    [InlineData("msedge.exe", "Microsoft Edge", 42)]
    public async Task BrowserTitlesUseTheExtensionStore(string exe, string browserName, int pid)
    {
        var titles = new Sources.Lineage.AiTabTitles(() => T0, clientExe: p => p == 42 ? "chrome.exe" : null);
        titles.NotePage("chrome.exe", "Dashboard");
        titles.Add("chrome.exe", Secret, "ChatGPT");
        RawEvent Window(double time, string title)
        {
            var e = Fg(time, title);
            return e with { App = e.App! with { Exe = exe, Pid = pid } };
        }

        var dashboard = "Dashboard - " + browserName;
        var (text, lines, _) = await Run([Window(0, dashboard), Window(1, Secret + " - " + browserName)], titles, () => T0,
            waitForTitle: e => titles.AwaitsTitle(e.App!.Exe, e.Subject.Ref, e.App.Title, TimeSpan.FromSeconds(3), e.App.Pid),
            connected: (_, _, _, _) => true);
        Assert.DoesNotContain(Secret, text);
        Assert.Equal([dashboard, "ChatGPT"], lines.Where(WatchedSink.Verb("foreground")).Select(o => (string?)o["app"]!["title"]));
    }

    /// <summary>A window whose wait ran out (a page the extension never reports) does not wait again for 60 s: an AI
    /// chat opened in it meanwhile is written with the browser's name, never its raw title; a reported title is kept.</summary>
    [Fact]
    public async Task DuringAWindowsCooldownAnUnreportedTitleIsWrittenAsTheBrowsersName()
    {
        var now = T0;
        var titles = new Sources.Lineage.AiTabTitles(() => now);
        titles.NotePage("msedge.exe", "Dashboard");
        DateTimeOffset Clock() { now = now.AddMilliseconds(100); return now; }
        var (text, lines, _) = await Run(
            [Fg(0, "New tab - Microsoft Edge"), Fg(5, Secret + " - Microsoft Edge"), Fg(10, "Dashboard - Microsoft Edge")], titles, Clock,
            waitForTitle: e => e.App is { Title: { } t } a && titles.AwaitsTitle(a.Exe, e.Subject.Ref, t, TimeSpan.FromSeconds(3)),
            until: (_, w) => w.WhenWritten(o => (string?)o["verb"] == "foreground" && ((string?)o["app"]!["title"])!.StartsWith("Dashboard", StringComparison.Ordinal)));
        Assert.DoesNotContain(Secret, text);
        Assert.Equal(["Microsoft Edge", "Microsoft Edge", "Dashboard - Microsoft Edge"],
            lines.Where(o => (string?)o["verb"] == "foreground").Select(o => (string?)o["app"]!["title"]));
    }

    /// <summary>An event without a path gets its path from the catalog after fusion (WithKnownPath): the browser's root
    /// pane named after an unreported page is the browser's name there too, and in the element table — the window's
    /// title and the path steps; a reported title stays (an AI chat's is the site's name).</summary>
    [Fact]
    public async Task TheCatalogsPathAndTheElementTableNameNoUnreportedTitle()
    {
        var now = T0;
        var titles = new Sources.Lineage.AiTabTitles(() => now);
        titles.NotePage("msedge.exe", "受注一覧");
        titles.Add("msedge.exe", "請求書の読み取り", "ChatGPT");
        DateTimeOffset Clock() { now = now.AddMilliseconds(100); return now; }
        ElementDescription Web(string page) => new(null, null, "Edit", null, "Chrome",
            [new PathStepInfo("Pane", Name: page + " - Microsoft Edge"), new PathStepInfo("TabItem", Name: page), new PathStepInfo("Edit")],
            "msedge.exe", "Chrome_WidgetWin_1", page + " and 1 more page - Profile 1 - Microsoft\u200b Edge");
        var catalog = new Catalog(new() { ["e5"] = Web(Secret), ["e6"] = Web("受注一覧"), ["e7"] = Web("請求書の読み取り") });
        RawEvent Focus(string r, double s) =>
            new(SourceNames.Uia, T0.AddSeconds(s), "focus", new RawSubject("Element") { Ref = r, TopLevelRef = "w1", ControlType = "Edit" })
            { App = Edge with { Title = "受注一覧 - Microsoft Edge" }, Payload = new JsonObject { ["kind"] = "Element", ["frameworkId"] = "Chrome" } };
        var (text, lines, table) = await Run([Focus("e5", 0.1), Focus("e6", 0.2), Focus("e7", 0.3)], titles, Clock, catalog);
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain("請求書の読み取り", text);
        var paths = lines.Where(o => (string?)o["verb"] == "focus").Select(o => (string?)o["subject"]!["path"]).ToList();
        Assert.Equal("/Pane[@Name='Microsoft Edge']/TabItem[@Name='Microsoft Edge']/Edit", paths[0]);
        Assert.Equal("/Pane[@Name='受注一覧 - Microsoft Edge']/TabItem[@Name='受注一覧']/Edit", paths[1]);
        Assert.Equal("/Pane[@Name='ChatGPT - Microsoft Edge']/TabItem[@Name='ChatGPT']/Edit", paths[2]);
        var json = string.Join("\n", table.Select(e => Truestep.Record.Schema.Json.serialize(e)));
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("請求書の読み取り", json);
        var e5 = table.Single(e => e.@ref == "e5");
        Assert.Equal("Microsoft Edge", e5.descriptor.topLevel.title.Value);
        Assert.Equal("Microsoft Edge", e5.descriptor.path.Value.Head.name.Value);
        Assert.Equal("受注一覧 and 1 more page - Profile 1 - Microsoft\u200b Edge", table.Single(e => e.@ref == "e6").descriptor.topLevel.title.Value);
        Assert.StartsWith("ChatGPT", table.Single(e => e.@ref == "e7").descriptor.topLevel.title.Value);
    }

    [Theory]
    [InlineData("Unreported page", "Chrome_WidgetWin_1", "Microsoft Edge")]
    [InlineData("Save As", "#32770", "Save As")]
    [InlineData("Open", "#32770", "Open")]
    [InlineData("Picture in picture", "Chrome_WidgetWin_1", "Picture in picture")]
    public async Task BrowserWindowCaptionsAreFilteredInTheElementTable(string caption, string className, string expected)
    {
        var catalog = new Catalog(new()
        {
            ["e5"] = new(null, caption, "Window", className, "Chrome", [], "msedge.exe", className, caption),
        });
        var e = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e5", ControlType = "Window" })
        {
            App = Edge with { Title = caption },
        };
        var (_, _, table) = await Run([e], new(), () => T0, catalog);
        var description = Assert.Single(table, e => e.@ref == "e5").descriptor;
        Assert.Equal(expected, description.name.Value);
        Assert.Equal(expected, description.topLevel.title.Value);
    }

    [Theory]
    [InlineData("Unreported page", "Chrome_WidgetWin_2", "Microsoft Edge")]
    [InlineData("Unreported page - Microsoft Edge", "#32770", "Microsoft Edge")]
    [InlineData("Save As", "NUIDialog", "Save As")]
    [InlineData("Picture in picture", "Chrome_WidgetWin_2", "Picture in picture")]
    [InlineData("Picture window", "PictureInPicture", "Picture window")]
    public async Task NestedBrowserWindowCaptionsAreFilteredInTheElementTable(string caption, string className, string expected)
    {
        var catalog = new Catalog(new()
        {
            ["e5"] = new(null, caption, "Window", className, "Chrome", [new PathStepInfo("Pane")],
                "msedge.exe", "Chrome_WidgetWin_1", "Parent"),
        });
        var e = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e5", ControlType = "Window" }) { App = Edge };

        var (_, _, table) = await Run([e], new(), () => T0, catalog);
        Assert.Equal(expected, Assert.Single(table, row => row.@ref == "e5").descriptor.name.Value);
    }

    [Fact]
    public async Task AForcedFlushDropsTheRootNameFromAPathFilledAfterFusion()
    {
        var catalog = new Catalog(new()
        {
            ["e5"] = new(null, null, "Edit", null, "Chrome",
                [new PathStepInfo("Window", Name: Secret), new PathStepInfo("Edit")],
                "msedge.exe", null, Secret),
        });
        var e = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e5", ControlType = "Edit" })
        {
            App = Edge with { Title = Secret },
        };
        var (text, lines, _) = await Run([e], new(), () => T0, catalog, waitForTitle: _ => true);
        Assert.DoesNotContain(Secret, text);
        var focus = Assert.Single(lines, o => WatchedSink.Verb("focus")(o));
        Assert.Equal("/Window/Edit", (string?)focus["subject"]!["path"]);
    }

    [Fact]
    public async Task HeldBrowserEventsAreScrubbedAfterDisconnect()
    {
        long elapsedMs = 0;
        DateTimeOffset Clock() => T0.AddMilliseconds(Interlocked.Read(ref elapsedMs));
        var titles = new Sources.Lineage.AiTabTitles(Clock);
        titles.Add("msedge.exe", Secret, "ChatGPT");
        var foreground = WatchedSink.Verb("foreground");
        const string unreported = "Unreported page";
        var (text, lines, _) = await Run(
            [Fg(0, Secret + " - Microsoft Edge"), Fg(0.4, unreported)], titles, Clock,
            connected: (exe, _, grace, at) => exe == "msedge.exe" && (at ?? Clock()) - T0 <= grace,
            until: async (written, sink) =>
            {
                await written.WaitAsync(TimeSpan.FromSeconds(10));
                await sink.AfterTicks(2).WaitAsync(TimeSpan.FromSeconds(10));
                var released = sink.WhenWritten(foreground, 2);
                Assert.False(released.IsCompleted);
                // Disconnect at T0 and release the held events after the grace period ends.
                Interlocked.Exchange(ref elapsedMs, 11_000);
                await released.WaitAsync(TimeSpan.FromSeconds(10));
            });
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(unreported, text);
        Assert.Equal(["ChatGPT", "Microsoft Edge"], lines.Where(foreground).Select(o => (string?)o["app"]!["title"]));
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
