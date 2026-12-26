using System.Globalization;
using Xunit;

namespace Truestep.Record.Tray.Tests;

public class TrayMenuStateTests
{
    private static readonly TrayText En = TrayText.English;

    private static TrayInputs Running(bool paused = false) => new()
    {
        Phase = RecorderPhase.Running, MayRecord = true, Paused = paused, EventsToday = 1234, Bytes = 5 * 1024 * 1024,
    };

    [Fact]
    public void RecordingAllowsPauseAndMark()
    {
        var m = TrayMenuState.From(Running(), En);
        Assert.Equal(TrayIconKind.Recording, m.Icon);
        Assert.Equal("Recording", m.StatusLine);
        Assert.True(m.CanPause);
        Assert.False(m.CanResume);
        Assert.True(m.CanMark);
        Assert.False(m.CanRetry);
        Assert.Contains("5.0 MB", m.TodayLine);
        Assert.StartsWith("truestep-record: Recording", m.Tooltip);
    }

    [Fact]
    public void PausedAllowsOnlyResume()
    {
        var m = TrayMenuState.From(Running(paused: true), En);
        Assert.Equal(TrayIconKind.Paused, m.Icon);
        Assert.Equal("Paused", m.StatusLine);
        Assert.False(m.CanPause);
        Assert.True(m.CanResume);
        Assert.False(m.CanMark); // a mark would be discarded while paused
    }

    [Fact]
    public void TimedPauseShowsItsEnd()
    {
        var until = new DateTimeOffset(2026, 11, 21, 10, 45, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 21, 10, 45, 0)));
        var m = TrayMenuState.From(Running(paused: true) with { PausedUntil = until }, En);
        Assert.Equal("Paused until 10:45", m.StatusLine);
        Assert.Equal("10:45 まで一時停止中", TrayMenuState.From(Running(paused: true) with { PausedUntil = until }, TrayText.Japanese).StatusLine);
    }

    [Fact]
    public void UnavailableSourceIsAnErrorButRecordingContinues()
    {
        var m = TrayMenuState.From(Running() with { Problems = ["Uia (UI Automation not available)"] }, En);
        Assert.Equal(TrayIconKind.Error, m.Icon);
        Assert.Equal("Recording", m.StatusLine);
        Assert.Contains("Uia", m.ProblemLine);
        Assert.True(m.CanPause);
    }

    [Fact]
    public void NotRecordingStates()
    {
        var none = TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Stopped, MayRecord = false }, En);
        Assert.Equal(TrayIconKind.Idle, none.Icon);
        Assert.Equal(En.NotRecordingNoConsent, none.StatusLine);
        Assert.False(none.CanPause || none.CanResume || none.CanMark || none.CanRetry);

        var busy = TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Busy, MayRecord = true }, En);
        Assert.Equal(TrayIconKind.Idle, busy.Icon);
        Assert.True(busy.CanRetry);

        var failed = TrayMenuState.From(new TrayInputs { Phase = RecorderPhase.Failed, MayRecord = true, Error = "disk full" }, En);
        Assert.Equal(TrayIconKind.Error, failed.Icon);
        Assert.Equal("disk full", failed.ProblemLine);
        Assert.True(failed.CanRetry);
        Assert.False(failed.CanPause);
    }

    [Fact]
    public void TooltipFitsTheWindowsLimit()
    {
        var many = Enumerable.Range(0, 30).Select(i => $"Source{i} (some long detail about why)").ToList();
        var m = TrayMenuState.From(Running() with { Problems = many }, En);
        Assert.True(m.Tooltip.Length <= TrayMenuState.MaxTooltip);
        Assert.EndsWith("…", m.Tooltip);
    }

    [Fact]
    public void TextFollowsTheUiCulture()
    {
        Assert.Same(TrayText.Japanese, TrayText.For(new CultureInfo("ja-JP")));
        Assert.Same(TrayText.English, TrayText.For(new CultureInfo("en-US")));
        Assert.Same(TrayText.English, TrayText.For(new CultureInfo("de-DE")));
        Assert.Same(TrayText.English, TrayText.For(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void BothLanguagesHaveEveryText()
    {
        foreach (var t in new[] { TrayText.English, TrayText.Japanese })
            foreach (var p in typeof(TrayText).GetProperties().Where(p => p.PropertyType == typeof(string)))
                Assert.False(string.IsNullOrWhiteSpace((string?)p.GetValue(t)), $"{t.Language}: {p.Name}");
        Assert.Contains("EXCEL.EXE", TrayText.Japanese.ConsentBody(["EXCEL.EXE"], false, []));
        Assert.Contains("スクリーンショット", TrayText.Japanese.ConsentBody([], false, []));
        Assert.Contains("screenshots", TrayText.English.ConsentBody([], false, []));
        // the promise is exact: documents and values are recorded only inside a value window the user starts
        Assert.Contains("value reading for an application in Settings", TrayText.English.ConsentBody([], false, []));
        Assert.Contains("kept 7 days by default", TrayText.English.ConsentBody([], false, []));
        Assert.Contains("設定でアプリの値の", TrayText.Japanese.ConsentBody([], false, []));
        Assert.Contains("既定で 7 日間保存", TrayText.Japanese.ConsentBody([], false, []));
        // the value-reading setting as it is
        Assert.Contains("Now: value reading is off.", TrayText.English.ConsentBody([], false, []));
        Assert.Contains("values are recorded masked", TrayText.English.ConsentBody([], true, []));
        Assert.Contains("values in SampleOrderApp.exe are recorded as text", TrayText.English.ConsentBody([], true, ["SampleOrderApp.exe"]));
        Assert.Contains("値の読み取りはオフです", TrayText.Japanese.ConsentBody([], false, []));
        Assert.Contains("値は伏せ字", TrayText.Japanese.ConsentBody([], true, []));
        Assert.Contains("SampleOrderApp.exe の値は文字のまま", TrayText.Japanese.ConsentBody([], true, ["SampleOrderApp.exe"]));
        Assert.DoesNotContain("off now", TrayText.English.ConsentBody([], true, []));
        Assert.Contains("document contents", TrayText.English.ValuesStarted);
        Assert.Contains("文書の中身", TrayText.Japanese.ValuesStarted);
    }

    [Theory]
    [InlineData(512, "0.5 KB")]
    [InlineData(5 * 1024 * 1024, "5.0 MB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3.00 GB")]
    public void Sizes(long bytes, string text) => Assert.Equal(text, TrayText.Size(bytes));
}

public class IconPixelsTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(32)]
    public void EveryStateHasADistinctIconWithTransparentCorners(int size)
    {
        var icons = Enum.GetValues<TrayIconKind>().Select(k => IconPixels.Render(k, size)).ToList();
        foreach (var px in icons)
        {
            Assert.Equal(size * size, px.Length);
            Assert.Equal(0u, px[0] >> 24);                 // top-left corner transparent
            Assert.Contains(px, p => p >> 24 == 0xFF);     // something opaque
        }
        for (int i = 0; i < icons.Count; i++)
            for (int j = i + 1; j < icons.Count; j++)
                Assert.NotEqual(icons[i], icons[j]);
    }

    [Fact]
    public void IcoFileHasOneImagePerSize()
    {
        var ico = IconPixels.ToIco(TrayIconKind.Recording, [16, 32]);
        Assert.Equal([0, 0, 1, 0, 2, 0], ico[..6]);
        Assert.Equal(16, ico[6]);
        Assert.Equal(32, ico[6 + 16]);
        int size16 = BitConverter.ToInt32(ico, 6 + 8), offset16 = BitConverter.ToInt32(ico, 6 + 12);
        int offset32 = BitConverter.ToInt32(ico, 6 + 16 + 12);
        Assert.Equal(6 + 32, offset16);
        Assert.Equal(40 + 16 * 16 * 4 + 4 * 16, size16);
        Assert.Equal(offset16 + size16, offset32);
        Assert.Equal(40, BitConverter.ToInt32(ico, offset16));       // BITMAPINFOHEADER
        Assert.Equal(32, BitConverter.ToInt32(ico, offset16 + 8));   // height doubled (XOR + AND)
        Assert.Equal(ico.Length, offset32 + 40 + 32 * 32 * 4 + 4 * 32);
    }

    [Fact]
    public void RecordingIsRedAndPausedIsNot()
    {
        static (uint r, uint g, uint b) Center(TrayIconKind k)
        {
            var px = IconPixels.Render(k, 16);
            var c = px[8 * 16 + 4]; // left of the centre: inside the disc, beside the pause bars
            return ((c >> 16) & 0xFF, (c >> 8) & 0xFF, c & 0xFF);
        }
        var rec = Center(TrayIconKind.Recording);
        Assert.True(rec.r > 180 && rec.g < 80 && rec.b < 80);
        var paused = Center(TrayIconKind.Paused);
        Assert.True(Math.Abs((int)paused.r - (int)paused.g) < 20); // grey
    }
}

public class StartupRegistrationTests
{
    private sealed class FakeRunKey : IRunKey
    {
        public Dictionary<string, string> Values { get; } = [];
        public string? Get(string name) => Values.GetValueOrDefault(name);
        public void Set(string name, string command) => Values[name] = command;
        public void Delete(string name) => Values.Remove(name);
    }

    [Fact]
    public void EnableWritesAQuotedCommandAndDisableRemovesIt()
    {
        var key = new FakeRunKey();
        var r = new StartupRegistration(key, @"C:\Program Files\truestep-record\truestep-record-tray.exe");
        Assert.False(r.IsEnabled);
        r.Enable();
        Assert.Equal("\"C:\\Program Files\\truestep-record\\truestep-record-tray.exe\"", key.Values["truestep-record"]);
        Assert.True(r.IsEnabled);
        r.Set(false);
        Assert.False(r.IsEnabled);
        Assert.Empty(key.Values);
        r.Disable(); // idempotent
    }

    [Fact]
    public void CustomDataDirectoryIsPassedOn()
    {
        var key = new FakeRunKey();
        var r = new StartupRegistration(key, @"C:\w\truestep-record-tray.exe", home: @"D:\trail data");
        r.Enable();
        Assert.Equal("\"C:\\w\\truestep-record-tray.exe\" --home \"D:\\trail data\"", key.Values["truestep-record"]);
    }

    [Fact]
    public void AValuePointingAtAnotherCopyCountsAsOff()
    {
        var key = new FakeRunKey();
        key.Set("truestep-record", "\"C:\\old\\truestep-record-tray.exe\"");
        var r = new StartupRegistration(key, @"C:\new\truestep-record-tray.exe");
        Assert.False(r.IsEnabled);
        r.Enable();
        Assert.True(r.IsEnabled);
    }
}
