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
