using Wintrail.Cli;
using Xunit;

namespace Wintrail.Collector.Tests;

public class ReportCommandTests
{
    private const string Id = "rec-20261201-090000-7f3a";

    private static DirectoryInfo HomeWithSample()
    {
        var home = Directory.CreateTempSubdirectory("wintrail-report-");
        Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", Id));
        File.Copy(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"), Path.Combine(home.FullName, "recordings", Id, "events.jsonl"));
        return home;
    }

    /// <summary>`wintrail --home <home> report ...args` with its output captured (exit code 2 for usage errors, as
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
        Assert.Equal(Id, psi.Environment["WINTRAIL_RECORDING"]);
        Assert.Equal("/home/x", psi.Environment["WINTRAIL_HOME"]);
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
                "--then-arg", "-c", "--then-arg", $"printf '%s|%s' \"$1\" \"$WINTRAIL_RECORDING\" > '{outFile}'; exit 3", "--then-arg", "hook");
            Assert.Equal(3, code);
            Assert.Equal($"{Id}|{Id}", File.ReadAllText(outFile));
            Assert.Equal(1, Report(home.FullName, "quality", "--then", Path.Combine(home.FullName, "no-such-program")).Code);
        }
        finally { home.Delete(recursive: true); }
    }
}
