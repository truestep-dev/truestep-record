using Truestep.Record.Cli;
using Xunit;

namespace Truestep.Record.Collector.Tests;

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

    [Theory]
    [InlineData("--version")]
    [InlineData("-V")]
    public void VersionIsACommandNotAnOptionWithAValue(string flag)
    {
        Assert.Equal(flag, Args.Parse([flag]).Command);
        Assert.Equal(flag, Args.Parse(["--home", "/tmp/x", flag]).Command);
        var after = Args.Parse(["record", flag, "--allow", "a.exe"]);           // after a command: still the version
        Assert.True(after.Flag("--version"));
        Assert.Equal(["a.exe"], after.List("--allow"));
        Assert.Empty(after.Positional);
        Assert.Equal(["--version"], Args.Parse(["mcp", flag == "-V" ? "--version" : flag]).Rest); // the MCP server's own arguments
        Assert.False(string.IsNullOrWhiteSpace(Program.Version));
    }

    [Fact]
    public void PositionalsAndMissingValues()
    {
        Assert.Equal(["rec-1"], Args.Parse(["purge", "rec-1", "--yes"]).Positional);
        Assert.Throws<ArgumentException>(() => Args.Parse(["view", "--since"]));
    }

    [Theory]
    [InlineData("view", "--since", "abc")]
    [InlineData("view", "--since", "-1")]
    [InlineData("view", "--budget", "1e3")]
    [InlineData("view", "--budget", "99999999999")]
    [InlineData("record", "--duration", "ten")]
    [InlineData("record", "--duration", "0")]
    [InlineData("record", "--duration", "99999999")]
    [InlineData("prune", "--retain-days", "x")]
    public void BadNumbersAreUsageErrors(string command, string option, string value)
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-cli-");
        var err = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            Assert.Equal(2, Program.Main(["--home", home.FullName, command, option, value]));
        }
        finally
        {
            Console.SetError(err);
            home.Delete(true);
        }
        Assert.Contains($"{option} needs a whole number", captured.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", captured.ToString(), StringComparison.Ordinal); // no stack trace
    }

    [Theory]
    [InlineData(".\\whoami.exe", "not a relative path")]
    [InlineData("no-such-program-truestep-record", "was not found on PATH")]
    public void ARefusedThenProgramPrintsOnlyTheReason(string program, string reason)
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-cli-");
        var err = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            Assert.Equal(2, Program.Main(["--home", home.FullName, "report", "quality", "--then", program]));
        }
        finally
        {
            Console.SetError(err);
            home.Delete(true);
        }
        var text = captured.ToString();
        Assert.Contains(reason, text, StringComparison.Ordinal);
        Assert.StartsWith("truestep-record: --then", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void ADamagedStoreIsACleanError()
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-cli-");
        var err = Console.Error;
        var captured = new StringWriter();
        try
        {
            File.WriteAllBytes(Path.Combine(home.FullName, "record.db"), System.Text.Encoding.ASCII.GetBytes(new string('x', 4096)));
            Console.SetError(captured);
            Assert.Equal(1, Program.Main(["--home", home.FullName, "status"]));
        }
        finally
        {
            Console.SetError(err);
            home.Delete(true);
        }
        Assert.Contains("truestep-record: the store could not be used", captured.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExportWritesJsonlByDefaultAndOcelOrXesOnRequest()
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-export-");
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
            Assert.Equal(2, Program.Main(["--home", home.FullName, "export", "--format", "ocel", "--elements", Out("e.json"), "--out", Out("x.json")]));

            // the same recording from the store (events and element table imported) exports identically in every format
            Assert.Equal(0, Program.Main(["--home", home.FullName, "migrate"]));
            Assert.False(Directory.Exists(dir));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", "--out", Out("b.jsonl"), "--elements", Out("b-elements.json")]));
            Assert.Equal(File.ReadAllText(Out("a.jsonl")), File.ReadAllText(Out("b.jsonl")));
            Assert.Equal(
                Truestep.Record.Schema.Json.deserialize<Truestep.Record.Schema.ElementTable>(File.ReadAllText(Path.Combine(Repo.Root, "samples", "elements-sample.json"))),
                Truestep.Record.Schema.Json.deserialize<Truestep.Record.Schema.ElementTable>(File.ReadAllText(Out("b-elements.json"))));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", id, "--format", "ocel", "--out", Out("b.json")]));
            Assert.Equal(ocel, File.ReadAllText(Out("b.json")));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "export", "--format", "xes", "--case", "day", "--include-recorder", "--out", Out("b.xes")]));
            Assert.Equal(File.ReadAllText(Out("a.xes")), File.ReadAllText(Out("b.xes")));
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }
}

public class ViewAsciiTests
{
    [Fact]
    public void AsciiReplacesOnlyTheRenderersSymbols()
    {
        var text = "#12 click Button 'Save' → invoke … 3× — 受注入力";
        Assert.Equal("#12 click Button 'Save' -> invoke ... 3x - 受注入力", Truestep.Record.Cli.Program.AsciiSymbols(text));
        Assert.True(Truestep.Record.Cli.Args.Parse(["view", "--ascii"]).Flag("--ascii"));
        Assert.True(Truestep.Record.Cli.Args.Parse(["record", "--office-command-bars"]).Flag("--office-command-bars")); // old alias still a flag
        Assert.True(Truestep.Record.Cli.Args.Parse(["record", "--keep-chrome-changes"]).Flag("--keep-chrome-changes"));
    }
}
