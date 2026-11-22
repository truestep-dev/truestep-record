using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Xunit;

namespace Wintrail.Collector.Tests;

public class PrivacyFilterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    private static PrivacyOptions Opts(params string[] apps) => new()
    {
        AllowedApps = new(apps, StringComparer.OrdinalIgnoreCase),
        HashKey = Key,
        UserProfile = @"C:\Users\someone",
        AllowedFolders = [@"C:\Users\someone\Documents"],
    };

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    private static RawEvent ValueChange(string exe, RawValue after) =>
        new(SourceNames.Uia, T0, "value_change", new RawSubject("Element") { Ref = "e1" }) { App = new RawApp(1, @"C:\Program Files\App\" + exe), After = after };

    [Fact]
    public void NothingIsRecordedByDefault()
    {
        var p = new PrivacyFilter(new PrivacyOptions { HashKey = Key });
        Assert.Null(p.Apply(F(ValueChange("EXCEL.EXE", RawValue.NotReadValue))));
        Assert.Equal(1, p.Dropped);
    }

    [Fact]
    public void AllowedAppIsRecordedWithExeFileNameOnly()
    {
        var p = new PrivacyFilter(Opts("excel.exe"));
        var r = p.Apply(F(ValueChange("EXCEL.EXE", RawValue.NotReadValue)));
        Assert.Equal("EXCEL.EXE", r!.Event.App!.Exe);
    }

    [Fact]
    public void DeniedAppsWinOverWildcard()
    {
        var p = new PrivacyFilter(Opts("*"));
        Assert.Null(p.Apply(F(ValueChange("KeePass.exe", RawValue.NotReadValue))));
        Assert.NotNull(p.Apply(F(ValueChange("notepad.exe", RawValue.NotReadValue))));
    }

    [Fact]
    public void ReadValuesAreMaskedWithAKeyedHash()
    {
        var p = new PrivacyFilter(Opts("app.exe"));
        var a = (RawValue.Masked)p.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        var b = (RawValue.Masked)p.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        Assert.Equal(10, a.Length);
        Assert.Matches("^hmac:[0-9a-f]{16}$", a.Hash!);
        Assert.Equal(a.Hash, b.Hash); // equal values can be matched (copy here == paste there) without content

        var other = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "app.exe" }, HashKey = new byte[32] });
        var c = (RawValue.Masked)other.Apply(F(ValueChange("app.exe", new RawValue.Plain("ACME Corp."))))!.Event.After!;
        Assert.NotEqual(a.Hash, c.Hash); // different installation key, unlinkable
    }

    [Fact]
    public void PasswordsAreNeverHashedOrShown()
    {
        var opts = Opts("app.exe");
        opts.ValueApps.Add("app.exe");
        var p = new PrivacyFilter(opts);
        var v = p.Apply(F(ValueChange("app.exe", new RawValue.Plain("hunter2", IsPassword: true))))!.Event.After;
        var m = Assert.IsType<RawValue.Masked>(v);
        Assert.Null(m.Hash);
    }

    [Fact]
    public void ValueAllowlistedAppsKeepTextButPatternsAreRedacted()
    {
        var opts = Opts("app.exe");
        opts.ValueApps.Add("app.exe");
        var p = new PrivacyFilter(opts);
        var v = p.Apply(F(ValueChange("app.exe", new RawValue.Plain("call 03-1234-5678 or mail a.b@example.com"))))!.Event.After;
        Assert.Equal(new RawValue.Plain("call [number] or mail [email]"), v);
    }

    [Fact]
    public void ProfileDirectoryBecomesTildeAndFilesOutsideAllowedFoldersAreDropped()
    {
        var p = new PrivacyFilter(Opts());
        var inside = new RawEvent(SourceNames.FileSystem, T0, "file_changed", new RawSubject("File") { Path = @"C:\Users\someone\Documents\a.xlsx" });
        var outside = inside with { Subject = new RawSubject("File") { Path = @"C:\Users\someone\Desktop\b.xlsx" } };
        Assert.Equal(@"~\Documents\a.xlsx", p.Apply(F(inside))!.Event.Subject.Path);
        Assert.Null(p.Apply(F(outside)));
    }

    [Fact]
    public void ChromiumUiaAutomationIdsAreDomIdsAndDataLikeOnesAreDropped()
    {
        var p = new PrivacyFilter(Opts("msedge.exe", "notepad.exe"));
        RawEvent Focus(string exe) => new(SourceNames.Uia, T0, "focus", new RawSubject("Element")
        {
            Ref = "e1", AutomationId = "o48213",
            Path = "/Pane[@AutomationId='row-48213']/Button[@AutomationId='btnSave']",
        }) { App = new RawApp(1, exe) };
        var edge = p.Apply(F(Focus("msedge.exe")))!.Event.Subject;
        Assert.Null(edge.AutomationId);
        Assert.Equal("/Pane/Button[@AutomationId='btnSave']", edge.Path);
        var notepad = p.Apply(F(Focus("notepad.exe")))!.Event.Subject;
        Assert.Equal("o48213", notepad.AutomationId); // other applications: their own ids, unchanged
    }

    [Fact]
    public void UrlsLoseQueryAndFragment()
    {
        var p = new PrivacyFilter(Opts("msedge.exe"));
        var e = new RawEvent(SourceNames.Uia, T0, "value_change", new RawSubject("Element") { Url = "https://portal.example.com/orders?id=123&token=abc#top" })
        { App = new RawApp(1, "msedge.exe") };
        Assert.Equal("https://portal.example.com/orders", p.Apply(F(e))!.Event.Subject.Url);
    }

    [Fact]
    public void DialogTextsAreRedactedAndCapped()
    {
        var opts = Opts("app.exe");
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = opts.AllowedApps, MaxTextLength = 20 });
        var e = new RawEvent(SourceNames.Uia, T0, "dialog_open", new RawSubject("Dialog"))
        {
            App = new RawApp(1, "app.exe"),
            Payload = new JsonObject { ["kind"] = "Dialog", ["buttons"] = new JsonArray("OK"), ["text"] = new JsonArray("Sent to someone@example.com successfully, all done"),
                ["title"] = "Mail to a.b@example.com", ["owner"] = new JsonObject { ["pid"] = 1, ["exe"] = @"C:\Program Files\App\app.exe", ["title"] = "Main" } },
        };
        var payload = p.Apply(F(e))!.Event.Payload!;
        Assert.Equal("Sent to [email] succ…", (string?)payload["text"]!.AsArray()[0]);
        Assert.Equal("Mail to [email]", (string?)payload["title"]);
        Assert.Equal("app.exe", (string?)payload["owner"]!["exe"]);
    }

    [Fact]
    public void RecorderAndSessionEventsNeedNoApp()
    {
        var p = new PrivacyFilter(new PrivacyOptions());
        Assert.NotNull(p.Apply(F(new RawEvent(SourceNames.Session, T0, "session_lock", new RawSubject("Session")))));
        Assert.NotNull(p.Apply(F(new RawEvent(SourceNames.Recorder, T0, "mark", new RawSubject("Recording")))));
        Assert.Null(p.Apply(F(new RawEvent(SourceNames.Clipboard, T0, "clipboard_update", new RawSubject("Clipboard")))));
    }

    private sealed class Catalog(ElementDescription d) : IElementCatalog
    {
        public ElementDescription? Describe(string localRef) => localRef == "e1" ? d : null;
    }

    [Fact]
    public void ElementPathStepNamesAreRedactedLikeNames()
    {
        var p = new PrivacyFilter(Opts("app.exe"));
        // a path step learned from raw UIA names (DesktopEvents.ElementSubject / RecordingPipeline.WithKnownPath)
        IReadOnlyList<PathStepInfo> steps =
        [
            new("Pane", AutomationId: "form"),
            new("TreeItem", Name: "Mail from a.b@example.com"),
            new("ListItem", Name: "Tanaka 090-1234-5678"),
            new("Edit", Index: 2),
        ];
        var e = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e1", Path = PathStepInfo.Render(steps) })
        { App = new RawApp(1, "app.exe") };
        var path = p.Apply(F(e))!.Event.Subject.Path;
        Assert.Equal("/Pane[@AutomationId='form']/TreeItem[@Name='Mail from [email]']/ListItem[@Name='Tanaka [number]']/Edit[2]", path);

        // the element table renders the same path for the same element
        var table = new ElementTableWriter("rec-x", new Catalog(new ElementDescription(null, null, "Edit", null, null, steps, "app.exe")), p);
        table.Observe(new JsonObject { ["seq"] = 1, ["subject"] = new JsonObject { ["ref"] = "e1" } });
        var entry = Assert.Single(table.TakeChanges().elements);
        Assert.Equal(path, Wintrail.Schema.ElementPath.render(entry.descriptor.path.Value));
    }

    // ---- URLs in labels (Edge's address-bar dropdown showed full URLs with query strings) ----

    public static IEnumerable<object[]> LabelVectors() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Repo.Root, "browser-extension", "test", "vectors", "labels.json")))!.AsArray()
            .Select(v => new object[] { v!["in"]!.GetValue<string>(), v["out"]!.GetValue<string>() });

    [Theory]
    [MemberData(nameof(LabelVectors))]
    public void UrlsInLabelsAreReducedLikeTheExtensionDoes(string input, string expected)
    {
        Assert.Equal(expected, PrivacyFilter.Redact(input));
        Assert.Equal(expected, PrivacyFilter.Redact(expected)); // idempotent
    }

    private const string Suggestion = " http://localhost:8765/orders?token=SECRET9876&q=sato location from history, press Tab then Enter to Remove Suggestion.";

    [Fact]
    public void UrlsAreReducedInEveryLabelOfAnyApplication()
    {
        var p = new PrivacyFilter(Opts("app.exe", "msedge.exe"));
        // any application: names, window titles, path step names, labels of name changes, payload strings
        var e = new RawEvent(SourceNames.Uia, T0, "name_change", new RawSubject("Element")
        {
            Ref = "e1", Name = "Open https://x.example/reset?code=8812&email=a@b.example",
            Path = "/Pane/Hyperlink[@Name='https://x.example/orders/48213?tab=2']",
        })
        {
            App = new RawApp(1, "app.exe", "Report - https://x.example/r?id=9"),
            After = new RawValue.Label("https://x.example/a?b=c"),
            Payload = new JsonObject { ["kind"] = "Element", ["text"] = "see x.example/q?secret=1" },
        };
        var r = p.Apply(F(e))!.Event;
        Assert.Equal("Open https://x.example/reset", r.Subject.Name);
        Assert.Equal("/Pane/Hyperlink[@Name='https://x.example/orders/:id']", r.Subject.Path);
        Assert.Equal("Report - https://x.example/r", r.App!.Title);
        Assert.Equal("https://x.example/a", ((RawValue.Label)r.After!).Text);
        Assert.Equal("see x.example/q", (string)r.Payload!["text"]!);
    }

    [Fact]
    public void AddressBarDropdownItemsAreRecordedWithoutTheirNames()
    {
        var p = new PrivacyFilter(Opts("msedge.exe"));
        var item = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element")
        {
            Ref = "e5", Name = Suggestion, ControlType = "ListItem", ClassName = "OmniboxResultView",
            Path = "/Pane[@Name='受注 48213 - テスト受注 - Microsoft Edge']/Pane/List/Pane/ListItem[@Name='" + Suggestion + "']",
        })
        { App = new RawApp(9652, "msedge.exe", "受注 48213 - テスト受注 - Profile 1 - Microsoft​ Edge", "Chromium") };
        var s = p.Apply(F(item))!.Event.Subject;
        Assert.Null(s.Name);
        Assert.Equal("/Pane[@Name='受注 48213 - テスト受注 - Microsoft Edge']/Pane/List/Pane/ListItem", s.Path);
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(s));
        // a name change of an item: neither name is kept
        var change = item with { Verb = "name_change", Before = new RawValue.Label(Suggestion), After = new RawValue.Label("sato - Bing search") };
        var c = p.Apply(F(change))!.Event;
        Assert.IsType<RawValue.NotRead>(c.Before);
        Assert.IsType<RawValue.NotRead>(c.After);
        // the address bar itself keeps its label
        var bar = item with { Subject = item.Subject with { Name = "Address and search bar", ClassName = "OmniboxViewViews", ControlType = "Edit", Path = "/Pane/ToolBar/Edit" } };
        Assert.Equal("Address and search bar", p.Apply(F(bar))!.Event.Subject.Name);
        // the same class name in another application is not a browser's dropdown (its URL is still reduced)
        var other = item with { App = new RawApp(1, "app.exe") };
        var o = new PrivacyFilter(Opts("app.exe")).Apply(F(other))!.Event.Subject;
        Assert.Equal(" http://localhost:8765/orders", o.Name); // the query, and the text after it, dropped
    }

    [Fact]
    public void ElementsInsideTheDropdownLoseTheirNamesAndTheirPathsNamesFromTheDropdownDown()
    {
        // the source leaves names out from the dropdown down
        List<Sources.Desktop.AncestorFact> chain =
        [
            new(50020, null, "sato - Bing search", "OmniboxTextView", 0),                // a Text inside a row
            new(50007, null, Suggestion, "OmniboxResultView", 0),
            new(50033, null, null, "OmniboxRowView", 0),
            new(50008, null, "Suggestions", "OmniboxPopupViewViews", 0),
            new(50033, null, "受注 48213 - テスト受注 - Microsoft Edge", "BrowserRootView", 0),
            new(50032, null, "x - Microsoft Edge", "Chrome_WidgetWin_1", 0x10),
        ];
        var steps = Sources.Desktop.PathBuilder.Build(chain, 0x10, browser: true, out _)!;
        Assert.Equal("/Pane[@Name='受注 48213 - テスト受注 - Microsoft Edge']/List/Pane/ListItem/Text", PathStepInfo.Render(steps));
        // an event whose subject's own class is not the dropdown's, but whose path passes through it: no name, and a path
        // learned earlier (with names) is re-rendered without them
        IReadOnlyList<PathStepInfo> withNames =
        [
            new("Pane", Name: "Edge", ClassName: "BrowserRootView"), new("List", Name: "Suggestions", ClassName: "OmniboxPopupViewViews"),
            new("ListItem", Name: Suggestion, ClassName: "OmniboxResultView"), new("Text", Name: "sato - Bing search"),
        ];
        var catalog = new Catalog(new ElementDescription(null, "sato - Bing search", "Text", null, "Chrome", withNames, "msedge.exe"));
        var e = new RawEvent(SourceNames.Uia, T0, "name_change", new RawSubject("Element")
        {
            Ref = "e1", Name = "sato - Bing search", ControlType = "Text", Path = PathStepInfo.Render(withNames),
        })
        { App = new RawApp(9652, "msedge.exe", "x", "Chromium"), Before = new RawValue.Label("sat"), After = new RawValue.Label("sato - Bing search") };
        var r = RecordingPipeline.WithKnownPath(F(e), catalog).Event;
        Assert.Null(r.Subject.Name);
        Assert.Equal("/Pane[@Name='Edge']/List/ListItem/Text", r.Subject.Path);
        Assert.IsType<RawValue.NotRead>(r.Before);
        Assert.IsType<RawValue.NotRead>(r.After);
        // another application with the same class names: untouched
        var other = new Catalog(new ElementDescription(null, "x", "Text", null, null, withNames, "app.exe"));
        Assert.Equal("sato - Bing search", RecordingPipeline.WithKnownPath(F(e), other).Event.Subject.Name);
    }

    [Fact]
    public void TheElementTableDropsDropdownNamesAndReducesUrls()
    {
        var p = new PrivacyFilter(Opts("msedge.exe"));
        IReadOnlyList<PathStepInfo> steps =
        [
            new("Pane", Name: "受注 48213 - テスト受注 - Microsoft Edge", ClassName: "BrowserRootView"),
            new("List", ClassName: "OmniboxPopupViewViews"),
            new("Pane", ClassName: "OmniboxRowView"),
            new("ListItem", Name: Suggestion, ClassName: "OmniboxResultView"),
        ];
        var table = new ElementTableWriter("rec-x", new Catalog(new ElementDescription(null, Suggestion, "ListItem", "OmniboxResultView", "Chrome", steps, "msedge.exe",
            TopLevelTitle: "localhost:8765/orders?token=SECRET9876 - Profile 1 - Microsoft Edge")), p);
        table.Observe(new JsonObject { ["seq"] = 1, ["subject"] = new JsonObject { ["ref"] = "e1" } });
        var entry = Assert.Single(table.TakeChanges().elements);
        var json = System.Text.Json.JsonSerializer.Serialize(entry.descriptor);
        Assert.DoesNotContain("SECRET", json);
        Assert.DoesNotContain("sato", json);
        Assert.Null(entry.descriptor.name);
        Assert.Equal("localhost:8765/orders - Profile 1 - Microsoft Edge", entry.descriptor.topLevel.title.Value);
        Assert.Equal("受注 48213 - テスト受注 - Microsoft Edge", entry.descriptor.path.Value.Head.name.Value);
    }

    // ---- AI chat tab titles in a browser's desktop names (docs/lineage.md) ----

    private static PrivacyOptions AiOpts(Sources.Lineage.AiTabTitles titles, IValuePermission? values = null) => new()
    {
        AllowedApps = new(["msedge.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, AiTabTitles = titles, ValuePermission = values,
    };

    [Fact]
    public void AnAiTabsTitleIsReplacedInEveryDesktopNameOfTheBrowser()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "請求書の読み取り", "ChatGPT");
        var p = new PrivacyFilter(AiOpts(titles));
        var edge = new RawApp(9652, "msedge.exe", "請求書の読み取り and 1 more page - Profile 1 - Microsoft​ Edge", "Chromium");
        // the window shows the AI tab: the title is the site's name, and so is the root pane's name in the path
        var focus = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element")
        {
            Ref = "e2", ControlType = "Document", Path = "/Pane[@Name='請求書の読み取り - Microsoft Edge']/Pane/Pane/Document[@AutomationId='RootWebArea']",
        })
        { App = edge };
        var f = p.Apply(F(focus))!.Event;
        Assert.Equal("ChatGPT", f.App!.Title);
        Assert.Equal("/Pane[@Name='ChatGPT - Microsoft Edge']/Pane/Pane/Document[@AutomationId='RootWebArea']", f.Subject.Path);
        // another tab in front: the AI tab's item in the tab strip
        var tabItem = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element")
        {
            Ref = "e9", ControlType = "TabItem", Name = "請求書の読み取り", Path = "/Pane[@Name='Dashboard - Microsoft Edge']/Tab[@Name='Tab bar']/TabItem[@Name='請求書の読み取り']",
        })
        { App = edge with { Title = "Dashboard and 1 more page - Profile 1 - Microsoft​ Edge" } };
        var t = p.Apply(F(tabItem))!.Event;
        Assert.Equal("ChatGPT", t.Subject.Name);
        Assert.Equal("/Pane[@Name='Dashboard - Microsoft Edge']/Tab[@Name='Tab bar']/TabItem[@Name='ChatGPT']", t.Subject.Path);
        Assert.Equal("Dashboard and 1 more page - Profile 1 - Microsoft​ Edge", t.App!.Title);
        Assert.False(p.LastHadWindowData);
        // the element table (not time-boxed): names, path and the window's title
        IReadOnlyList<PathStepInfo> steps = [new("Pane", Name: "請求書の読み取り - Microsoft Edge", ClassName: "BrowserRootView"), new("TabItem", Name: "請求書の読み取り")];
        var table = new ElementTableWriter("rec-x", new Catalog(new ElementDescription(null, "請求書の読み取り", "TabItem", null, "Chrome", steps, "msedge.exe", TopLevelTitle: edge.Title)), p);
        table.Observe(new JsonObject { ["seq"] = 1, ["subject"] = new JsonObject { ["ref"] = "e1" } });
        var entry = Assert.Single(table.TakeChanges().elements);
        Assert.DoesNotContain("請求書の読み取り", System.Text.Json.JsonSerializer.Serialize(entry.descriptor));
        // inside the value window the title is kept, and flagged
        var w = new PrivacyFilter(AiOpts(titles, new WindowPermission(T0.AddMinutes(-1), T0.AddMinutes(5))));
        var kept = w.Apply(F(tabItem))!.Event;
        Assert.Equal("請求書の読み取り", kept.Subject.Name);
        Assert.True(w.LastHadWindowData);
        // other applications are not touched; the browser source's own events are handled by the extension's title rule
        var excel = tabItem with { App = new RawApp(1, "EXCEL.EXE", "請求書の読み取り.xlsx - Excel") };
        Assert.Equal("請求書の読み取り", new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["EXCEL.EXE"], StringComparer.OrdinalIgnoreCase), HashKey = Key, AiTabTitles = titles }).Apply(F(excel))!.Event.Subject.Name);
    }

    [Fact]
    public void AnAiTabTitleReplacesOnlyWholeNamesOrTheTitleBeforeABrowserSuffix()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "受注管理", "ChatGPT");
        titles.Add("msedge.exe", "Orders", "Claude");
        // the tab strip's item, the root pane, a window title (also with more pages and a profile)
        Assert.Equal("ChatGPT", titles.Scrub("msedge.exe", "受注管理"));
        Assert.Equal("ChatGPT - Microsoft Edge", titles.Scrub("msedge.exe", "受注管理 - Microsoft Edge"));
        Assert.Equal("ChatGPT and 1 more page - Profile 1 - Microsoft\u200b Edge", titles.Scrub("msedge.exe", "受注管理 and 1 more page - Profile 1 - Microsoft\u200b Edge"));
        // never a part of another page's name or title
        foreach (var other in new[] { "受注一覧 - 受注管理 - Microsoft Edge", "受注管理メニュー", "受注管理メニュー - Microsoft Edge", "受注一覧 - 受注管理", "Purchase Orders", "Purchase Orders - Microsoft Edge", "Orders list" })
            Assert.Equal(other, titles.Scrub("msedge.exe", other));
        Assert.Null(titles.SiteOf("msedge.exe", "受注管理メニュー - Microsoft Edge")); // a title that starts with one is another page
        Assert.Null(titles.SiteOf("msedge.exe", "Purchase Orders - Microsoft Edge"));
        Assert.Equal("Claude", titles.SiteOf("msedge.exe", "Orders - Microsoft Edge"));
        Assert.Equal("受注管理", titles.Scrub("chrome.exe", "受注管理"));       // per browser
        // whitespace is compared collapsed
        titles.Add("msedge.exe", "見積の確認  依頼", "Claude");
        Assert.Equal("Claude", titles.Scrub("msedge.exe", "見積の確認\u00a0依頼"));
    }

    [Theory]
    // Edge 158 with two tabs in a profile (the real-machine title, zero-width space included)
    [InlineData("請求書の読み取り and 1 more page - Profile 1 - Microsoft\u200b Edge", "ChatGPT and 1 more page - Profile 1 - Microsoft\u200b Edge")]
    [InlineData("請求書の読み取り and 2 more pages - Microsoft Edge", "ChatGPT and 2 more pages - Microsoft Edge")]
    [InlineData("請求書の読み取り and 1 more page - Profile 1 - Microsoft Edge", "ChatGPT and 1 more page - Profile 1 - Microsoft Edge")]
    // tab states before or after the pages segment
    [InlineData("請求書の読み取り - Audio playing and 1 more page - Profile 1 - Microsoft Edge", "ChatGPT - Audio playing and 1 more page - Profile 1 - Microsoft Edge")]
    [InlineData("請求書の読み取り and 1 more page - Audio playing - Profile 1 - Microsoft Edge", "ChatGPT and 1 more page - Audio playing - Profile 1 - Microsoft Edge")]
    [InlineData("請求書の読み取り and 1 more page - Audio playing - Microsoft Edge", "ChatGPT and 1 more page - Audio playing - Microsoft Edge")]
    // Japanese Edge, and Chrome
    [InlineData("請求書の読み取り、他 1 ページ - プロファイル 1 - Microsoft\u200b Edge", "ChatGPT、他 1 ページ - プロファイル 1 - Microsoft\u200b Edge")]
    [InlineData("請求書の読み取り 他 2 ページ - 個人 - Microsoft Edge", "ChatGPT 他 2 ページ - 個人 - Microsoft Edge")]
    [InlineData("請求書の読み取り とその他 3 ページ - Microsoft Edge", "ChatGPT とその他 3 ページ - Microsoft Edge")]
    [InlineData("請求書の読み取り、他 1 個のページ - Microsoft Edge", "ChatGPT、他 1 個のページ - Microsoft Edge")]
    [InlineData("請求書の読み取り and 1 more page - Person 1 - Google Chrome", "ChatGPT and 1 more page - Person 1 - Google Chrome")]
    public void AnAiTabTitleIsRecognisedBesideOtherPagesProfilesAndTabStates(string window, string scrubbed)
    {
        var titles = new Sources.Lineage.AiTabTitles();
        var exe = window.EndsWith("Google Chrome", StringComparison.Ordinal) ? "chrome.exe" : "msedge.exe";
        titles.Add(exe, "請求書の読み取り", "ChatGPT");
        Assert.Equal("ChatGPT", titles.SiteOf(exe, window));
        Assert.Equal(scrubbed, titles.Scrub(exe, window));
        // another page with more pages stays
        var other = window.Replace("請求書の読み取り", "受注一覧", StringComparison.Ordinal);
        Assert.Null(titles.SiteOf(exe, other));
        Assert.Equal(other, titles.Scrub(exe, other));
    }

    [Fact]
    public void ADesktopEventAwaitsAWindowTitleTheExtensionHasNotReportedOncePerWindow()
    {
        var now = new DateTimeOffset(2026, 11, 22, 7, 46, 28, TimeSpan.Zero);
        var titles = new Sources.Lineage.AiTabTitles(() => now);
        var wait = TimeSpan.FromSeconds(3);
        const string chat = "請求書の読み取り and 1 more page - Profile 1 - Microsoft\u200b Edge";
        titles.NotePage("msedge.exe", "Dashboard");
        Assert.False(titles.AwaitsTitle("msedge.exe", "w1", "Dashboard and 1 more page - Profile 1 - Microsoft\u200b Edge", wait));
        // the AI chat's title is in the window before the extension reports it: wait
        Assert.True(titles.AwaitsTitle("msedge.exe", "w1", chat, wait));
        now = now.AddSeconds(1.3);
        Assert.True(titles.AwaitsTitle("msedge.exe", "w1", chat, wait));
        titles.Add("msedge.exe", "請求書の読み取り", "ChatGPT");
        Assert.False(titles.AwaitsTitle("msedge.exe", "w1", chat, wait));
        // only an exact reading counts as reported: "Dashboard - Sato" (a segment that may be a custom profile) is not
        Assert.True(titles.AwaitsTitle("msedge.exe", "w1", "Dashboard - Sato - Microsoft Edge", wait));
        // a page the extension never reports waits at most the wait; then that window does not wait for 60 s, also
        // not for its next titles (a page whose title keeps changing)
        Assert.True(titles.AwaitsTitle("msedge.exe", "w2", "New tab and 1 more page - Profile 1 - Microsoft Edge", wait));
        now = now.AddSeconds(3);
        Assert.False(titles.AwaitsTitle("msedge.exe", "w2", "New tab and 1 more page - Profile 1 - Microsoft Edge", wait));
        Assert.False(titles.AwaitsTitle("msedge.exe", "w2", "Loading 2 - Microsoft Edge", wait));
        Assert.True(titles.AwaitsTitle("msedge.exe", "w3", "Loading 2 - Microsoft Edge", wait)); // another window waits
        now = now.AddSeconds(61);
        Assert.True(titles.AwaitsTitle("msedge.exe", "w2", "Loading 3 - Microsoft Edge", wait));
        // all forgotten when the extension disconnects
        titles.Clear();
        Assert.True(titles.AwaitsTitle("msedge.exe", "w1", "Dashboard - Microsoft Edge", wait));
        Assert.False(titles.AwaitsTitle("msedge.exe", "w1", null, wait));
    }

    [Fact]
    public void AiTabTitlesReadProfilesLenientlyWhenScrubbingAndStrictlyWhenRecognisingAWindow()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "受注管理", "ChatGPT");
        // Scrub: any one segment before the browser's name may be a profile — a custom profile ("Taro") before a fused
        // click taught it must not leak the conversation's title; over-replacing a page "受注管理 - 受注一覧" is accepted
        Assert.Equal("ChatGPT - Profile 1 - Microsoft Edge", titles.Scrub("msedge.exe", "受注管理 - Profile 1 - Microsoft Edge"));
        Assert.Equal("ChatGPT - Taro - Microsoft\u200b Edge", titles.Scrub("msedge.exe", "受注管理 - Taro - Microsoft\u200b Edge"));
        Assert.Equal("ChatGPT and 2 more pages - Taro - Microsoft Edge", titles.Scrub("msedge.exe", "受注管理 and 2 more pages - Taro - Microsoft Edge"));
        Assert.Equal("ChatGPT - 受注一覧 - Microsoft Edge", titles.Scrub("msedge.exe", "受注管理 - 受注一覧 - Microsoft Edge"));
        Assert.Equal("受注管理 - a - b - Microsoft Edge", titles.Scrub("msedge.exe", "受注管理 - a - b - Microsoft Edge")); // one segment only
        // SiteOf (is this window the AI tab?) stays strict: a profile Chromium makes, or one learned
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "受注管理 - [InPrivate] - Microsoft Edge"));
        Assert.Null(titles.SiteOf("msedge.exe", "受注管理 - 受注一覧 - Microsoft Edge"));
        Assert.Null(titles.SiteOf("msedge.exe", "受注管理 - Sato - Microsoft Edge"));
        titles.NoteProfile("msedge.exe", "Sato");
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "受注管理 - Sato - Microsoft Edge"));
        Assert.Equal("受注管理 - Sato - Google Chrome", titles.Scrub("chrome.exe", "受注管理 - Sato - Google Chrome")); // per browser
        // learned profiles compare redacted: labels reach Scrub redacted, window titles reach SiteOf raw
        titles.NoteProfile("msedge.exe", "taro@contoso.com");
        titles.NoteProfile("msedge.exe", "Team 1234567");
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "受注管理 - taro@contoso.com - Microsoft Edge"));
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", PrivacyFilter.Redact("受注管理 - Team 1234567 - Microsoft Edge")));
        // the tab strip's states after the title
        Assert.Equal("ChatGPT - Audio playing", titles.Scrub("msedge.exe", "受注管理 - Audio playing"));
        Assert.Equal("ChatGPT - Sleeping", titles.Scrub("msedge.exe", "受注管理 - Sleeping"));
        Assert.Equal("ChatGPT - Part of group 経理 - Memory usage - 120 MB", titles.Scrub("msedge.exe", "受注管理 - Part of group 経理 - Memory usage - 120 MB"));
        Assert.Equal("受注管理 - 一覧 - Audio playing", titles.Scrub("msedge.exe", "受注管理 - 一覧 - Audio playing"));
    }

    [Fact]
    public void AiTabTitlesBeforeTabStatesAndAProfileAndInFirefoxAreReplaced()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "Q3 plan for Sato", "ChatGPT");
        titles.Add("firefox.exe", "Q3 plan for Sato", "ChatGPT");
        Assert.Equal("ChatGPT - Audio playing - Taro - Microsoft\u200b Edge", titles.Scrub("msedge.exe", "Q3 plan for Sato - Audio playing - Taro - Microsoft\u200b Edge"));
        Assert.Equal("ChatGPT - Audio playing - Work - Microsoft Edge", titles.Scrub("msedge.exe", "Q3 plan for Sato - Audio playing - Work - Microsoft Edge"));
        Assert.Equal("ChatGPT - Audio playing - Microsoft Edge", titles.Scrub("msedge.exe", "Q3 plan for Sato - Audio playing - Microsoft Edge"));
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "Q3 plan for Sato - Audio playing - Work - Microsoft Edge"));
        Assert.Equal("ChatGPT \u2014 Mozilla Firefox Private Browsing", titles.Scrub("firefox.exe", "Q3 plan for Sato \u2014 Mozilla Firefox Private Browsing"));
        Assert.Equal("ChatGPT", titles.SiteOf("firefox.exe", "Q3 plan for Sato \u2014 Mozilla Firefox Private Browsing"));
    }

    [Fact]
    public void ARestoredAiTabsWindowWithACustomProfileLosesItsTitleOutsideTheWindow()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        titles.Add("msedge.exe", "Q3 plan for Sato", "ChatGPT");
        var p = new PrivacyFilter(AiOpts(titles));
        const string title = "Q3 plan for Sato - Taro - Microsoft\u200b Edge";
        var fg = new RawEvent(SourceNames.WinEvent, T0, "title_change", new RawSubject("Window") { Ref = "w1", Name = title })
        { App = new RawApp(9652, "msedge.exe", title, "Chromium"), After = new RawValue.Label(title) };
        var r = p.Apply(F(fg))!.Event;
        Assert.DoesNotContain("Q3 plan", r.App!.Title);
        Assert.DoesNotContain("Q3 plan", r.Subject.Name);
        Assert.DoesNotContain("Q3 plan", ((RawValue.Label)r.After!).Text);
        // a conversation title holding a path under the profile directory: replaced before "~" is written
        titles.Add("msedge.exe", @"Explain C:\Users\someone\notes.txt", "ChatGPT");
        var tab = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e9", ControlType = "TabItem", Name = @"Explain C:\Users\someone\notes.txt" })
        { App = new RawApp(9652, "msedge.exe", "x - Microsoft Edge", "Chromium") };
        var opts = AiOpts(titles);
        var q = new PrivacyFilter(new PrivacyOptions { AllowedApps = opts.AllowedApps, HashKey = Key, AiTabTitles = titles, UserProfile = @"C:\Users\someone" });
        Assert.Equal("ChatGPT", q.Apply(F(tab))!.Event.Subject.Name);
    }

    [Fact]
    public void AiTabTitlesLongerThanTheCompareLimitAreReplacedToo()
    {
        var titles = new Sources.Lineage.AiTabTitles();
        var longTitle = "請求書の読み取りと集計 " + new string('長', 400);
        // the extension capped it (300, "…"); the desktop shows it whole
        titles.Add("msedge.exe", longTitle[..300] + "\u2026", "ChatGPT");
        Assert.Equal("ChatGPT", titles.Scrub("msedge.exe", longTitle));
        Assert.Equal("ChatGPT - Microsoft Edge", titles.Scrub("msedge.exe", longTitle + " - Microsoft Edge"));
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", longTitle + " and 1 more page - Profile 1 - Microsoft Edge"));
        // the label cap (200 + "…") on the desktop side
        Assert.Equal("ChatGPT", titles.Scrub("msedge.exe", PrivacyFilter.Redact(longTitle)[..200] + "\u2026"));
    }

    [Fact]
    public void CanonicalTitlesOfTheExtensionAndTheWindowAgree()
    {
        // the extension redacted, then capped at 300 ("…"); the window shows the raw title
        var raw = "注文  0312345678 " + new string('x', 400);
        var fromExtension = Redact300(raw);
        Assert.Equal(Sources.Lineage.AiTabTitles.Canonical(raw), Sources.Lineage.AiTabTitles.Canonical(fromExtension));
        Assert.Equal(Sources.Lineage.AiTabTitles.MaxCompared, Sources.Lineage.AiTabTitles.Canonical(raw).Length);
        // a cut that ends in a space compares trimmed
        var spaced = new string('a', 199) + " b";
        Assert.Equal(new string('a', 199), Sources.Lineage.AiTabTitles.Canonical(spaced));
        static string Redact300(string s) { var r = PrivacyFilter.Redact(s); return r.Length <= 300 ? r : r[..300] + "\u2026"; }
    }

    private sealed class WindowPermission(DateTimeOffset from, DateTimeOffset until) : IValuePermission
    {
        public bool IsActive(DateTimeOffset t) => t >= from && t < until;
        public DateTimeOffset? ExpiresAt => until;
        public event EventHandler? Changed { add { } remove { } }
    }

    [Fact]
    public void ElementPathsThatDoNotParseAreRedactedAsAWhole()
    {
        var p = new PrivacyFilter(Opts("app.exe"));
        var e = new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e1", Path = "/Edit[@Name='a.b@example.com" })
        { App = new RawApp(1, "app.exe") };
        Assert.Equal("/Edit[@Name='[email]", p.Apply(F(e))!.Event.Subject.Path);
    }

    [Fact]
    public void FileAndFolderNamesInPathsAreRedacted()
    {
        var p = new PrivacyFilter(Opts("EXCEL.EXE"));
        var file = new RawEvent(SourceNames.FileSystem, T0, "file_changed",
            new RawSubject("File") { Path = @"C:\Users\someone\Documents\a.b@example.com\invoice 0312345678.xlsx" });
        Assert.Equal(@"~\Documents\[email]\invoice [number].xlsx", p.Apply(F(file))!.Event.Subject.Path);
        var book = new RawEvent(SourceNames.Com, T0, "workbook_open",
            new RawSubject("Workbook") { Name = "090-1234-5678.xlsx", Path = @"\\server\share\090-1234-5678\090-1234-5678.xlsx" })
        { App = new RawApp(1, "EXCEL.EXE") };
        var s = p.Apply(F(book))!.Event.Subject;
        Assert.Equal(@"\\server\share\[number]\[number].xlsx", s.Path);
        Assert.Equal("[number].xlsx", s.Name);
    }

    private static RawEvent Recorder(JsonObject payload) =>
        new(SourceNames.Recorder, T0, "source_health", new RawSubject("Source") { Name = "Com" }) { Payload = payload };

    [Fact]
    public void EveryPayloadStringIsRedactedAndCapped()
    {
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "EXCEL.EXE" }, MaxTextLength = 30 });
        var e = new RawEvent(SourceNames.Com, T0, "sheet_change", new RawSubject("Range"))
        {
            App = new RawApp(1, "EXCEL.EXE"),
            Payload = new JsonObject
            {
                ["kind"] = "Excel", ["book"] = "090-1234-5678.xlsx", ["sheet"] = "a.b@example.com", ["address"] = "$A$1:$A$1048576",
                ["future"] = new JsonObject { ["deep"] = new JsonArray("call 0312345678", new JsonObject { ["x"] = "mail c@example.org" }) },
                ["formats"] = new JsonArray(new string('f', 50)),
            },
        };
        var payload = p.Apply(F(e))!.Event.Payload!;
        Assert.Equal("[number].xlsx", (string?)payload["book"]);
        Assert.Equal("[email]", (string?)payload["sheet"]);
        Assert.Equal("$A$1:$A$1048576", (string?)payload["address"]);  // a cell address, not a phone number
        Assert.Equal("call [number]", (string?)payload["future"]!["deep"]![0]);
        Assert.Equal("mail [email]", (string?)payload["future"]!["deep"]![1]!["x"]);
        Assert.Equal(new string('f', 30) + "…", (string?)payload["formats"]![0]);
    }

    [Fact]
    public void IdentifiersInPayloadsAreKept()
    {
        var p = new PrivacyFilter(Opts("app.exe"));
        var e = new RawEvent(SourceNames.WinEvent, T0, "window_show", new RawSubject("Window"))
        {
            App = new RawApp(1, "app.exe"),
            Payload = new JsonObject { ["kind"] = "Window", ["hwnd"] = "0x0012345678", ["ownerRef"] = "w1", ["textHash"] = "hmac:0123456789abcdef",
                ["keyboardLayout"] = "0x00000411", ["ownerExe"] = @"C:\Program Files\App\app.exe" },
        };
        var payload = p.Apply(F(e))!.Event.Payload!;
        Assert.Equal("0x0012345678", (string?)payload["hwnd"]);
        Assert.Equal("hmac:0123456789abcdef", (string?)payload["textHash"]);
        Assert.Equal("0x00000411", (string?)payload["keyboardLayout"]);
        Assert.Equal("app.exe", (string?)payload["ownerExe"]);
    }

    [Theory]
    [InlineData(@"rot C:\Users\someone\Documents\Q3 report.xlsx: no IConnectionPointContainer", "rot [path]: no IConnectionPointContainer")]
    [InlineData(@"Access to the path '\\server\share\Tanaka\a.xlsx' is denied.", "Access to the path '[path]' is denied.")]
    [InlineData(@"The directory name ~\Documents\x is invalid", "The directory name [path]")]
    [InlineData("could not open file:///C:/Users/someone/a.xlsx", "could not open [path]")]
    [InlineData("timeout after 2000 ms (C: drive busy)", "timeout after 2000 ms (C: drive busy)")]
    public void SourceHealthDetailLosesAnythingPathLike(string detail, string expected)
    {
        var p = new PrivacyFilter(Opts());
        var payload = p.Apply(F(Recorder(new JsonObject { ["kind"] = "SourceHealth", ["source"] = "Com", ["state"] = "Degraded", ["detail"] = detail })))!.Event.Payload!;
        Assert.Equal(expected, (string?)payload["detail"]);
        Assert.Equal("Degraded", (string?)payload["state"]);
    }

    [Fact]
    public void ProfileDirectoryBecomesTildeInsideTexts()
    {
        var p = new PrivacyFilter(Opts("notepad.exe"));
        var e = new RawEvent(SourceNames.WinEvent, T0, "dialog_open", new RawSubject("Dialog") { Name = @"Address: C:\Users\someone\Documents" })
        {
            App = new RawApp(1, "notepad.exe", @"C:\Users\Someone\Documents\a.txt - Notepad"),
            Payload = new JsonObject { ["kind"] = "Dialog", ["text"] = new JsonArray(@"Do you want to save changes to c:/users/someone/a.txt?", @"C:\Users\someoneelse\b.txt") },
        };
        var r = p.Apply(F(e))!.Event;
        Assert.Equal(@"~\Documents\a.txt - Notepad", r.App!.Title);
        Assert.Equal(@"Address: ~\Documents", r.Subject.Name);
        Assert.Equal("Do you want to save changes to ~/a.txt?", (string?)r.Payload!["text"]![0]);
        Assert.Equal(@"C:\Users\someoneelse\b.txt", (string?)r.Payload!["text"]![1]); // another user's profile, not ours
    }

    [Fact]
    public void ProfileAndFolderPrefixesEndAtASeparator()
    {
        var p = new PrivacyFilter(new PrivacyOptions { UserProfile = @"C:\Users\bob", AllowedFolders = [@"C:\Users\bobby", @"D:\Work\"] });
        RawEvent File(string path) => new(SourceNames.FileSystem, T0, "file_changed", new RawSubject("File") { Path = path });
        Assert.Equal(@"C:\Users\bobby\a.txt", p.Apply(F(File(@"C:\Users\bobby\a.txt")))!.Event.Subject.Path); // not "~by\a.txt"
        Assert.Equal(@"D:\Work\a.txt", p.Apply(F(File(@"D:\Work\a.txt")))!.Event.Subject.Path);
        Assert.Null(p.Apply(F(File(@"C:\Users\bobby2\a.txt"))));    // C:\Users\bobby does not allow C:\Users\bobby2
        Assert.Null(p.Apply(F(File(@"D:\Workshop\a.txt"))));
        Assert.Equal(@"~\x", p.PathOf(@"C:\Users\bob\x"));
        Assert.Equal(@"C:\Users\bob.smith\x", p.PathOf(@"C:\Users\bob.smith\x"));
        Assert.Equal("~", p.PathOf(@"C:\Users\bob"));
    }
}

/// <summary>Review 2, minor 7: subject.automationId, className and the AutomationIds in path steps skipped redaction
/// (Chromium AutomationIds are DOM ids).</summary>
public class IdRedactionTests
{
    [Fact]
    public void AutomationIdsAndClassNamesAreRedactedEverywhere()
    {
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, UserProfile = null });
        var raw = new RawEvent(SourceNames.Uia, DateTimeOffset.UnixEpoch, "focus", new RawSubject("Element")
        {
            Ref = "e1", AutomationId = "row_tanaka@example.com", ClassName = "acct-12345678",
            Path = "/Pane[@AutomationId='inbox_tanaka@example.com']/Edit[@AutomationId='card-4111111111111111']",
        }) { App = new RawApp(1, "app.exe") }; // in chrome.exe / msedge.exe such ids are dropped altogether (ChromiumUiaAutomationIds… test)
        var s = p.Apply(new FusedEvent(raw, [raw.Source], 1))!.Event.Subject;
        foreach (var v in new[] { s.AutomationId!, s.ClassName!, s.Path! })
        {
            Assert.DoesNotContain("tanaka", v);
            Assert.DoesNotContain("12345678", v);
            Assert.DoesNotContain("4111111111111111", v);
        }
        Assert.Contains("[email]", s.AutomationId);
        Assert.Contains("[number]", s.ClassName);
        Assert.StartsWith("/Pane[@AutomationId='", s.Path);
        Assert.Contains("/Edit[@AutomationId='card-[number]']", s.Path);
        var step = p.RedactStep(new PathStepInfo("Edit", AutomationId: "id_a@b.example", ClassName: "x-1234567"));
        Assert.Contains("[email]", step.AutomationId);
        Assert.Equal("x-[number]", step.ClassName);
    }
}

/// <summary>Found in a Windows recording: HRESULTs in source health details became "0x[number]".</summary>
public class DiagnosticRedactionTests
{
    [Fact]
    public void HexErrorCodesSurviveInDiagnosticsOnly()
    {
        var p = new PrivacyFilter(new PrivacyOptions { UserProfile = null });
        Assert.Equal("WorkbookBeforeSave: 0x80010001", p.PayloadString("detail", "WorkbookBeforeSave: 0x80010001"));
        Assert.Equal("attach failed hr=0x800401E3; call [number]", p.PayloadString("error", "attach failed hr=0x800401E3; call 090-1234-5678"));
        Assert.Equal("mail [email] 0x8001010A", p.PayloadString("detail", "mail a@b.example 0x8001010A"));
        Assert.Equal("0x[number]", p.PayloadString("title", "0x80010001"));            // labels keep the digit rule
        Assert.Equal("id 0x[number]", p.PayloadString("detail", "id 0x800100011"));      // not an 8-digit code: redacted
    }
}
