using Truestep.Record.Cli;
using Xunit;

namespace Truestep.Record.Collector.Tests;

public class LineageCommandTests
{
    [Fact]
    public void LineagePrintsTheChainOfACellAndRefusesBadTargets()
    {
        var home = Directory.CreateTempSubdirectory("truestep-record-lineage-");
        var stdout = Console.Out;
        try
        {
            const string id = "rec-20261201-140000-5d2e";
            Directory.CreateDirectory(Path.Combine(home.FullName, "recordings", id));
            File.Copy(Path.Combine(Repo.Root, "samples", "lineage-sample.jsonl"), Path.Combine(home.FullName, "recordings", id, "events.jsonl"));
            var output = new StringWriter();
            Console.SetOut(output);
            Assert.Equal(0, Program.Main(["--home", home.FullName, "lineage", "--excel", "請求書管理!請求一覧!B3", "--lang", "en"]));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "lineage", "--seq", "18", "--json"]));
            Assert.Equal(0, Program.Main(["--home", home.FullName, "lineage", "--ref", "e6", "--lang", "ja"]));
            var text = output.ToString();
            Assert.Contains("AI prompt (kind: OCR, chatgpt.com, turn 3", text);
            Assert.Contains("screen capture (region, Snipping overlay) of OrderApp.exe", text);
            Assert.Contains("\"summary\":", text);
            Assert.Contains("← ? ", text);
            Assert.Equal(1, Program.Main(["--home", home.FullName, "lineage", "--excel", "Nope!Z99"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "lineage", "--seq", "3", "--ref", "e6"]));
            Assert.Equal(2, Program.Main(["--home", home.FullName, "lineage"]));
        }
        finally
        {
            Console.SetOut(stdout);
            home.Delete(recursive: true);
        }
    }
}
