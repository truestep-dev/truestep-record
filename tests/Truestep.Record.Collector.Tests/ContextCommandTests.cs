using Truestep.Record.Cli;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class ContextCommandTests
{
    [Fact]
    public void ContextPrintsAPackAndKeepsExclusionsAsLocalFeedback()
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-context-");
        try
        {
            const string id = "rec-20261201-090000-7f3a";
            Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", id));
            File.Copy(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"), Path.Combine(home.FullName, "recordings", id, "events.jsonl"));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "context", "--goal", "fix it", "--template", "error", "--minutes", "120", "--lang", "en", "--items"]));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "context", "--goal", "fix it", "--minutes", "120", "--exclude", "apps.excel.exe,gaps.partial"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "context", "--template", "nope"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "context", "--minutes", "0"]));
            var store = new Recording.RecordingStore(home.FullName);
            var line = Assert.Single(Truestep.Record.Store.FeedbackLog.Read(store.Root, store.Keys).Lines);
            var json = System.Text.Json.Nodes.JsonNode.Parse(line)!;
            Assert.Equal(["apps.excel.exe", "gaps.partial"], json["excluded"]!.AsArray().Select(x => (string)x!).Order());
            Assert.Equal("cli", (string)json["origin"]!);
            Assert.Equal("fix it", (string)json["goal"]!);
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    /// <summary>Review major 4: a copied pack is kept out of clipboard history and cloud clipboard, with the same
    /// formats the recorder honours (so it records the copy as formats only, never its text hash).</summary>
    [Fact]
    public void CopiedPacksAreKeptOutOfClipboardHistoryAndCloud()
    {
        Assert.Equal([Sources.Desktop.ClipboardPolicy.CanIncludeInClipboardHistory, Sources.Desktop.ClipboardPolicy.CanUploadToCloudClipboard],
            ClipboardText.PrivateFormats);
        Assert.Equal(Sources.Desktop.ClipboardPolicy.Decision.FormatsOnly,
            Sources.Desktop.ClipboardPolicy.Decide(["CF_UNICODETEXT", .. ClipboardText.PrivateFormats], 0, 0, true, "truestep-record.exe"));
    }

    /// <summary>Review major 6: outside the value window only labels are shown; rows, cells and text are hidden.</summary>
    [Theory]
    [InlineData(50000, false, false, false, false, NameShown.Label)]   // Button
    [InlineData(50011, false, false, false, false, NameShown.Label)]   // MenuItem
    [InlineData(50019, false, false, false, false, NameShown.Label)]   // TabItem
    [InlineData(50035, false, false, false, false, NameShown.Label)]   // HeaderItem (column header)
    [InlineData(50032, false, false, false, false, NameShown.Label)]   // Window title
    [InlineData(50007, false, false, false, false, NameShown.Hidden)]  // ListItem: a row is content
    [InlineData(50024, false, false, false, false, NameShown.Hidden)]  // TreeItem
    [InlineData(50029, false, false, false, false, NameShown.Hidden)]  // DataItem (cell)
    [InlineData(50020, false, false, false, false, NameShown.Hidden)]  // Text on its own
    [InlineData(50020, false, false, true, false, NameShown.Label)]    // Text next to an edit: its label
    [InlineData(50004, false, false, false, false, NameShown.Hidden)]  // Edit: its name can be its text
    [InlineData(50000, false, true, false, false, NameShown.Hidden)]   // a button inside a web page / document
    [InlineData(50007, false, false, false, true, NameShown.Value)]    // value window: rows by the value rule
    [InlineData(50000, false, false, false, true, NameShown.Label)]    // value window: labels stay labels
    public void NamesFollowTheLabelOrValueRule(int controlType, bool hasValue, bool insideDocument, bool besideInput, bool values, NameShown expected) =>
        Assert.Equal(expected, ForegroundCapture.NameRule(controlType, hasValue, insideDocument, besideInput, "Caption", values));

    [Theory]
    [InlineData("氏名", true)]
    [InlineData("住所:", true)]
    [InlineData("Customer reference number：", true)]
    [InlineData("03-1234-5678", false)]        // digits: a value
    [InlineData("Yamada Taro, Tokyo Chiyoda-ku", false)] // long, no colon: a value
    public void CaptionsAreShortDigitFreeOrEndWithAColon(string name, bool caption) =>
        Assert.Equal(caption, ForegroundCapture.IsCaptionLike(name));

    /// <summary>on a detail form (caption + value label pairs, one edit) only the edit's caption is a
    /// label — its LabeledBy target, else the Text right before it — never the value labels.</summary>
    [Fact]
    public void OnADetailFormOnlyTheInputsCaptionIsALabel()
    {
        (int, string?, string?)[] form =
        [
            (50020, "氏名", "1"), (50020, "山田 太郎", "2"),
            (50020, "住所:", "3"), (50020, "Tokyo", "4"),
            (50020, "電話", "5"), (50020, "03-1234-5678", "6"),
            (50020, "メモ：", "7"), (50004, null, "8"),
        ];
        string?[] none = [null, null, null, null, null, null, null, null];
        Assert.Equal([6], ForegroundCapture.InputLabels(form, none));            // the Text right before the edit
        string?[] labeledBy = [null, null, null, null, null, null, null, "1"];
        Assert.Equal([0], ForegroundCapture.InputLabels(form, labeledBy));       // LabeledBy wins
        (int, string?, string?)[] valueBefore = [(50020, "03-1234-5678", "1"), (50004, null, "2")];
        Assert.Empty(ForegroundCapture.InputLabels(valueBefore, [null, null])); // a value right before an edit: not a caption
        foreach (var (i, (ct, name, _)) in form.Index())
            if (i != 6 && ct == 50020)
                Assert.Equal(NameShown.Hidden, ForegroundCapture.NameRule(ct, false, false, false, name, false));
    }

    /// <summary>Review major 5: captures follow the recorder's value deny list (Outlook always).</summary>
    [Fact]
    public void CapturesUseTheRecordersValueDenyList()
    {
        var root = Directory.CreateTempSubdirectory("truestep-record-policy-");
        try
        {
            Assert.Equal(["OUTLOOK.EXE"], Recording.RecorderPolicy.ValueDenyFor(root.FullName));
            new Recording.RecorderPolicy(["EXCEL.EXE", "crm.exe"], ["OUTLOOK.EXE", "crm.exe"]).Save(root.FullName);
            var lines = File.ReadAllLines(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"));
            // no recorder running: the file is stale, captures use the conservative defaults
            Assert.Equal(["OUTLOOK.EXE"], Recording.RecorderPolicy.ValueDenyFor(root.FullName));
            Assert.DoesNotContain("crm.exe", ContextCommand.AllowedApps(Args.Parse(["context"]), lines, root.FullName));
            using (Recording.RecorderLock.TryAcquire(root.FullName))
            {
                var deny = Recording.RecorderPolicy.ValueDenyFor(root.FullName, ["bank.exe"]);
                Assert.True(deny.SetEquals(["OUTLOOK.EXE", "CRM.EXE", "bank.exe"]));
                Assert.True(ContextCommand.AllowedApps(Args.Parse(["context"]), lines, root.FullName).SetEquals(["EXCEL.EXE", "crm.exe"]));
            }
            var store = new Recording.RecordingStore(root.FullName);
            store.Purge();
            Assert.Null(Recording.RecorderPolicy.Load(root.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void CaptureMayReadOnlyApplicationsTheRecordingAllowed()
    {
        var lines = File.ReadAllLines(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"));
        var apps = ContextCommand.AllowedApps(Args.Parse(["context"]), lines);
        Assert.Contains("EXCEL.EXE", apps);
        Assert.Contains("excel.exe", apps); // case-insensitive
        Assert.DoesNotContain("KeePass.exe", apps);
        Assert.Equal(["notepad.exe"], ContextCommand.AllowedApps(Args.Parse(["context", "--allow", "notepad.exe"]), lines));
        var everything = new PrivacyOptions { AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase) };
        Assert.Equal("denied-app", ForegroundCapture.Refusal(@"C:\x\KeePass.exe", everything));
        Assert.Null(ForegroundCapture.Refusal("EXCEL.EXE", everything));
        Assert.Equal("not-allowed", ForegroundCapture.Refusal("x.exe", new PrivacyOptions { AllowedApps = apps }));
        Assert.True(ForegroundCapture.NameIsContent(50020, false, insideDocument: true));    // text in a page
        Assert.False(ForegroundCapture.NameIsContent(50000, false, insideDocument: false));  // a button's label
        Assert.True(ForegroundCapture.NameIsContent(50004, false, insideDocument: false));   // an edit's name
        var failed = ContextCommand.ToPack(CaptureResult.Failed("not-allowed"));
        Assert.Equal(Microsoft.FSharp.Core.FSharpOption<string>.Some("not-allowed"), failed.failure);
        Assert.Equal(CaptureResult.Failed("not-windows"), OperatingSystem.IsWindows() ? CaptureResult.Failed("not-windows")
            : ForegroundCapture.Capture(new CaptureTarget(1, 1, "EXCEL.EXE", null), new CaptureOptions { Privacy = everything }) with { Target = null });
    }

    /// <summary>A window of the asking process itself (the tray's own dialog) is never read, even with every application
    /// allowed: UI Automation calls into the caller's own windows go through its UI thread.</summary>
    [Fact]
    public void CaptureNeverReadsTheCallersOwnWindows()
    {
        var everything = new PrivacyOptions { AllowedApps = new(["*"], StringComparer.OrdinalIgnoreCase) };
        var own = new CaptureTarget(1, Environment.ProcessId, "truestep-record-tray.exe", "truestep-record - ask an AI");
        Assert.Equal(CaptureResult.Failed("own-window", own), ForegroundCapture.Capture(own, new CaptureOptions { Privacy = everything }));
    }
}
