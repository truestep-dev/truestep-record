using System.Text.Json.Nodes;
using Xunit;

namespace Wintrail.Store.Tests;

public class LineageRedactionTests
{
    /// <summary>After the value retention a flagged desktop AI-app event loses its message names and its prompt text.</summary>
    [Fact]
    public void RetentionRedactsAiAppNamesAndPromptText()
    {
        var json = """{"app":{"pid":5,"exe":"ChatGPT.exe"},"subject":{"kind":"Element","ref":"e3","name":"msg","path":"/Text[@Name='msg']"},"verb":"focus","payload":{"kind":"AiPrompt","promptText":{"kind":"Text","text":"secret"}}}""";
        var r = JsonNode.Parse(EventStore.RedactWindowData(json))!;
        Assert.Null(r["subject"]!["name"]);
        Assert.Null(r["subject"]!["path"]);
        Assert.Equal("NotRead", (string)r["payload"]!["promptText"]!);
        var other = JsonNode.Parse(EventStore.RedactWindowData(json.Replace("ChatGPT.exe", "EXCEL.EXE")))!;
        Assert.Equal("msg", (string)other["subject"]!["name"]!);
    }
}
