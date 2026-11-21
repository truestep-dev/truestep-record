using Wintrail.Cli;
using Xunit;

namespace Wintrail.Collector.Tests;

public class CliArgsTests
{
    [Fact]
    public void GlobalOptionsMayComeBeforeTheCommand()
    {
        var a = Args.Parse(["--home", "/tmp/x", "record", "--allow", "EXCEL.EXE, notepad.exe", "--folder", "a", "--folder", "b", "--read-values"]);
        Assert.Equal("record", a.Command);
        Assert.Equal("/tmp/x", a.Option("--home"));
        Assert.Equal(["EXCEL.EXE", "notepad.exe"], a.List("--allow"));
        Assert.Equal(["a", "b"], a.All("--folder"));
        Assert.True(a.Flag("--read-values"));
    }

    [Fact]
    public void ArgumentsAfterMcpGoToTheServerWithHomeForwarded()
    {
        var a = Args.Parse(["--home", "/tmp/x", "mcp", "--channels"]);
        Assert.Equal("mcp", a.Command);
        Assert.Equal(["--home", "/tmp/x", "--channels"], a.Rest);
    }

    [Fact]
    public void PositionalsAndMissingValues()
    {
        Assert.Equal(["rec-1"], Args.Parse(["purge", "rec-1", "--yes"]).Positional);
        Assert.Throws<ArgumentException>(() => Args.Parse(["view", "--since"]));
    }
}
