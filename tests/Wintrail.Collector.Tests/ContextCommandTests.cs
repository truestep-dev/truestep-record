using Wintrail.Cli;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop.Os;
using Xunit;

namespace Wintrail.Collector.Tests;

public class ContextCommandTests
{
    [Fact]
    public void ContextPrintsAPackAndKeepsExclusionsAsLocalFeedback()
    {
        var home = Directory.CreateTempSubdirectory("wintrail-context-");
        try
        {
            const string id = "rec-20261201-090000-7f3a";
            Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", id));
            File.Copy(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"), Path.Combine(home.FullName, "recordings", id, "events.jsonl"));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "context", "--goal", "fix it", "--template", "error", "--minutes", "120", "--lang", "en", "--items"]));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "context", "--goal", "fix it", "--minutes", "120", "--exclude", "apps.excel.exe,data.clip.9"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "context", "--template", "nope"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "context", "--minutes", "0"]));
            var store = new Recording.RecordingStore(home.FullName);
            var line = Assert.Single(Wintrail.Store.FeedbackLog.Read(store.Root, store.Keys).Lines);
            var json = System.Text.Json.Nodes.JsonNode.Parse(line)!;
            Assert.Equal(["apps.excel.exe", "data.clip.9"], json["excluded"]!.AsArray().Select(x => (string)x!).Order());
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
            Sources.Desktop.ClipboardPolicy.Decide(["CF_UNICODETEXT", .. ClipboardText.PrivateFormats], 0, 0, true, "wintrail.exe"));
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
}
