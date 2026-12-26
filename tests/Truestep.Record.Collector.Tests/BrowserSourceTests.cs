using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Browser;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class BrowserEventMapTests
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 10, TimeSpan.FromHours(9));
    internal static readonly BrowserClient Edge = new("msedge.exe", 4242);
    internal static readonly DomainList Domains = new(["orders.example.com"]);

    internal static double Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();

    internal static JsonObject Click(string verb = "click", double? t = null, string url = "https://orders.example.com/orders/48213?draft=1", long key = 7) => new()
    {
        ["verb"] = verb, ["t"] = t ?? Ms(Now.AddMilliseconds(-200)), ["doc"] = "d1", ["tab"] = 12, ["frame"] = 0, ["url"] = url,
        ["title"] = "受注 48213 - 受注管理",
        ["el"] = new JsonObject
        {
            ["key"] = key, ["role"] = "button", ["tag"] = "button", ["name"] = "請求書発行", ["nameSource"] = "label", ["id"] = "issue",
            ["path"] = new JsonArray(new JsonObject { ["role"] = "main" }, new JsonObject { ["role"] = "form", ["name"] = "Invoice", ["nameSource"] = "label" }),
        },
    };

    private static BrowserEventMap Map(RefRegistry? refs = null) => new(refs ?? new RefRegistry(), Domains, () => Now);

    [Fact]
    public void AClickBecomesAnElementEventWithPathAndPage()
    {
        var refs = new RefRegistry();
        var e = Map(refs).Map(Click(), Edge)!;
        Assert.Equal(SourceNames.Browser, e.Source);
        Assert.Equal("click", e.Verb);
        Assert.True(e.IsCause);
        Assert.Equal(Now.AddMilliseconds(-200), e.Time);
        Assert.Equal(Now.Offset, e.Time.Offset);
        Assert.Equal(new RawApp(4242, "msedge.exe", "受注 48213 - 受注管理", "Chromium"), e.App);
        var s = e.Subject;
        Assert.Equal("Element", s.Kind);
        Assert.StartsWith("e", s.Ref);
        Assert.Equal("t1", s.TopLevelRef);
        Assert.Equal("Button", s.ControlType);
        Assert.Equal("請求書発行", s.Name);
        Assert.Equal("issue", s.AutomationId);
        Assert.Equal("/Group/Group[@Name='Invoice']/Button[@AutomationId='issue']", s.Path);
        Assert.Equal("https://orders.example.com/orders/:id", s.Url);
        Assert.Equal("Input", e.Payload!["kind"]!.GetValue<string>());
        // the element table knows the ref
        var d = refs.Describe(s.Ref!)!;
        Assert.Equal("DOM", d.FrameworkId);
        Assert.Equal("msedge.exe", d.TopLevelExe);
        Assert.Equal(3, d.Path!.Count);
        // same element, same ref; another page element, another ref; same tab, same tab ref
        var m = Map(refs);
        Assert.Equal(m.Map(Click(), Edge)!.Subject.Ref, m.Map(Click(), Edge)!.Subject.Ref);
        Assert.NotEqual(m.Map(Click(), Edge)!.Subject.Ref, m.Map(Click(key: 8), Edge)!.Subject.Ref);
    }

    [Fact]
    public void DataNamedRolesLoseTheirNamesOutsideTheValueWindow()
    {
        JsonObject LinkClick()
        {
            var c = Click();
            c["el"]!["role"] = "link";
            c["el"]!["name"] = "Yamada Taro";
            c["el"]!["path"] = new JsonArray(new JsonObject { ["role"] = "row", ["name"] = "ACME" });
            return c;
        }
        var refs = new RefRegistry();
        var outside = new BrowserEventMap(refs, Domains, () => Now).Map(LinkClick(), Edge)!;
        Assert.Null(outside.Subject.Name);
        Assert.DoesNotContain("Yamada", outside.Subject.Path);
        Assert.DoesNotContain("ACME", outside.Subject.Path);
        Assert.Null(refs.Describe(outside.Subject.Ref!)!.Name); // nor in the element table
        Assert.Equal("請求書発行", new BrowserEventMap(refs, Domains, () => Now).Map(Click(), Edge)!.Subject.Name); // a button keeps its caption

        var window = new ValuePermission();
        window.Grant(TimeSpan.FromMinutes(5), Now.AddMinutes(-1));
        var inside = new BrowserEventMap(new RefRegistry(), Domains, () => Now, window).Map(LinkClick(), Edge)!;
        Assert.Equal("Yamada Taro", inside.Subject.Name);
        Assert.True(inside.Subject.HasContentNames);                    // and the label-only subject travels with it
        Assert.Null(inside.Subject.LabelOnlyName);
        Assert.DoesNotContain("ACME", inside.Subject.LabelOnlyPath);
        Assert.False(new BrowserEventMap(new RefRegistry(), Domains, () => Now, window).Map(Click(), Edge)!.Subject.HasContentNames); // a caption is no content
        // a browser on the value deny list: no content names even in the window
        var denied = new BrowserEventMap(new RefRegistry(), Domains, () => Now, window, new HashSet<string>(["MSEDGE.EXE"], StringComparer.OrdinalIgnoreCase))
            .Map(LinkClick(), Edge)!;
        Assert.Null(denied.Subject.Name);
        Assert.DoesNotContain("ACME", denied.Subject.Path);
    }

    [Theory]
    [InlineData("label", false, "Order")]    // UI text: kept
    [InlineData("content", false, null)]     // page data outside the window: dropped, whatever the role
    [InlineData(null, false, null)]          // no source: treated as page data
    [InlineData("content", true, "Order")]   // inside the window: kept
    public void ContentSourcedNamesAreDroppedOutsideTheValueWindow(string? source, bool inWindow, string? expected)
    {
        var c = Click();
        c["el"]!["name"] = "Order";
        if (source == null) c["el"]!.AsObject().Remove("nameSource");
        else c["el"]!["nameSource"] = source;
        var window = new ValuePermission();
        if (inWindow) window.Grant(TimeSpan.FromMinutes(5), Now.AddMinutes(-1));
        var e = new BrowserEventMap(new RefRegistry(), Domains, () => Now, window).Map(c, Edge)!;
        Assert.Equal(expected, e.Subject.Name);
    }

    [Fact]
    public void TheDataNamedRolesAreTheExtensionsOnes()
    {
        var ts = File.ReadAllText(Path.Combine(Repo.Root, "browser-extension", "src", "describe.ts"));
        var line = ts.Split('\n').Single(l => l.StartsWith("const NAME_FROM_CONTENT_IN_VALUE_WINDOW", StringComparison.Ordinal));
        var words = System.Text.RegularExpressions.Regex.Matches(line, "'([a-z]+)'").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Equal(BrowserEventMap.ContentNamedRoles.Order(), words.Order());
    }

    [Fact]
    public void WhatTheRecorderDidNotAllowIsRejected()
    {
        var m = Map();
        Assert.Null(m.Map(Click(url: "https://evil.example/orders"), Edge));
        Assert.Null(m.Map(Click(url: "file:///C:/a.html"), Edge));
        Assert.Null(m.Map(Click(verb: "type_text"), Edge));
        var noTab = Click();
        noTab.Remove("tab");
        Assert.Null(m.Map(noTab, Edge));
        var noEl = Click();
        noEl.Remove("el");
        Assert.Null(m.Map(noEl, Edge));
        Assert.Equal(5, m.Rejected);
    }

    [Fact]
    public void PageTimesAreClamped()
    {
        Assert.Equal((Now, false), BrowserEventMap.TimeOf(JsonValue.Create(Ms(Now.AddSeconds(5))), Now));   // future
        Assert.Equal((Now, true), BrowserEventMap.TimeOf(JsonValue.Create(Ms(Now.AddSeconds(-30))), Now));  // stale
        Assert.Equal((Now, true), BrowserEventMap.TimeOf(JsonValue.Create("x"), Now));
        var e = Map().Map(Click(t: Ms(Now.AddMinutes(-5))), Edge)!;
        Assert.Equal("browser_clock", e.PartialReason);
    }

    [Fact]
    public void ValuesAreDomTextOnlyWhenSentAndNeverForSensitiveFields()
    {
        var m = Map();
        JsonObject Change(string? value, bool sensitive)
        {
            var c = Click("value_change");
            c["el"]!["role"] = "textbox";
            if (sensitive) c["el"]!["sensitive"] = true;
            if (value != null) c["value"] = value;
            return c;
        }
        Assert.Equal(new RawValue.Plain("ACME"), m.Map(Change("ACME", false), Edge)!.After);
        Assert.Equal(RawValue.EmptyValue, m.Map(Change("", false), Edge)!.After);
        Assert.Equal(RawValue.NotReadValue, m.Map(Change(null, false), Edge)!.After);
        Assert.Equal(RawValue.NotReadValue, m.Map(Change("hunter2", true), Edge)!.After);

        var invalid = Click("itemstatus_change");
        invalid["state"] = "invalid";
        Assert.Equal(new RawValue.Label("invalid"), m.Map(invalid, Edge)!.After);
        invalid["text"] = "Amount must be greater than 0";
        Assert.Equal(new RawValue.Plain("Amount must be greater than 0"), m.Map(invalid, Edge)!.After);
        invalid["state"] = "";
        Assert.Equal(RawValue.EmptyValue, m.Map(invalid, Edge)!.After);

        var alert = Click("alert_show");
        alert["role"] = "alert";
        var a = m.Map(alert, Edge)!;
        Assert.Equal(RawValue.NotReadValue, a.After);
        Assert.Equal("alert", a.Payload!["property"]!.GetValue<string>());

        var toggle = Click("toggle_change");
        toggle["state"] = "on";
        Assert.Equal(new RawValue.Label("on"), m.Map(toggle, Edge)!.After);
    }

    [Fact]
    public void JsDialogsGetADialogRefUntilClosed()
    {
        var m = Map();
        JsonObject Dialog(string verb, JsonObject d) => new()
        {
            ["verb"] = verb, ["t"] = Ms(Now), ["tab"] = 12, ["url"] = "https://orders.example.com/x", ["dialog"] = d,
        };
        var open = m.Map(Dialog("dialog_open", new JsonObject { ["type"] = "confirm", ["message"] = "Delete?" }), Edge)!;
        var close = m.Map(Dialog("dialog_close", new JsonObject { ["type"] = "confirm", ["result"] = false }), Edge)!;
        var again = m.Map(Dialog("dialog_open", new JsonObject { ["type"] = "alert" }), Edge)!;
        Assert.Equal("Dialog", open.Subject.Kind);
        Assert.StartsWith("d", open.Subject.Ref);
        Assert.Equal(open.Subject.Ref, close.Subject.Ref);
        Assert.NotEqual(open.Subject.Ref, again.Subject.Ref);
        Assert.Equal(new RawValue.Plain("Delete?"), open.After);
        Assert.Equal(new RawValue.Label("Cancel"), close.After);
        Assert.Equal(["OK", "Cancel"], open.Payload!["buttons"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Null(m.Map(Dialog("dialog_open", new JsonObject { ["type"] = "beforeunload" }), Edge));
    }

    [Theory]
    [InlineData("button", "Button")]
    [InlineData("textbox", "Edit")]
    [InlineData("link", "Hyperlink")]
    [InlineData("main", "Group")]
    [InlineData("row", "DataItem")]
    [InlineData("bogus", "Custom")]
    [InlineData(null, "Custom")]
    public void RolesMapToTheControlTypesChromiumExposes(string? role, string controlType) =>
        Assert.Equal(controlType, BrowserEventMap.ControlTypeOf(role));
}

public class BrowserPrivacyTests
{
    private static readonly DateTimeOffset T = BrowserEventMapTests.Now;

    private static PrivacyFilter Filter(IValuePermission? values = null, params string[] apps) => new(new PrivacyOptions
    {
        AllowedApps = new(apps, StringComparer.OrdinalIgnoreCase),
        AllowedDomains = BrowserEventMapTests.Domains,
        ValuePermission = values,
        HashKey = new byte[32],
    });

    private static RawEvent Ev(string url = "https://orders.example.com/orders/48213?q=1", RawValue? after = null, string exe = "msedge.exe") =>
        new(SourceNames.Browser, T, "alert_show", new RawSubject("Element") { Ref = "e1", Name = "bob@example.com", Url = url })
        { App = new RawApp(1, exe, "Order 0312345678"), After = after };

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    [Fact]
    public void BrowserEventsAreGatedByDomainsNotByApplications()
    {
        var p = Filter(); // msedge.exe is not in --allow: the domain decides
        var ok = p.Apply(F(Ev()))!.Event;
        Assert.Equal("https://orders.example.com/orders/:id", ok.Subject.Url);
        Assert.Equal("[email]", ok.Subject.Name);
        Assert.Equal("Order [number]", ok.App!.Title);
        Assert.Null(p.Apply(F(Ev(url: "https://evil.example/"))));
        Assert.Null(p.Apply(F(Ev() with { Subject = new RawSubject("Element") })));
        var denied = new PrivacyFilter(new PrivacyOptions { AllowedDomains = BrowserEventMapTests.Domains, DeniedApps = new(StringComparer.OrdinalIgnoreCase) { "msedge.exe" } });
        Assert.Null(denied.Apply(F(Ev())));
    }

    [Fact]
    public void PageTextIsKeptOnlyInsideTheValueWindow()
    {
        var text = new RawValue.Plain("請求書を発行できません 0312345678");
        Assert.Equal(RawValue.NotReadValue, Filter().Apply(F(Ev(after: text)))!.Event.After);

        var window = new ValuePermission();
        window.Grant(TimeSpan.FromMinutes(5), T.AddMinutes(-1));
        // the value rule: order and phone numbers stay; e-mail addresses, cards and My Numbers are masked
        Assert.Equal(new RawValue.Plain("請求書を発行できません 0312345678"), Filter(window).Apply(F(Ev(after: text)))!.Event.After);
        Assert.Equal(new RawValue.Plain("card [card] mail [email]"), Filter(window).Apply(F(Ev(after: new RawValue.Plain("card 4111 1111 1111 1111 mail a@b.example"))))!.Event.After);
        // text that arrives for an event outside the window is dropped (event time decides)
        Assert.Equal(RawValue.NotReadValue, Filter(window).Apply(F(Ev(after: text) with { Time = T.AddMinutes(10) }))!.Event.After);
        window.End(T.AddSeconds(-1));
        Assert.Equal(RawValue.NotReadValue, Filter(window).Apply(F(Ev(after: text)))!.Event.After);
        // never for sensitive fields, never even a masked length
        window.Grant(TimeSpan.FromMinutes(5), T.AddMinutes(-1));
        Assert.Equal(RawValue.NotReadValue, Filter(window).Apply(F(Ev(after: new RawValue.Plain("hunter2", IsPassword: true))))!.Event.After);
        // fixed words are labels
        Assert.Equal(new RawValue.Label("invalid"), Filter().Apply(F(Ev(after: new RawValue.Label("invalid"))))!.Event.After);
    }

    [Fact]
    public void TheValuePermissionWindow()
    {
        var w = new ValuePermission();
        int changed = 0;
        w.Changed += (_, _) => changed++;
        Assert.False(w.IsActive(T));
        Assert.Null(w.ExpiresAt);
        w.Grant(TimeSpan.FromMinutes(15), T);
        Assert.True(w.IsActive(T.AddMinutes(14)));
        Assert.False(w.IsActive(T.AddMinutes(15)));
        Assert.False(w.IsActive(T.AddSeconds(-1)));
        Assert.Equal(T.AddMinutes(15), w.ExpiresAt);
        w.End(T.AddMinutes(1));
        Assert.False(w.IsActive(T.AddMinutes(2)));
        Assert.Equal(2, changed);
    }
}

public class BrowserFusionTests
{
    private static readonly DateTimeOffset T = BrowserEventMapTests.Now;
    private static readonly RawApp Edge = new(4242, "msedge.exe", "受注 - Microsoft Edge");

    private static RawEvent HookClick(DateTimeOffset t, int pid = 4242) =>
        new(SourceNames.Input, t, "click", new RawSubject("Element") { Ref = "e3", Name = "請求書発行", ControlType = "Button" })
        { App = Edge with { Pid = pid }, AlsoFrom = [SourceNames.Uia] };

    private static RawEvent PageClick(DateTimeOffset t) =>
        new(SourceNames.Browser, t, "click", new RawSubject("Element") { Ref = "e9", TopLevelRef = "t1", Name = "請求書発行", ControlType = "Button", Url = "https://orders.example.com/orders/:id", Path = "/Button[@Name='請求書発行']" })
        { App = new RawApp(4242, "msedge.exe", "受注", "Chromium"), Payload = new JsonObject { ["kind"] = "Input" } };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheHookAndThePageReportOneClick(bool hookFirst)
    {
        var f = new FusionStage();
        var hook = HookClick(T);
        var page = PageClick(T.AddMilliseconds(40));
        if (hookFirst) { f.Push(hook); f.Push(page); }
        else { f.Push(page); f.Push(hook); }
        var all = f.FlushAll();
        var e = Assert.Single(all);
        Assert.Equal([SourceNames.Uia, SourceNames.Browser, SourceNames.Input], e.Sources);
        Assert.Equal("e9", e.Event.Subject.Ref);                 // the page's element
        Assert.Contains("e3", e.Event.Subject.AncestorRefs);     // the UIA ref stays an alias (sameElement for its invoke)
        Assert.Equal("t1", e.Event.Subject.TopLevelRef);
        Assert.Equal(T, e.Event.Time);                           // the hook's time
        Assert.Equal("受注", e.Event.App!.Title);
        Assert.Equal(1, e.Count);
    }

    [Fact]
    public void OtherClicksStaySeparate()
    {
        var f = new FusionStage();
        var out_ = new List<FusedEvent>();
        out_.AddRange(f.Push(HookClick(T)));
        out_.AddRange(f.Push(HookClick(T.AddMilliseconds(100))));          // two hook clicks: two clicks
        out_.AddRange(f.Push(PageClick(T.AddMilliseconds(50))));            // fuses with one of them
        out_.AddRange(f.Push(PageClick(T.AddMilliseconds(120))));           // fuses with the other
        out_.AddRange(f.Push(PageClick(T.AddMilliseconds(150))));           // a third page click: alone
        out_.AddRange(f.Push(HookClick(T.AddMilliseconds(160), pid: 1)));   // another process: alone
        out_.AddRange(f.Push(PageClick(T.AddSeconds(2))));                  // too late: alone
        out_.AddRange(f.FlushAll());
        Assert.Equal(5, out_.Count);
        Assert.Equal(2, out_.Count(e => e.Sources.Contains(SourceNames.Input) && e.Sources.Contains(SourceNames.Browser)));
    }

    private static List<FusedEvent> Run(params RawEvent[] events)
    {
        var f = new FusionStage();
        var all = events.SelectMany(f.Push).ToList();
        all.AddRange(f.FlushAll());
        return all;
    }

    [Fact]
    public void ADoubleClickIsTwoInputsNotFour()
    {
        // hook: click, double_click; page: click (detail 1), double_click (detail 2)
        var all = Run(HookClick(T), HookClick(T.AddMilliseconds(180)) with { Verb = "double_click" },
            PageClick(T.AddMilliseconds(2)), PageClick(T.AddMilliseconds(181)) with { Verb = "double_click" });
        Assert.Equal(["click", "double_click"], all.Select(e => e.Event.Verb));
        Assert.All(all, e => Assert.Contains(SourceNames.Browser, e.Sources));
    }

    [Fact]
    public void WhenTheSidesClassifyAPressDifferentlyTheHookWins()
    {
        var all = Run(HookClick(T), HookClick(T.AddMilliseconds(180)) with { Verb = "double_click" },
            PageClick(T.AddMilliseconds(2)), PageClick(T.AddMilliseconds(181)));
        Assert.Equal(["click", "double_click"], all.Select(e => e.Event.Verb));
        Assert.Equal(2, all.Count(e => e.Sources.Contains(SourceNames.Browser)));
    }

    [Fact]
    public void BatchedPageClicksPairWithTheClosestHookClick()
    {
        // two quick clicks on different elements; the page's reports arrive together, 250 ms later
        var first = HookClick(T);
        var second = HookClick(T.AddMilliseconds(200)) with { Subject = new RawSubject("Element") { Ref = "e7" } };
        var pageFirst = PageClick(T.AddMilliseconds(5));
        var pageSecond = PageClick(T.AddMilliseconds(205)) with { Subject = pageFirst.Subject with { Ref = "e10", Name = "保存" } };
        var all = Run(first, second, pageFirst, pageSecond);
        Assert.Equal(2, all.Count);
        Assert.Equal("e9", all[0].Event.Subject.Ref);
        Assert.Contains("e3", all[0].Event.Subject.AncestorRefs);
        Assert.Equal("e10", all[1].Event.Subject.Ref);
        Assert.Contains("e7", all[1].Event.Subject.AncestorRefs);
    }

    [Fact]
    public void AHookClickInABrowserWithAHostWaitsForALatePageReport()
    {
        // the page's click arrives 2.4 s after the hook's (beyond the 1.5 s hold): with a connected host it still fuses,
        // and the events after the click wait for it (written in event-time order)
        List<FusedEvent> Run(bool waitForPage)
        {
            var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500))
            {
                WaitForPage = waitForPage ? e => e.App?.Pid == 4242 : null,
            };
            var output = new List<FusedEvent>();
            output.AddRange(f.Push(HookClick(T)));
            output.AddRange(f.Push(new RawEvent(SourceNames.WinEvent, T.AddMilliseconds(500), "title_change", new RawSubject("Window") { Ref = "w1" }) { App = Edge }));
            output.AddRange(f.FlushExpired(T.AddMilliseconds(2400)));
            output.AddRange(f.Push(PageClick(T.AddMilliseconds(20)) with { Time = T.AddMilliseconds(20) }));
            output.AddRange(f.FlushExpired(T.AddSeconds(5)));
            output.AddRange(f.FlushAll());
            return output;
        }
        var waited = Run(true);
        Assert.Equal(["click", "title_change"], waited.Select(e => e.Event.Verb));
        Assert.Contains(SourceNames.Browser, waited[0].Sources);
        var notWaited = Run(false);
        Assert.Equal(3, notWaited.Count); // the hook click went out alone at 1.5 s
    }

    [Fact]
    public void TheUiaInvokeOfTheFusedClickIsSameElement()
    {
        var f = new FusionStage();
        f.Push(HookClick(T));
        f.Push(PageClick(T.AddMilliseconds(30)));
        f.Push(new RawEvent(SourceNames.Uia, T.AddMilliseconds(60), "invoke", new RawSubject("Element") { Ref = "e3" }) { App = Edge });
        var enc = new EventEncoder("rec-x");
        var lines = f.FlushAll().Select(enc.Encode).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(1, lines[1]["causedBy"]!.GetValue<long>());
        Assert.Equal("sameElement", lines[1]["causeConfidence"]!.GetValue<string>());
    }
}

/// <summary>The recorder's end over a real named pipe (a Unix domain socket on Linux, CurrentUserOnly like on Windows).</summary>
public sealed class BrowserSourcePipeTests
{
    [Fact]
    public async Task HostsGetThePolicyAndTheirEventsReachThePipeline()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        var values = new ValuePermission();
        var paused = false;
        var source = new BrowserSource(new BrowserSourceOptions
        {
            Domains = BrowserEventMapTests.Domains,
            Values = values,
            Refs = new RefRegistry(),
            Listener = new PipeBrowserListener(name),
            IsPaused = () => paused,
            Clock = () => BrowserEventMapTests.Now,
            PolicyPoll = TimeSpan.FromMilliseconds(50),
        });
        var channel = Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = source.RunAsync(channel.Writer, cts.Token);

        Stream? host = null;
        for (int i = 0; i < 50 && host == null; i++)
            host = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromMilliseconds(200), cts.Token);
        Assert.NotNull(host);
        await using (host)
        {
            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "hello", ["browser"] = "msedge.exe", ["pid"] = 4242 });
            var policy = BrowserPolicy.FromJson((await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)))!)!;
            Assert.True(policy.Recorder);
            Assert.Equal(["orders.example.com"], policy.Domains);
            Assert.False(policy.Values);

            await Framing.WriteAsync(host!, new JsonObject
            {
                ["type"] = "events",
                ["events"] = new JsonArray(BrowserEventMapTests.Click(), BrowserEventMapTests.Click(url: "https://evil.example/")),
            });
            var e = await channel.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("click", e.Verb);
            Assert.Equal(new RawApp(4242, "msedge.exe", "受注 48213 - 受注管理", "Chromium"), e.App);

            // the value window opens: every host is told at once, with its end
            values.Grant(TimeSpan.FromMinutes(5), BrowserEventMapTests.Now);
            policy = BrowserPolicy.FromJson((await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)))!)!;
            Assert.True(policy.Values);
            Assert.Equal(BrowserEventMapTests.Now.AddMinutes(5), policy.ValuesUntil);

            paused = true; // `truestep-record pause`: noticed by the poll
            policy = BrowserPolicy.FromJson((await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)))!)!;
            Assert.True(policy.Paused);

            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "status", ["dropped"] = 3, ["hostDropped"] = 4 });
            await Wait.UntilAsync(() => source.Health.Detail?.Contains("3 in the browser, 4 in the host") == true);
        }
        Assert.Equal(HealthState.Healthy, source.Health.State);
        Assert.Contains("1 rejected", source.Health.Detail);
        Assert.Contains("3 in the browser, 4 in the host", source.Health.Detail);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>The extension disconnects while desktop events of its windows are still held: what it reported stays
    /// known for the recording (in memory), and the browser still counts as connected for the grace time, so those
    /// events (and the element table saved soon after) are still recognised and neutralised.</summary>
    [Fact]
    public async Task ADisconnectKeepsTheReportedTitlesAndCountsAsConnectedForTheGraceTime()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        var now = BrowserEventMapTests.Now;
        var titles = new Sources.Lineage.AiTabTitles(() => now);
        var source = new BrowserSource(new BrowserSourceOptions
        {
            Domains = new DomainList(["orders.example.com", "chatgpt.com"]),
            Refs = new RefRegistry(),
            Listener = new PipeBrowserListener(name),
            Clock = () => now,
            AiTitles = titles,
        });
        var channel = Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = source.RunAsync(channel.Writer, cts.Token);
        Stream? host = null;
        for (int i = 0; i < 50 && host == null; i++)
            host = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromMilliseconds(200), cts.Token);
        Assert.NotNull(host);
        await using (host)
        {
            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "hello", ["browser"] = "msedge.exe", ["pid"] = 4242 });
            await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)); // the policy
            var nav = BrowserEventMapTests.Click("navigate", url: "https://chatgpt.com/c/abc");
            nav["title"] = "秘密の相談";
            nav.Remove("el");
            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "events", ["events"] = new JsonArray(nav) });
            await channel.Reader.ReadAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(source.ConnectedWithin(4242, "msedge.exe", TimeSpan.Zero));
            Assert.True(source.ConnectedWithin(0, "msedge.exe", TimeSpan.Zero));
        }
        await Wait.UntilAsync(() => !source.HasConnection(4242));
        // the titles are kept; connected for the grace time after the drop, not after it
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "秘密の相談 - Microsoft Edge"));
        Assert.True(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.EventGrace));
        var disconnectedAt = now;
        now = disconnectedAt.AddSeconds(11);
        Assert.False(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.EventGrace));
        Assert.True(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.TableGrace));
        Assert.False(source.ConnectedWithin(4243, "msedge.exe", PrivacyOptions.TableGrace));
        var captured = disconnectedAt.AddSeconds(1);
        Assert.True(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.EventGrace, captured));
        now = disconnectedAt + PrivacyOptions.TableGrace;
        Assert.True(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.TableGrace));
        now = now.AddTicks(1);
        Assert.False(source.ConnectedWithin(4242, "msedge.exe", PrivacyOptions.EventGrace, captured));
        Assert.Null(source.TitleClientExe(4242));
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "秘密の相談 - Microsoft Edge"));
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChromeHelloCoversBraveByProcessOrUnknownPid()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        var source = new BrowserSource(new BrowserSourceOptions
        {
            Domains = new DomainList([]),
            Refs = new RefRegistry(),
            Listener = new PipeBrowserListener(name),
        });
        var channel = Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = source.RunAsync(channel.Writer, cts.Token);
        Stream? host = null;
        for (int i = 0; i < 50 && host == null; i++)
            host = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromMilliseconds(200), cts.Token);
        Assert.NotNull(host);
        await using (host)
        {
            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "hello", ["browser"] = "chrome.exe", ["pid"] = 42 });
            await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)); // the policy
            Assert.Equal("chrome.exe", source.TitleClientExe(42));
            Assert.True(source.HasConnection(42, "brave.exe"));
            Assert.True(source.HasConnection(0, "brave.exe"));
            Assert.False(source.HasConnection(43, "brave.exe"));
        }
        await Wait.UntilAsync(() => !source.HasConnection(42));
        Assert.Equal("chrome.exe", source.TitleClientExe(42));
        Assert.True(source.ConnectedWithin(42, "brave.exe", PrivacyOptions.EventGrace));
        Assert.True(source.ConnectedWithin(0, "brave.exe", PrivacyOptions.EventGrace));
        Assert.False(source.ConnectedWithin(43, "brave.exe", PrivacyOptions.EventGrace));
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ASecondRecorderCannotShareThePipeAndTheNameNeverLapses()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var mine = new PipeBrowserListener(name);
        var accept = mine.AcceptAsync(cts.Token);
        await Task.Delay(100);
        var other = new PipeBrowserListener(name);
        await Assert.ThrowsAnyAsync<Exception>(() => other.AcceptAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));

        // after a connection, the next instance already exists: a third listener still cannot take the name
        await using var c1 = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromSeconds(2), cts.Token);
        Assert.NotNull(c1);
        await using var s1 = await accept;
        var third = new PipeBrowserListener(name);
        await Assert.ThrowsAnyAsync<Exception>(() => third.AcceptAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        var accept2 = mine.AcceptAsync(cts.Token);
        await using var c2 = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromSeconds(2), cts.Token);
        Assert.NotNull(c2);
        await using var s2 = await accept2.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
    }

    [Fact]
    public async Task AHostForAnExtensionTheManifestDoesNotAllowIsRefused()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        var source = new BrowserSource(new BrowserSourceOptions
        {
            Domains = BrowserEventMapTests.Domains,
            Refs = new RefRegistry(),
            Listener = new PipeBrowserListener(name),
            Installed = () => new InstalledHost("m.json", "/x/truestep-record-browser-host.exe", [HostInstall.DevExtensionId]),
        });
        var channel = Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = source.RunAsync(channel.Writer, cts.Token);
        async Task<JsonObject?> Hello(string? extensionId)
        {
            Stream? host = null;
            for (int i = 0; i < 50 && host == null; i++) host = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromMilliseconds(200), cts.Token);
            await using (host)
            {
                await Framing.WriteAsync(host!, new JsonObject { ["type"] = "hello", ["browser"] = "chrome.exe", ["pid"] = 1, ["extensionId"] = extensionId });
                return await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10)); // policy, or end of stream
            }
        }
        Assert.Null(await Hello("abcdefghijklmnopabcdefghijklmnop"));
        Assert.Null(await Hello(null));
        Assert.Equal("policy", Framing.TypeOf((await Hello(HostInstall.DevExtensionId))!));
        await Wait.UntilAsync(() => source.Health.Detail?.Contains("2 hosts refused") == true);
        Assert.Contains("2 hosts refused", source.Health.Detail);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AStatusProbeIsAnsweredAndNotCountedAsARefusedHost()
    {
        var name = "truestep-record-test-" + Guid.NewGuid().ToString("N")[..12];
        var source = new BrowserSource(new BrowserSourceOptions
        {
            Domains = BrowserEventMapTests.Domains,
            Refs = new RefRegistry(),
            Listener = new PipeBrowserListener(name),
            VerifyClient = _ => false, // nobody is the installed host
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = source.RunAsync(Channel.CreateUnbounded<RawEvent>().Writer, cts.Token);
        bool listening = false;
        for (int i = 0; i < 50 && !listening; i++) listening = await BrowserPipe.ProbeAsync(name, TimeSpan.FromMilliseconds(300), cts.Token);
        Assert.True(listening);
        Assert.True(await BrowserPipe.ProbeAsync(name, TimeSpan.FromSeconds(2), cts.Token));
        await using (var host = await BrowserPipe.TryConnectAsync(name, TimeSpan.FromSeconds(2), cts.Token))
        {
            await Framing.WriteAsync(host!, new JsonObject { ["type"] = "hello", ["browser"] = "msedge.exe", ["pid"] = 1 });
            Assert.Null(await Framing.ReadAsync(host!).WaitAsync(TimeSpan.FromSeconds(10))); // refused: closed, no policy
        }
        await Wait.UntilAsync(() => source.Health.Detail?.Contains(" 1 hosts refused") == true);
        Assert.Contains(" 1 hosts refused", source.Health.Detail);
        Assert.False(await BrowserPipe.ProbeAsync("truestep-record-test-nobody", TimeSpan.FromMilliseconds(200), cts.Token));
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void WithoutABrowserPidChromeAndEdgeTabsStayApart()
    {
        var m = new BrowserEventMap(new RefRegistry(), BrowserEventMapTests.Domains, () => BrowserEventMapTests.Now);
        var chrome = m.Map(BrowserEventMapTests.Click(), new BrowserClient("chrome.exe", 0))!;
        var edge = m.Map(BrowserEventMapTests.Click(), new BrowserClient("msedge.exe", 0))!;
        Assert.NotEqual(chrome.Subject.TopLevelRef, edge.Subject.TopLevelRef);
        Assert.NotEqual(chrome.Subject.Ref, edge.Subject.Ref);
    }

    [Fact]
    public void WithoutDomainsTheSourceIsDisabledNotBroken()
    {
        var s = new BrowserSource(new BrowserSourceOptions { Domains = DomainList.None, Refs = new RefRegistry(), Listener = new PipeBrowserListener("unused") });
        Assert.False(s.CurrentPolicy().Domains.Any());
        Assert.True(s.CurrentPolicy().Recorder);
    }
}

/// <summary>Browser events through fusion, the privacy filter and the encoder: valid schema 0.2, readable by the F# types.</summary>
public class BrowserEncodingTests
{
    [Fact]
    public void EncodedBrowserEventsValidateAndParse()
    {
        var map = new BrowserEventMap(new RefRegistry(), BrowserEventMapTests.Domains, () => BrowserEventMapTests.Now);
        var edge = BrowserEventMapTests.Edge;
        var nav = BrowserEventMapTests.Click("navigate");
        nav.Remove("el");
        var invalid = BrowserEventMapTests.Click("itemstatus_change");
        invalid["state"] = "invalid";
        invalid["text"] = "Amount must be greater than 0";
        var dialog = new JsonObject { ["verb"] = "dialog_open", ["t"] = BrowserEventMapTests.Ms(BrowserEventMapTests.Now), ["tab"] = 12, ["url"] = "https://orders.example.com/x", ["dialog"] = new JsonObject { ["type"] = "alert" } };
        var raws = new[] { nav, BrowserEventMapTests.Click(), BrowserEventMapTests.Click("submit"), invalid, dialog }.Select(j => map.Map(j, edge)!).ToList();

        var privacy = new PrivacyFilter(new PrivacyOptions { AllowedDomains = BrowserEventMapTests.Domains });
        var enc = new EventEncoder("rec-20261201-090000-abcd");
        var fusion = new FusionStage();
        var fused = raws.SelectMany(fusion.Push).ToList();
        fused.AddRange(fusion.FlushAll());
        var lines = fused.Select(privacy.Apply).OfType<FusedEvent>().Select(enc.Encode).ToList();
        Assert.Equal(5, lines.Count);
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        var events = Truestep.Record.Schema.Json.parseJsonl(lines.Select(l => l.ToJsonString()));
        Assert.Equal(5, events.Length);
        var status = lines.Single(l => l["verb"]!.GetValue<string>() == "itemstatus_change");
        Assert.Equal("NotRead", status["after"]!.GetValue<string>()); // no value window
        Assert.Equal("https://orders.example.com/orders/:id", lines[0]["subject"]!["url"]!.GetValue<string>());
        Assert.Equal("t1", lines[1]["subject"]!["topLevelRef"]!.GetValue<string>());
    }
}
