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

    [Fact]
    public void ExportWritesJsonlByDefaultAndOcelOrXesOnRequest()
    {
        var home = Directory.CreateTempSubdirectory("wintrail-export-");
        try
        {
            const string id = "rec-20261201-090000-7f3a";
            var dir = Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", id)).FullName;
            File.Copy(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"), Path.Combine(dir, "events.jsonl"));
            File.Copy(Path.Combine(Repo.Root, "samples", "elements-sample.json"), Path.Combine(dir, "elements.json"));
            string Out(string name) => Path.Combine(home.FullName, name);

            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", "--out", Out("a.jsonl")]));
            Assert.Equal(File.ReadAllText(Path.Combine(dir, "events.jsonl")), File.ReadAllText(Out("a.jsonl")));

            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", id, "--format", "ocel", "--out", Out("a.json")]));
            var ocel = File.ReadAllText(Out("a.json"));
            Assert.Contains("\"objectTypes\"", ocel, StringComparison.Ordinal);
            Assert.Contains("\"objectId\": \"rec-20261201-090000-7f3a:e31\"", ocel, StringComparison.Ordinal);
            Assert.DoesNotContain("recording_state", ocel, StringComparison.Ordinal);

            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", "--format", "xes", "--case", "day", "--include-recorder", "--out", Out("a.xes")]));
            var xes = System.Xml.Linq.XDocument.Load(Out("a.xes"));
            Assert.Equal("log", xes.Root!.Name.LocalName);
            Assert.Contains("recording_state", File.ReadAllText(Out("a.xes")), StringComparison.Ordinal);

            Assert.Equal(2, Program.Main(["--home", home.FullName, "export", "--format", "csv", "--out", Out("a.csv")]));
            Assert.False(File.Exists(Out("a.csv")));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }
}
