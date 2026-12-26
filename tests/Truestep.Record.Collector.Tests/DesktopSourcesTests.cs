using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class DesktopSourcesTests
{
    [Fact]
    public void EverySchemaSourceOfTheDesktopIsRealAndNamedAfterASchemaCase()
    {
        var sources = DesktopSources.Create(new DesktopContext(new DesktopOptions()));
        var names = sources.Select(s => s.Name).ToList();
        Assert.Equal(
            [SourceNames.Uia, SourceNames.WinEvent, SourceNames.Msaa, SourceNames.Input, SourceNames.Clipboard, SourceNames.Session, SourceNames.Win32, SourceNames.FileSystem],
            names);
        Assert.All(names, n => Assert.Contains(n, Reflection.FSharpCases<Truestep.Record.Schema.Source>()));
    }

    [Fact]
    public async Task OffWindowsTheWindowsSourcesSayUnavailableInsteadOfFailing()
    {
        if (OperatingSystem.IsWindows()) return;
        var sources = DesktopSources.Create(new DesktopContext(new DesktopOptions()));
        var ch = Channel.CreateUnbounded<RawEvent>();
        foreach (var s in sources) await s.RunAsync(ch.Writer, CancellationToken.None);
        Assert.All(sources, s => Assert.Equal(s.Name == SourceNames.FileSystem ? HealthState.Disabled : HealthState.Unavailable, s.Health.State));
    }

    /// <summary>Starts every desktop source in the interactive session for two seconds and stops them again.</summary>
    [WindowsFact]
    public async Task SourcesStartAndStopOnWindows()
    {
        var ctx = new DesktopContext(new DesktopOptions());
        var sources = DesktopSources.Create(ctx);
        var ch = Channel.CreateUnbounded<RawEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var runs = sources.Select(s => Task.Run(() => s.RunAsync(ch.Writer, cts.Token))).ToList();
        await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(20));
        foreach (var s in sources.Where(s => s.Name != SourceNames.FileSystem && s.Name != SourceNames.Win32))
            Assert.True(s.Health.State is HealthState.Healthy or HealthState.Degraded, $"{s.Name}: {s.Health.State} {s.Health.Detail}");
    }
}

/// <summary>M6 (review): the hidden window's class was never unregistered and its name was per process, so the second
/// recording started by the tray app failed for the clipboard and session sources.</summary>
public class MessageLoopClassTests
{
    [Fact]
    public void EveryLoopRegistersItsOwnClassName()
    {
        var a = Truestep.Record.Collector.Sources.Desktop.Os.MessageLoop.WindowClassName("clipboard", 4242, 1);
        var b = Truestep.Record.Collector.Sources.Desktop.Os.MessageLoop.WindowClassName("clipboard", 4242, 2);
        Assert.NotEqual(a, b);
        Assert.StartsWith("truestep-record-clipboard-4242-", a);
    }

    /// <summary>Two recordings one after the other in one process: both hidden windows are created.</summary>
    [WindowsFact]
    public async Task ASecondLoopInTheSameProcessStarts()
    {
        for (int i = 0; i < 2; i++)
        {
            var loop = new Truestep.Record.Collector.Sources.Desktop.Os.MessageLoop("test");
            using var cts = new CancellationTokenSource();
            nint window = 0;
            var run = loop.RunAsync(l => { window = l.Window; return () => { }; }, (_, _, _) => null, cts.Token);
            await cts.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.NotEqual(0, window);
        }
    }
}
