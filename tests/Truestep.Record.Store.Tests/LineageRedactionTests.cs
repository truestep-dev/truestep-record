using System.Text.Json.Nodes;
using Xunit;

namespace Truestep.Record.Store.Tests;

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

    /// <summary>A flagged browser row loses the page title; an element entry loses its window's title.</summary>
    [Fact]
    public void RetentionRedactsBrowserTitlesAndElementTopLevelTitles()
    {
        var browser = """{"source":["Browser"],"app":{"pid":6,"exe":"msedge.exe","title":"請求書の読み取り - ChatGPT"},"subject":{"kind":"Window","ref":"t1","name":"x"},"verb":"tab_activate"}""";
        var r = JsonNode.Parse(EventStore.RedactWindowData(browser))!;
        Assert.Null(r["app"]!["title"]);
        Assert.Equal("msedge.exe", (string)r["app"]!["exe"]!);
        var entry = """{"ref":"e1","descriptor":{"name":"n","path":[{"controlType":"Text","name":"m"}],"topLevel":{"exe":"msedge.exe","title":"請求書の読み取り"}}}""";
        var e = JsonNode.Parse(EventStore.RedactElementNames(entry))!;
        Assert.Null(e["descriptor"]!["topLevel"]!["title"]);
        Assert.Equal("msedge.exe", (string)e["descriptor"]!["topLevel"]!["exe"]!);
    }
}
