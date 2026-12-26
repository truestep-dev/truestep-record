using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Store;
using Xunit;

namespace Truestep.Record.Tray.Tests;

public class RecorderControllerTests
{
    private sealed class FakeSession(string id, Func<CancellationToken, Task>? run = null) : IRecordingSession
    {
        public string Id { get; } = id;
        public List<string> Marks { get; } = [];
        public bool Disposed { get; private set; }
        public bool Ran { get; private set; }
        public HealthState State { get; set; } = HealthState.Healthy;
        public HealthState StoreState { get; set; } = HealthState.Healthy;

        public async Task RunAsync(CancellationToken ct)
        {
            Ran = true;
            if (run != null) { await run(ct); return; }
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        }

        public void Mark(string label) => Marks.Add(label);
        public IReadOnlyList<(string Source, HealthState State, string? Detail)> Health() =>
            [("Com", HealthState.Healthy, null), ("Uia", State, State == HealthState.Healthy ? null : "not available"),
             (Truestep.Record.Collector.Recording.Recorder.StoreHealthName, StoreState, StoreState == HealthState.Healthy ? null : "disk full")];
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task StartMarkStop()
    {
        var logs = new List<string>();
        var session = new FakeSession("rec-1");
        using var c = new RecorderController(() => session, logs.Add);
        Assert.Equal(RecorderPhase.Stopped, c.Phase);
        Assert.False(c.Mark("too early"));
        Assert.Equal(RecorderPhase.Running, c.Start());
        Assert.Equal(RecorderPhase.Running, c.Start()); // idempotent: still one session
        Assert.Equal("rec-1", c.RecordingId);
        Assert.True(c.Mark("invoice 1 done"));
        Assert.Equal(["invoice 1 done"], session.Marks);
        Assert.Empty(c.Problems());
        session.State = HealthState.Degraded;
        Assert.Empty(c.Problems());                       // a source with occasional errors still sees
        session.StoreState = HealthState.Degraded;
        Assert.Equal(["Store (disk full)"], c.Problems()); // events cannot be stored
        session.StoreState = HealthState.Healthy;
        session.State = HealthState.Disabled;
        Assert.Empty(c.Problems());                       // turned off by the settings (no folder, Excel not allowed): not a problem
        session.State = HealthState.Unavailable;
        Assert.Equal(["Uia (not available)"], c.Problems());
        await c.StopAsync();
        Assert.True(session.Disposed);
        Assert.Equal(RecorderPhase.Stopped, c.Phase);
        Assert.Null(c.RecordingId);
        Assert.Empty(c.Problems());
    }

    [Fact]
    public void BusyWhenAnotherRecorderHoldsTheStore()
    {
        using var c = new RecorderController(() => null, _ => { });
        Assert.Equal(RecorderPhase.Busy, c.Start());
        Assert.False(c.Mark("x"));
    }

    [Fact]
    public async Task OpenFailureAndRunFailureAreReportedAndRestartRecovers()
    {
        int opened = 0;
        using var c = new RecorderController(() =>
        {
            opened++;
            if (opened == 1) throw new IOException("disk full");
            if (opened == 2) return new FakeSession("rec-2", _ => throw new InvalidOperationException("source exploded"));
            return new FakeSession("rec-3");
        }, _ => { });
        Assert.Equal(RecorderPhase.Failed, c.Start());
        Assert.Equal("disk full", c.Error);

        Assert.Equal(RecorderPhase.Running, await c.RestartAsync());
        // the session fails on its own task: wait for it (bounded generously; parallel test runs load the machine)
        for (var until = DateTime.UtcNow.AddSeconds(30); c.Phase != RecorderPhase.Failed && DateTime.UtcNow < until;) await Task.Delay(20);
        Assert.Equal(RecorderPhase.Failed, c.Phase);
        Assert.Equal("source exploded", c.Error);

        Assert.Equal(RecorderPhase.Running, await c.RestartAsync());
        Assert.Equal("rec-3", c.RecordingId);
        Assert.Null(c.Error);
    }

    [Fact]
    public async Task RestartGivesANewRecording()
    {
        int n = 0;
        var sessions = new List<FakeSession>();
        using var c = new RecorderController(() => { var s = new FakeSession($"rec-{++n}"); sessions.Add(s); return s; }, _ => { });
        c.Start();
        await c.RestartAsync();
        Assert.Equal("rec-2", c.RecordingId);
        Assert.True(sessions[0].Disposed);
        Assert.False(sessions[1].Disposed);
    }
}

public class TrayDataTests
{
    private static readonly DateTimeOffset Today = new(2026, 11, 21, 9, 0, 0, TimeSpan.FromHours(9));

    private static string Line(long seq, DateTimeOffset t, string verb = "mark") =>
        $$"""{"seq":{{seq}},"t":"{{t:yyyy-MM-ddTHH:mm:ss.fffzzz}}","verb":"{{verb}}"}""";

    private sealed class FakeReader(Dictionary<string, List<string>> recordings) : IRecordingReader
    {
        public string Root => "/nowhere";
        public IReadOnlyList<RecordingInfo> List() => recordings.OrderBy(r => r.Key).Select(r =>
        {
            var ts = r.Value.Select(l => EventRow.Parse(l).T).ToList();
            return new RecordingInfo(r.Key, "store", r.Value.Count, 0, ts.FirstOrDefault(), ts.LastOrDefault(), null);
        }).ToList();
        public IReadOnlyList<string> Ids() => recordings.Keys.Order().ToList();
        public bool Exists(string id) => recordings.ContainsKey(id);
        public RecordingLines ReadEvents(string id, long afterSeq = 0) => new(recordings[id], 0);
        public long LastSeq(string id) => recordings[id].Count;
        public string? ReadElementsJson(string id) => null;
    }

    [Fact]
    public void TodayTimelineCoversRecordingsWithEventsSinceMidnightOnly()
    {
        var reader = new FakeReader(new()
        {
            ["rec-a"] = [Line(1, Today.AddDays(-2)), Line(2, Today.AddDays(-2).AddHours(1))],
            ["rec-b"] = [Line(1, Today.AddDays(-1).AddHours(14)), Line(2, Today.AddHours(-1)), Line(3, Today)], // ran overnight
            ["rec-c"] = [Line(1, Today.AddHours(1))],
        });
        var rendered = new List<IReadOnlyList<string>>();
        var text = TrayData.TodayTimeline(reader, Today.AddHours(2), lines => { rendered.Add(lines); return $"[{lines.Count} lines]"; });
        Assert.Equal("# rec-b\n[2 lines]\n\n# rec-c\n[1 lines]\n", text);
        Assert.Equal(2, rendered.Count);
    }

    [Fact]
    public void NothingTodayIsNull()
    {
        var reader = new FakeReader(new() { ["rec-a"] = [Line(1, Today.AddDays(-2))] });
        Assert.Null(TrayData.TodayTimeline(reader, Today, _ => "x"));
    }

    [Fact]
    public void RealRendererAcceptsTheSample()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "samples", "events-sample.jsonl")).ToList();
        var day = EventRow.Parse(lines[0]).T;
        var reader = new FakeReader(new() { ["rec-sample"] = lines });
        var text = TrayData.TodayTimeline(reader, day, l => Truestep.Record.Render.TextFormat.TextFormatter.RenderJsonl(l, 0));
        Assert.NotNull(text);
        Assert.StartsWith("# rec-sample\n", text);
    }

    [Fact]
    public void ExportWritesJsonlOcelAndXes()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "samples", "events-sample.jsonl")).ToList();
        var reader = new FakeReader(new() { ["rec-sample"] = lines });
        using var dir = new TempDir();
        foreach (var f in Enum.GetValues<ExportFormat>())
        {
            var path = Path.Combine(dir.Path, "out" + TrayData.Extension(f));
            Assert.Equal(lines.Count, TrayData.Export(reader, "rec-sample", f, path));
            var text = File.ReadAllText(path);
            switch (f)
            {
                case ExportFormat.Jsonl: Assert.Equal(string.Join("\n", lines) + "\n", text); break;
                case ExportFormat.Ocel: Assert.Contains("\"objectTypes\"", text); break;
                case ExportFormat.Xes: Assert.Contains("<log", text); break;
            }
        }
    }

    [Fact]
    public void RecentRecordingsNewestFirst()
    {
        var reader = new FakeReader(new() { ["rec-1"] = [], ["rec-3"] = [], ["rec-2"] = [] });
        Assert.Equal(["rec-3", "rec-2"], TrayData.RecentRecordings(reader, 2));
    }

    [Fact]
    public void LogRotatesAtItsLimit()
    {
        using var dir = new TempDir();
        var log = new TrayLog(Path.Combine(dir.Path, "tray.log"), maxBytes: 100);
        for (int i = 0; i < 10; i++) log.Write(new string('x', 30));
        Assert.True(File.Exists(log.FilePath + ".1"));
        Assert.True(new FileInfo(log.FilePath).Length < 200);
    }

    [Fact]
    public void LogMessagesLosePaths()
    {
        using var dir = new TempDir();
        var log = new TrayLog(Path.Combine(dir.Path, "tray.log"));
        log.Write(@"element table: Could not find a part of the path 'C:\Users\someone\AppData\Local\truestep-record\x.json'.");
        var text = File.ReadAllText(log.FilePath);
        Assert.Contains("element table: Could not find a part of the path '[path]'.", text);
        Assert.DoesNotContain("someone", text);
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }
}
