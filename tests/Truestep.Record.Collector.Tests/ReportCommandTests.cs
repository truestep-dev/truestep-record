using Truestep.Record.Cli;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class ReportCommandTests
{
    private const string Id = "rec-20261201-090000-7f3a";

    private static DirectoryInfo HomeWithSample()
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-report-");
        Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", Id));
        File.Copy(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"), Path.Combine(home.FullName, "recordings", Id, "events.jsonl"));
        return home;
    }

    /// <summary>`truestep-record --home <home> report ...args` with its output captured (exit code 2 for usage errors, as
    /// <see cref="Program.Main"/> maps them).</summary>
    private static (int Code, string Out) Report(string home, params string[] args)
    {
        var captured = new StringWriter();
        try { return (ReportCommand.Run(new Recording.RecordingStore(home), Args.Parse(["report", .. args]), captured), captured.ToString()); }
        catch (ArgumentException) { return (2, captured.ToString()); }
    }

    [Fact]
    public void QualityReportAsTextAndJson()
    {
        var home = HomeWithSample();
        try
        {
            var (code, text) = Report(home.FullName, "quality", "--lang", "en");
            Assert.Equal(0, code);
            Assert.StartsWith($"observation quality: {Id}", text);
            (code, text) = Report(home.FullName, "quality", "--recording", Id, "--lang", "ja");
            Assert.Equal(0, code);
            Assert.StartsWith("観測品質:", text);
            (code, text) = Report(home.FullName, "quality", "--json", "--lang", "en");
            Assert.Equal(0, code);
            var json = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            Assert.Equal(Id, (string)json["recording"]!);
            Assert.Equal(53, (int)json["events"]!);
            Assert.Equal(2, Report(home.FullName).Code);
            Assert.Equal(2, Report(home.FullName, "speed").Code);
            Assert.Equal(2, Report(home.FullName, "quality", "--lang", "fr").Code);
            Assert.Equal(2, Report(home.FullName, "quality", "--recording", "rec-nope").Code);
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public void ThenHookGetsTheRecordingIdAsItsOwnArgument()
    {
        var psi = ReportCommand.ThenStartInfo("mytool", ["import", "--report", "a b; rm -rf ~"], Id, "/home/x");
        Assert.False(psi.UseShellExecute);
        Assert.Equal("mytool", psi.FileName);
        Assert.Equal(["import", "--report", "a b; rm -rf ~", Id], psi.ArgumentList);
        Assert.Equal("", psi.Arguments);
        Assert.Equal(Id, psi.Environment["TRUESTEP_RECORD_RECORDING"]);
        Assert.Equal("/home/x", psi.Environment["TRUESTEP_RECORD_HOME"]);
    }

    [Fact]
    public void ThenHookRunsAfterTheReportAndItsExitCodeIsReturned()
    {
        if (OperatingSystem.IsWindows()) return; // uses /bin/sh
        var home = HomeWithSample();
        try
        {
            var outFile = Path.Combine(home.FullName, "hook.txt");
            // $0 = "hook", $1 = the recording id; the script only sees argv and the environment
            var (code, _) = Report(home.FullName, "quality", "--lang", "en", "--then", "/bin/sh",
                "--then-arg", "-c", "--then-arg", $"printf '%s|%s' \"$1\" \"$TRUESTEP_RECORD_RECORDING\" > '{outFile}'; exit 3", "--then-arg", "hook");
            Assert.Equal(3, code);
            Assert.Equal($"{Id}|{Id}", File.ReadAllText(outFile));
            Assert.Equal(2, Report(home.FullName, "quality", "--then", Path.Combine(home.FullName, "no-such-program")).Code);
            Assert.Equal(2, Report(home.FullName, "quality", "--then", "./hook").Code);
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public void ThenProgramIsAnAbsolutePathOrFoundOnPathAndNeverAScript()
    {
        var dir = Directory.CreateTempSubdirectory("truestep-record-then-");
        try
        {
            string Touch(string name) { var p = Path.Combine(dir.FullName, name); File.WriteAllText(p, ""); return p; }
            var exe = Touch("tool.exe");
            var plain = Touch("tool");
            var cmd = Touch("hook.cmd");
            var ps1 = Touch("hook.ps1");
            Assert.Equal(plain, ReportCommand.ResolveProgram("tool", dir.FullName, windows: false));
            Assert.Equal(exe, ReportCommand.ResolveProgram("tool", dir.FullName, windows: true));       // .exe added
            Assert.Equal(plain, ReportCommand.ResolveProgram(plain, "", windows: false));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram(plain, "", windows: true)); // not an .exe
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram(cmd, "", windows: false));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram(ps1, "", windows: true));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram("hook.cmd", dir.FullName, windows: false));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram("tool", "relative", windows: false));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram("sub/tool", dir.FullName, windows: false));
            Assert.Throws<ReportCommand.RefusedArgumentException>(() => ReportCommand.ResolveProgram("missing", dir.FullName, windows: false));
        }
        finally { dir.Delete(recursive: true); }
    }
}
