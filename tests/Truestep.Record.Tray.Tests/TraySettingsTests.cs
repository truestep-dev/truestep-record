using System.Text.Json.Nodes;
using Truestep.Record.Store;
using Xunit;

namespace Truestep.Record.Tray.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "truestep-record-tray-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, true); }
}

public class TraySettingsTests
{
    [Fact]
    public void NoFileMeansDefaultsWithoutConsentAndValuesOff()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        var s = store.Load();
        Assert.Equal(Consent.NotAsked, s.Consent);
        Assert.False(s.MayRecord);
        Assert.False(s.ReadValues);
        Assert.Empty(s.ValueApps);
        Assert.Contains("EXCEL.EXE", s.AllowedApps);
        Assert.Equal(30, s.RetainDays);
        Assert.Null(store.LoadNote);
    }

    [Fact]
    public void WebSitesForTheBrowserProbeAreNoneByDefaultAndNormalized()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        Assert.Empty(store.Load().AllowedDomains);
        Assert.Empty(store.Load().ToRecorderConfig().AllowedDomains);
        store.Save(new TraySettings { AllowedDomains = ["https://Orders.Example.com/x", "*.intra.example", "*", "orders.example.com"], BrowserDialogs = true });
        var s = store.Load();
        Assert.Equal(["orders.example.com", "*.intra.example"], s.AllowedDomains);
        Assert.True(s.BrowserDialogs);
        Assert.Equal(["orders.example.com", "*.intra.example"], s.ToRecorderConfig().AllowedDomains);
        Assert.True(s.ToRecorderConfig().BrowserDialogs);
    }

    [Fact]
    public void CaptureLineageIsOnByDefaultAndCanBeTurnedOff()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        Assert.True(store.Load().CaptureLineage);
        Assert.True(store.Load().ToRecorderConfig().CaptureLineage);
        store.Save(new TraySettings { CaptureLineage = false });
        Assert.False(store.Load().CaptureLineage);
        Assert.False(store.Load().ToRecorderConfig().CaptureLineage);
    }

    [Fact]
    public void SaveAndLoadRoundTrip()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        var at = new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.FromHours(9));
        var s = new TraySettings
        {
            Consent = Consent.Accepted, ConsentAt = at, AllowedApps = ["EXCEL.EXE", "SampleOrderApp.exe"],
            ReadValues = true, ValueApps = ["SampleOrderApp.exe"], RetainDays = 7, MaxSizeMb = 200, Folders = [@"C:\Work"],
        };
        store.Save(s);
        var back = store.Load();
        Assert.Equal(Consent.Accepted, back.Consent);
        Assert.Equal(at, back.ConsentAt);
        Assert.Equal(s.AllowedApps, back.AllowedApps);
        Assert.True(back.ReadValues);
        Assert.Equal(s.ValueApps, back.ValueApps);
        Assert.Equal(7, back.RetainDays);
        Assert.Equal(200, back.MaxSizeMb);
        Assert.Equal(s.Folders, back.Folders);
        Assert.False(File.Exists(store.FilePath + ".tmp"));
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(store.FilePath))!["version"]!);
    }

    [Fact]
    public void NormalizeCleansUserInput()
    {
        var s = new TraySettings
        {
            AllowedApps = [" excel ", "EXCEL.EXE", "", "\"notepad.exe\"", "*"],
            ValueApps = ["sample"],
            Folders = [" C:\\a ", "c:\\A", ""],
            RetainDays = -5,
            MaxSizeMb = -1,
        }.Normalize();
        Assert.Equal(["excel.exe", "notepad.exe", "*"], s.AllowedApps);
        Assert.Equal(["sample.exe"], s.ValueApps);
        Assert.Equal(["C:\\a"], s.Folders);
        Assert.Equal(0, s.RetainDays);
        Assert.Equal(0, s.MaxSizeMb);
    }

    [Fact]
    public void SplitListAcceptsCommasSemicolonsAndNewLines()
    {
        Assert.Equal(["a.exe", "b.exe", "c.exe", "d.exe"], TraySettings.SplitList("a.exe, b.exe;c.exe\r\n d.exe\n"));
        Assert.Empty(TraySettings.SplitList(null));
    }

    [Fact]
    public void VersionlessHandWrittenFileIsMigrated()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, """{ "consent": true, "allowedApps": "EXCEL.EXE, notepad", "folders": "C:\\Work", "retainDays": 14 }""");
        var s = store.Load();
        Assert.Equal(Consent.Accepted, s.Consent);
        Assert.Equal(["EXCEL.EXE", "notepad.exe"], s.AllowedApps);
        Assert.Equal(["C:\\Work"], s.Folders);
        Assert.Equal(14, s.RetainDays);
        Assert.False(s.ReadValues);
        Assert.False(store.ReadOnly);
        store.Save(s);
        Assert.Equal(1, (int)JsonNode.Parse(File.ReadAllText(store.FilePath))!["version"]!);
    }

    [Fact]
    public void CorruptFileIsMovedAsideAndConsentIsAskedAgain()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, "{ not json");
        var s = store.Load();
        Assert.Equal(Consent.NotAsked, s.Consent);
        Assert.NotNull(store.LoadNote);
        Assert.False(File.Exists(store.FilePath));
        Assert.True(File.Exists(store.FilePath + ".bad"));
    }

    [Fact]
    public void WrongTypesCountAsCorrupt()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, """{ "version": 1, "consent": "Accepted", "allowedApps": [1, 2] }""");
        Assert.Equal(Consent.NotAsked, store.Load().Consent);
        Assert.NotNull(store.LoadNote);
    }

    [Fact]
    public void FileOfANewerVersionIsReadButNeverOverwritten()
    {
        using var dir = new TempDir();
        var store = new TraySettingsStore(dir.Path);
        File.WriteAllText(store.FilePath, """{ "version": 99, "consent": "Accepted", "allowedApps": ["EXCEL.EXE"], "futureThing": 1 }""");
        var s = store.Load();
        Assert.Equal(Consent.Accepted, s.Consent);
        Assert.True(store.ReadOnly);
        Assert.Throws<InvalidOperationException>(() => store.Save(s));
        Assert.Contains("futureThing", File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void RecorderConfigFollowsTheSettings()
    {
        var c = new TraySettings
        {
            AllowedApps = ["EXCEL.EXE"], ValueApps = ["EXCEL.EXE"], ReadValues = false, RetainDays = 5, MaxSizeMb = 10, Folders = ["C:\\Work"],
        }.ToRecorderConfig();
        Assert.Equal(["EXCEL.EXE"], c.AllowedApps);
        Assert.Empty(c.ValueApps);                   // values as text only when value reading is on
        Assert.False(c.ReadValues);
        Assert.Equal(new RetentionPolicy(5, 10L * 1024 * 1024), c.Retention);
        Assert.False(c.ResumeOnStart);               // a pause survives a restart of the tray app
        Assert.Equal(["C:\\Work"], c.Folders);

        var on = new TraySettings { ReadValues = true, ValueApps = ["EXCEL.EXE"] }.ToRecorderConfig();
        Assert.True(on.ReadValues);
        Assert.Equal(["EXCEL.EXE"], on.ValueApps);
    }
}
