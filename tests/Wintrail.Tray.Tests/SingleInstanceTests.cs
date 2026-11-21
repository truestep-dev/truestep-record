using Xunit;

namespace Wintrail.Tray.Tests;

/// <summary>VM tray check: a second instance showed an empty top-level "wintrail" window and did not exit within 3 s.</summary>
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
        var a = SingleInstance.Names(@"C:\Users\me\AppData\Local\wintrail");
        Assert.Equal(a, SingleInstance.Names(@"c:\users\ME\appdata\local\wintrail\"));
        Assert.NotEqual(a, SingleInstance.Names(@"D:\other"));
        Assert.StartsWith(@"Local\wintrail-tray-", a.mutex);
        Assert.Equal(a.mutex + "-show", a.showEvent);
    }

    [Fact]
    public void ASecondInstanceSignalsTheRunningOneAndCanExit()
    {
        if (!OperatingSystem.IsWindows()) { Assert.False(SingleInstance.Signal("x")); return; } // named events: Windows only
        var name = "wintrail-tray-test-" + Guid.NewGuid().ToString("N");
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
