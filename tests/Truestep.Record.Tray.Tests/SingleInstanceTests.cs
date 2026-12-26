using Xunit;

namespace Truestep.Record.Tray.Tests;

/// <summary>Found on Windows: a second instance showed an empty top-level "truestep-record" window and did not exit within 3 s.</summary>
public class SingleInstanceTests
{
    [Fact]
    public void OnlyTheFirstInstanceRuns()
    {
        Assert.Equal(SingleInstance.Action.Run, SingleInstance.Decide(ownsMutex: true, signalled: false));
        Assert.Equal(SingleInstance.Action.ExitSignalled, SingleInstance.Decide(false, true));
        Assert.Equal(SingleInstance.Action.ExitQuietly, SingleInstance.Decide(false, false));   // never a window of its own
    }

    [Fact]
    public void NamesArePerDataDirectoryAndCaseInsensitive()
    {
        var a = SingleInstance.Names(@"C:\Users\me\AppData\Local\truestep-record");
        Assert.Equal(a, SingleInstance.Names(@"c:\users\ME\appdata\local\truestep-record\"));
        Assert.NotEqual(a, SingleInstance.Names(@"D:\other"));
        Assert.StartsWith(@"Local\truestep-record-tray-", a.mutex);
        Assert.Equal(a.mutex + "-show", a.showEvent);
    }

    [Fact]
    public void ASecondInstanceSignalsTheRunningOneAndCanExit()
    {
        if (!OperatingSystem.IsWindows()) { Assert.False(SingleInstance.Signal("x")); return; } // named events: Windows only
        var name = "truestep-record-tray-test-" + Guid.NewGuid().ToString("N");
        Assert.False(SingleInstance.Signal(name));                    // nobody listening yet
        using var shown = new SemaphoreSlim(0);
        using (SingleInstance.Listen(name, onShow: () => shown.Release()))
        {
            Assert.True(SingleInstance.Signal(name));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(30)));
            Assert.True(SingleInstance.Signal(name));                 // every further start is reported
            Assert.True(shown.Wait(TimeSpan.FromSeconds(30)));
        }
        Assert.False(SingleInstance.Signal(name));                    // the listener is gone with the first instance
    }
}

/// <summary>Review 2, minor 4: the timeline temp file was not deleted on sign-out or after a crash.</summary>
public class TrayTempFilesTests
{
    [Fact]
    public void TimelineFilesAreCleanedUpCompletely()
    {
        var t = new TrayTempFiles(Path.Combine(Path.GetTempPath(), "truestep-record-temp-test-" + Guid.NewGuid().ToString("N")));
        var f = t.TimelineFile(new DateTimeOffset(2026, 11, 21, 9, 0, 0, TimeSpan.Zero));
        File.WriteAllText(f, "#1 focus 'Invoice' ...");
        Assert.EndsWith("truestep-record-2026-11-21.txt", f);
        Assert.Null(t.Clean());
        Assert.False(Directory.Exists(t.Directory));
        Assert.Null(t.Clean());                                                 // nothing to delete: fine
        Assert.Equal(Path.Combine(Path.GetTempPath(), "truestep-record"), TrayTempFiles.Default().Directory);
    }
}
