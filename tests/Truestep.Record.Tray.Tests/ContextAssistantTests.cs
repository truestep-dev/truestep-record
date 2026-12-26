using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Truestep.Record.Store;
using Xunit;

namespace Truestep.Record.Tray.Tests;

public class ContextAssistantTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 10, 0, TimeSpan.FromHours(9));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    private static RecordingStore SampleStore(TempDir dir)
    {
        const string id = "rec-20261201-090000-7f3a";
        Directory.CreateDirectory(Path.Combine(dir.Path, "recordings", id));
        File.Copy(Path.Combine(RepoRoot(), "samples", "events-sample.jsonl"), Path.Combine(dir.Path, "recordings", id, "events.jsonl"));
        return new RecordingStore(dir.Path);
    }

    [Fact]
    public void BuildsThePackFromTheLatestRecordingWithExclusions()
    {
        using var dir = new TempDir();
        var store = SampleStore(dir);
        var a = new ContextAssistant(store, () => new TraySettings());
        var o = a.Build(new ContextChoice { Goal = "このエラーを解決したい", Template = "error", Minutes = 120, Lang = "ja", Exclude = ["apps"] }, null, Now)!;
        Assert.Contains("[ユーザー記入] このエラーを解決したい", o.Pack.Markdown);
        Assert.Contains("（ユーザーが除外）", o.Pack.Markdown);
        Assert.Contains(o.Pack.Items, i => i.Id == "apps.excel.exe");   // still listed for the checkbox
        Assert.Equal("none", o.Capture);
        Assert.Null(new ContextAssistant(new RecordingStore(Path.Combine(dir.Path, "empty")), () => new TraySettings()).Build(new ContextChoice(), null, Now));
    }

    [Fact]
    public void FeedbackOnlyWhenEditedOrExcludedAndWithoutText()
    {
        using var dir = new TempDir();
        var store = SampleStore(dir);
        var a = new ContextAssistant(store, () => new TraySettings());
        var plain = a.Build(new ContextChoice { Goal = "g", Minutes = 120, Lang = "en" }, null, Now)!;
        Assert.Null(ContextAssistant.Feedback(plain, plain.Pack.Markdown.Replace("\n", "\r\n"), Now)); // CRLF from the text box is no edit
        Assert.Null(a.Record(plain, plain.Pack.Markdown, Now));

        var edited = plain.Pack.Markdown.Replace("## Recent actions\n\n", "## Recent actions\n\n- my own secret line\n");
        var f = ContextAssistant.Feedback(plain, edited, Now)!;
        Assert.True(f.Edited);
        Assert.Equal(["recent"], f.SectionsEdited);
        Assert.DoesNotContain("secret", f.ToJson());
        Assert.NotNull(a.Record(plain, edited, Now));

        var excluded = a.Build(new ContextChoice { Goal = "g", Minutes = 120, Lang = "en", Exclude = ["gaps.partial"] }, null, Now)!;
        var g = ContextAssistant.Feedback(excluded, excluded.Pack.Markdown, Now)!;
        Assert.False(g.Edited);
        Assert.Equal(["gaps.partial"], g.Excluded);
        Assert.Single(FeedbackLog.Read(store.Root, store.Keys).Lines);
    }

    [Fact]
    public void CaptureFailuresAreShownAndValuesFollowThePermission()
    {
        using var dir = new TempDir();
        var store = SampleStore(dir);
        var a = new ContextAssistant(store, () => new TraySettings());
        Assert.False(a.ValuesOn(DateTimeOffset.Now));
        store.Values.Start(5, DateTimeOffset.Now);
        Assert.True(a.ValuesOn(DateTimeOffset.Now));
        Assert.Equal("no-window", a.Capture(null, Now).Failure);
        var o = a.Build(new ContextChoice { Minutes = 120, Lang = "en" }, CaptureResult.Failed("not-allowed"), Now)!;
        Assert.Contains("The foreground window was not read (the application is not allowed for recording)", o.Pack.Markdown);
        var captured = new CaptureResult(new CaptureTarget(1, 2, "notepad.exe", "Untitled - Notepad"),
            [new CapturedNode(0, "Window", "Untitled - Notepad", null, null, null), new CapturedNode(1, "Document", null, null, "hello", null)], false, true, null);
        var withValues = a.Build(new ContextChoice { Minutes = 120, Lang = "en" }, captured, Now)!;
        Assert.Equal("values", withValues.Capture);
        Assert.Contains("Document = typed value \"hello\"", withValues.Pack.Markdown);
        Assert.Equal(["howto", "error", "improve"], ContextAssistant.Templates("ja").Select(t => t.Id));
        Assert.Equal("エラー相談", ContextAssistant.Templates("ja")[1].Title);
    }

    /// <summary>an exclusion made in the dialog keeps applying after more events arrive.</summary>
    [Fact]
    public void ExclusionsAreCarriedForwardAsEventsArrive()
    {
        using var dir = new TempDir();
        const string id = "rec-20261201-090000-7f3a";
        var events = Path.Combine(dir.Path, "recordings", id, "events.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(events)!);
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "samples", "events-sample.jsonl"));
        File.WriteAllLines(events, lines.Take(6));
        var store = new RecordingStore(dir.Path);
        store.GetOrCreateHashKey();                                    // ids are keyed with this installation's key
        var a = new ContextAssistant(store, () => new TraySettings());
        var exclusions = new ContextExclusions();
        var first = a.Build(new ContextChoice { Lang = "en", Exclude = exclusions.Ids.ToList() }, null, Now)!;
        var cells = first.Pack.Items.First(i => i.Section == "recent" && i.Text.Contains("cell changes")).Id;
        exclusions.Set(cells, excluded: true);                         // unchecked in the dialog
        File.WriteAllLines(events, lines.Take(30));                    // the user went on working
        var later = a.Build(new ContextChoice { Lang = "en", Exclude = exclusions.Ids.ToList() }, null, Now)!;
        Assert.Contains(cells, later.Pack.Excluded);
        Assert.DoesNotContain("cell changes: ", later.Pack.Markdown); // the recent-actions group (the workbook summary may still count them)
        exclusions.Set(cells, excluded: false);
        Assert.Empty(exclusions.Ids);
    }

    [Fact]
    public void TheIdKeyIsDerivedTheSameWayEverywhere()
    {
        using var dir = new TempDir();
        var store = new RecordingStore(dir.Path);
        Assert.Null(store.ContextIdKey());                             // no hash key yet: unkeyed ids
        var hashKey = store.GetOrCreateHashKey();
        Assert.Equal(Truestep.Record.Render.Context.ContextPack.IdKey(hashKey), store.ContextIdKey());
    }

    [Fact]
    public void CopiesAreMarkedForNoHistoryAndNoCloud() =>
        Assert.Equal(["CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"], ContextAssistant.PrivateClipboardFormats);

    [Fact]
    public void TrayShowsWhileValuesAreRecorded()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var i = new TrayInputs { Phase = RecorderPhase.Running, MayRecord = true, ValuesUntil = now.AddMinutes(14.5), Now = now };
        var m = TrayMenuState.From(i, TrayText.Japanese);
        Assert.Equal(TrayIconKind.RecordingValues, m.Icon);
        Assert.Equal("入力値を記録中（残り 15 分）", m.ValuesLine);
        Assert.Contains("入力値を記録中", m.Tooltip);
        Assert.True(m.Tooltip.Length <= TrayMenuState.MaxTooltip);
        Assert.True(m.CanStopValues);
        var paused = TrayMenuState.From(i with { Paused = true }, TrayText.Japanese);
        Assert.Null(paused.ValuesLine);
        Assert.False(paused.CanStartValues);
        var expired = TrayMenuState.From(i with { Now = now.AddMinutes(20) }, TrayText.English);
        Assert.Equal(TrayIconKind.Recording, expired.Icon);
        Assert.False(expired.CanStopValues);
        Assert.True(expired.CanStartValues);
    }
}
