using System.Threading.Channels;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop;
using Xunit;

namespace Wintrail.Collector.Tests;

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
        Assert.All(names, n => Assert.Contains(n, Reflection.FSharpCases<Wintrail.Schema.Source>()));
    }

    [Fact]
    public async Task OffWindowsTheWindowsSourcesSayUnavailableInsteadOfFailing()
    {
        if (OperatingSystem.IsWindows()) return;
        var sources = DesktopSources.Create(new DesktopContext(new DesktopOptions()));
        var ch = Channel.CreateUnbounded<RawEvent>();
        foreach (var s in sources) await s.RunAsync(ch.Writer, CancellationToken.None);
        Assert.All(sources, s => Assert.Equal(HealthState.Unavailable, s.Health.State));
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
