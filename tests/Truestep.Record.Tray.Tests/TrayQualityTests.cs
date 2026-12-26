using Truestep.Record.Store;
using Xunit;

namespace Truestep.Record.Tray.Tests;

public class TrayQualityTests
{
    private const string Fixture = "rec-20261201-130000-q4w1";
    private const string Browser = "rec-20261201-100000-b3c1";

    private sealed class Reader : IRecordingReader
    {
        private readonly Dictionary<string, (List<string> Lines, string? Elements)> _r = new()
        {
            [Fixture] = (File.ReadAllLines(Path("tests", "Truestep.Record.Render.Tests", "fixtures", "quality.jsonl")).ToList(),
                         File.ReadAllText(Path("tests", "Truestep.Record.Render.Tests", "fixtures", "quality-elements.json"))),
            [Browser] = (File.ReadAllLines(Path("samples", "browser-sample.jsonl")).ToList(), null),
        };
        public string Root => "/nowhere";
        public IReadOnlyList<RecordingInfo> List() => [];
        public IReadOnlyList<string> Ids() => _r.Keys.Order().ToList();
        public bool Exists(string id) => _r.ContainsKey(id);
        public RecordingLines ReadEvents(string id, long afterSeq = 0) => new(_r[id].Lines, 0);
        public long LastSeq(string id) => _r[id].Lines.Count;
        public string? ReadElementsJson(string id) => _r[id].Elements;
    }

    private static string Path(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(System.IO.Path.Combine(d.FullName, "global.json"))) return System.IO.Path.Combine([d.FullName, .. parts]);
        throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public void AStoppedRecordingWithRowsGivesANoticeInTheTrayLanguage()
    {
        var reader = new Reader();
        var ja = TrayQuality.Check(reader, Fixture, TrayText.Japanese.Language);
        Assert.NotNull(ja);
        Assert.Equal(8, ja.Count);
        Assert.StartsWith("観測品質:", ja.Text);
        Assert.Equal("観測品質: 8 件の要確認。クリックでレポートを開きます。", TrayText.Japanese.QualityBalloon(ja.Count));
        var en = TrayQuality.Check(reader, Fixture, TrayText.English.Language)!;
        Assert.StartsWith("observation quality:", en.Text);
        Assert.Null(TrayQuality.Check(reader, Browser, "en"));      // nothing to check: no balloon
        Assert.Null(TrayQuality.Check(reader, "rec-gone", "en"));    // purged meanwhile
    }

    [Fact]
    public void TheReportIsATempFileNamedAfterTheRecording()
    {
        var temp = new TrayTempFiles(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "truestep-record-quality-test-" + Guid.NewGuid().ToString("N")));
        try
        {
            var notice = TrayQuality.Check(new Reader(), Fixture, "en")!;
            var path = TrayQuality.Write(temp, notice);
            Assert.Equal(System.IO.Path.Combine(temp.Directory, $"truestep-record-quality-{Fixture}.txt"), path);
            Assert.Contains("\r\n", File.ReadAllText(path));
            Assert.Throws<ArgumentException>(() => temp.QualityFile("..\\..\\evil"));
            var older = temp.QualityFile("rec-20261130-090000-aaaa");
            File.WriteAllText(older, "old");
            TrayQuality.Write(temp, notice);
            Assert.False(File.Exists(older));                     // one report at a time
            Assert.True(File.Exists(path));
            Assert.Null(temp.Clean());
            Assert.False(File.Exists(path));
        }
        finally { temp.Clean(); }
    }

    [Fact]
    public void MenuOffersStopStartAndTheReport()
    {
        var running = TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Running, MayRecord = true }, TrayText.English);
        Assert.True(running.CanStop);
        Assert.False(running.CanStart);
        Assert.Null(running.QualityLine);
        var stopped = TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Stopped, MayRecord = true, QualityToCheck = 3 }, TrayText.Japanese);
        Assert.False(stopped.CanStop);
        Assert.True(stopped.CanStart);
        Assert.Equal("観測品質: 3 件の要確認 — 開く", stopped.QualityLine);
        Assert.Null(TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Stopped, MayRecord = true, QualityToCheck = 0 }, TrayText.English).QualityLine);
        Assert.False(TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Stopped, MayRecord = false }, TrayText.English).CanStart);
    }

    [Fact]
    public void OnlyTheSegmentSinceTheLastStartCounts()
    {
        var reader = new Reader();
        var lines = reader.ReadEvents(Fixture).Lines;
        var restarted = lines.Append(lines[0].Replace("\"seq\":1,", "\"seq\":100,")).ToList();
        var segment = new SegmentReader(restarted);
        Assert.Null(TrayQuality.Check(segment, Fixture, "en"));    // nothing since the restart
    }

    private sealed class SegmentReader(List<string> lines) : IRecordingReader
    {
        public string Root => "/nowhere";
        public IReadOnlyList<RecordingInfo> List() => [];
        public IReadOnlyList<string> Ids() => [Fixture];
        public bool Exists(string id) => id == Fixture;
        public RecordingLines ReadEvents(string id, long afterSeq = 0) => new(lines, 0);
        public long LastSeq(string id) => lines.Count;
        public string? ReadElementsJson(string id) => null;
    }
}
