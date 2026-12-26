using System.Text.Json.Nodes;
using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Browser;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>AI-chat provenance from the browser probe (docs/browser.md#ai-chats): mapping, privacy, fusion, encoding.</summary>
public class BrowserAiTests
{
    private static readonly DateTimeOffset Now = BrowserEventMapTests.Now;
    private static readonly BrowserClient Edge = BrowserEventMapTests.Edge;
    private static readonly DomainList Chat = new(["chatgpt.com", "orders.example.com"]);
    private const string Url = "https://chatgpt.com/c/6743a1b2-0c4d-8000-9e5f-123456789abc";
    private const string Conv = "0123456789abcdef0123456789abcdef";
    private const string Hash = "fedcba9876543210fedcba9876543210";

    private static JsonObject Ev(string verb, JsonObject ai, JsonObject? el = null, string url = Url, long tab = 12)
    {
        var o = new JsonObject
        {
            ["verb"] = verb, ["t"] = BrowserEventMapTests.Ms(Now.AddMilliseconds(-100)), ["doc"] = "d1", ["tab"] = tab, ["frame"] = 0, ["url"] = url,
            ["title"] = "ChatGPT", ["ai"] = ai,
        };
        if (el != null) o["el"] = el;
        return o;
    }

    private static JsonObject Prompt(string? text = null) => new()
    {
        ["turn"] = 3, ["conv"] = Conv, ["kind"] = "ocr", ["hash"] = Hash, ["text"] = text,
        ["attachments"] = new JsonArray(
            new JsonObject { ["kind"] = "image", ["nameHash"] = Hash, ["size"] = 52133, ["mtime"] = 1764547200000, ["name"] = "請求書.png" },
            new JsonObject { ["kind"] = "clipboard_image", ["size"] = 9000, ["clipSeq"] = 99 },
            new JsonObject { ["kind"] = "exe" }),
    };

    private static JsonObject CopyButton() => new() { ["key"] = 40, ["role"] = "button", ["tag"] = "button", ["name"] = "Copy", ["nameSource"] = "label", ["path"] = new JsonArray() };

    private static BrowserEventMap Map(RefRegistry refs, bool keyed = true) => new(refs, Chat, () => Now, hashKeyed: keyed);

    [Fact]
    public void APromptItsAnswerAndACopyShareOneTurnRef()
    {
        var refs = new RefRegistry();
        var m = Map(refs);
        var p = m.Map(Ev("ai_prompt", Prompt()), Edge)!;
        Assert.Equal("AiTurn", p.Subject.Kind);
        Assert.Equal("a1", p.Subject.Ref);
        Assert.Equal("t1", p.Subject.TopLevelRef);
        Assert.Equal(Conv, p.Subject.ConversationHash);
        Assert.Equal(3, p.Subject.TurnIndex);
        Assert.Equal("https://chatgpt.com/c/:id", p.Subject.Url);
        Assert.False(p.IsCause);
        var pl = p.Payload!;
        Assert.Equal("AiPrompt", pl["kind"]!.GetValue<string>());
        Assert.Equal("https://chatgpt.com", pl["site"]!.GetValue<string>());
        Assert.Equal("ocr", pl["promptKind"]!.GetValue<string>());
        Assert.Equal(Hash, pl["promptHash"]!.GetValue<string>());
        Assert.Equal("NotRead", pl["promptText"]!.GetValue<string>());
        var att = pl["attachments"]!.AsArray();
        Assert.Equal(2, att.Count); // an unknown kind is dropped
        Assert.Equal("""{"kind":"image","nameHash":"fedcba9876543210fedcba9876543210","size":52133,"mtime":"2025-12-01T00:00:00.000Z"}""", att[0]!.ToJsonString());
        Assert.Equal("""{"kind":"clipboard_image","size":9000}""", att[1]!.ToJsonString()); // clipSeq is the recorder's, never the page's

        var answer = m.Map(Ev("ai_answer", new JsonObject { ["turn"] = 3, ["conv"] = Conv }), Edge)!;
        Assert.Equal("a1", answer.Subject.Ref);
        Assert.Equal("""{"kind":"AiAnswer","turnIndex":3}""", answer.Payload!.ToJsonString());

        var copy = m.Map(Ev("copy", new JsonObject { ["turn"] = 3, ["conv"] = Conv }, CopyButton()), Edge)!;
        Assert.True(copy.IsCause);
        Assert.Equal("Element", copy.Subject.Kind);
        Assert.Equal("Copy", copy.Subject.Name);
        Assert.Equal("a1", copy.Payload!["aiTurn"]!.GetValue<string>());
        Assert.Equal("Input", copy.Payload!["kind"]!.GetValue<string>());

        // the same turn of the same conversation in another tab is the same subject; another turn is another
        Assert.Equal("a1", m.Map(Ev("ai_answer", new JsonObject { ["turn"] = 3, ["conv"] = Conv }, tab: 99), Edge)!.Subject.Ref);
        Assert.Equal("a2", m.Map(Ev("ai_answer", new JsonObject { ["turn"] = 4, ["conv"] = Conv }), Edge)!.Subject.Ref);
    }

    [Fact]
    public void WithoutAKeyNoHashIsKeptAndTurnsArePageLocal()
    {
        var refs = new RefRegistry();
        var m = Map(refs, keyed: false);
        var p = m.Map(Ev("ai_prompt", Prompt()), Edge)!;
        Assert.Null(p.Subject.ConversationHash);
        Assert.Null(p.Payload!["promptHash"]);
        Assert.DoesNotContain("nameHash", p.Payload!.ToJsonString());
        Assert.NotEqual(p.Subject.Ref, m.Map(Ev("ai_answer", new JsonObject { ["turn"] = 3 }, tab: 99), Edge)!.Subject.Ref);
    }

    [Theory]
    [InlineData("copy", null)]                           // a copy is reported only from an answer
    [InlineData("ai_answer", 0)]
    [InlineData("ai_prompt", -1)]
    public void MalformedAiFactsAreRejected(string verb, int? turn)
    {
        var m = Map(new RefRegistry());
        var ev = turn == null ? Ev(verb, new JsonObject()) : Ev(verb, new JsonObject { ["turn"] = turn });
        if (turn == null) ev.Remove("ai");
        Assert.Null(m.Map(ev, Edge));
        Assert.Null(m.Map(Ev("ai_prompt", Prompt(), url: "https://claude.ai/chat/x"), Edge)); // not an allowed site
    }

    [Fact]
    public void AMalformedHashIsNotKept()
    {
        var p = Prompt();
        p["hash"] = "hmac:0123";
        p["conv"] = "NOT-A-HASH";
        var e = Map(new RefRegistry()).Map(Ev("ai_prompt", p), Edge)!;
        Assert.Null(e.Payload!["promptHash"]);
        Assert.Null(e.Subject.ConversationHash);
    }

    private static PrivacyFilter Filter(IValuePermission? values = null, IEnumerable<string>? valueDeny = null) => new(new PrivacyOptions
    {
        AllowedDomains = Chat,
        ValuePermission = values,
        HashKey = new byte[32],
        ValueDenyApps = new(valueDeny ?? ["OUTLOOK.EXE"], StringComparer.OrdinalIgnoreCase),
    });

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    [Fact]
    public void ThePromptTextIsKeptOnlyInsideTheValueWindowByEventTime()
    {
        var raw = Map(new RefRegistry()).Map(Ev("ai_prompt", Prompt("この請求書を読み取って mail a@b.example")), Edge)!;
        Assert.Equal("Text", raw.Payload!["promptText"]!["kind"]!.GetValue<string>()); // mapped as page text…

        var outside = Filter().Apply(F(raw))!.Event;
        Assert.Equal("NotRead", outside.Payload!["promptText"]!.GetValue<string>()); // …and dropped outside the window
        Assert.DoesNotContain("読み取って", outside.Payload!.ToJsonString());

        var window = new ValuePermission();
        window.Grant(TimeSpan.FromMinutes(5), Now.AddMinutes(-1));
        var filter = Filter(window);
        var inside = filter.Apply(F(raw))!.Event;
        Assert.Equal("この請求書を読み取って mail [email]", inside.Payload!["promptText"]!["text"]!.GetValue<string>()); // the value rule
        Assert.True(filter.LastHadWindowData);
        // the window decides by the event's time, not the arrival
        Assert.Equal("NotRead", Filter(window).Apply(F(raw with { Time = Now.AddMinutes(10) }))!.Event.Payload!["promptText"]!.GetValue<string>());
        // a browser on the value deny list never gets page text
        Assert.Equal("NotRead", Filter(window, ["msedge.exe"]).Apply(F(raw))!.Event.Payload!["promptText"]!.GetValue<string>());
    }

    [Fact]
    public void AttachmentsKeepNoNamesAndHashesOnlyInTheKeyedShape()
    {
        var raw = Map(new RefRegistry()).Map(Ev("ai_prompt", Prompt()), Edge)!;
        // a payload that somehow carries more (another source, a future bug) is rebuilt from the known fields
        var tampered = (JsonObject)raw.Payload!.DeepClone();
        tampered["attachments"]!.AsArray().Add(new JsonObject { ["kind"] = "file", ["name"] = "顧客一覧.xlsx", ["nameHash"] = "顧客一覧.xlsx", ["size"] = 10, ["clipSeq"] = 5 });
        tampered["promptHash"] = "plain prompt";
        tampered["extra"] = "secret";
        var e = Filter().Apply(F(raw with { Payload = tampered }))!.Event;
        var json = e.Payload!.ToJsonString();
        Assert.DoesNotContain("顧客", json);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("plain prompt", json);
        Assert.Equal("""{"kind":"file","size":10,"clipSeq":5}""", e.Payload!["attachments"]![2]!.ToJsonString());
        Assert.Equal(52133, e.Payload!["attachments"]![0]!["size"]!.GetValue<long>());
        Assert.Equal("2025-12-01T00:00:00.000Z", e.Payload!["attachments"]![0]!["mtime"]!.GetValue<string>());
        // the subject's conversation hash too
        var bad = Filter().Apply(F(raw with { Subject = raw.Subject with { ConversationHash = "chatgpt.com/c/123" } }))!.Event;
        Assert.Null(bad.Subject.ConversationHash);
    }

    [Fact]
    public void APageCopyFromAnAnswerFusesWithTheHooksCopyAndKeepsBothSidesFields()
    {
        var page = Map(new RefRegistry()).Map(Ev("copy", new JsonObject { ["turn"] = 3, ["conv"] = Conv }, CopyButton()), Edge)!;
        var hook = new RawEvent(SourceNames.Input, Now.AddMilliseconds(-60), "copy", new RawSubject("Element") { Ref = "e3", ControlType = "Document" })
        {
            App = new RawApp(Edge.Pid, "msedge.exe", "ChatGPT - Microsoft Edge"),
            Payload = new JsonObject { ["kind"] = "Input", ["keys"] = "Ctrl+C", ["clipSeq"] = 41 },
        };
        var f = new FusionStage();
        f.Push(hook);
        f.Push(page);
        var e = Assert.Single(f.FlushAll());
        Assert.Contains(SourceNames.Browser, e.Sources);
        Assert.Contains(SourceNames.Input, e.Sources);
        Assert.Equal("a1", e.Event.Payload!["aiTurn"]!.GetValue<string>());
        Assert.Equal(41, e.Event.Payload!["clipSeq"]!.GetValue<int>());
        Assert.Equal(hook.Time, e.Event.Time);
    }

    [Fact]
    public void AHookCopyInABrowserWaitsForThePagesReport()
    {
        var f = new FusionStage(hold: TimeSpan.FromMilliseconds(300)) { WaitForPage = _ => true, PageWait = TimeSpan.FromSeconds(3) };
        var hook = new RawEvent(SourceNames.Input, Now, "copy", new RawSubject("Element") { Ref = "e3" }) { App = new RawApp(Edge.Pid, "msedge.exe") };
        Assert.Empty(f.Push(hook));
        Assert.Empty(f.FlushExpired(Now.AddSeconds(1))); // still held for the page
        Assert.Single(f.FlushExpired(Now.AddSeconds(4)));
    }

    [Fact]
    public void AHookCopyWaitsOnlyOnAnAiChatPage()
    {
        // a browser with a connected host, but the page is not an AI chat with a working adapter: the normal hold
        var f = new FusionStage(hold: TimeSpan.FromMilliseconds(300)) { WaitForPage = _ => true, WaitForPageCopy = _ => false, PageWait = TimeSpan.FromSeconds(3) };
        var hook = new RawEvent(SourceNames.Input, Now, "copy", new RawSubject("Element") { Ref = "e3" }) { App = new RawApp(Edge.Pid, "msedge.exe") };
        Assert.Empty(f.Push(hook));
        Assert.Single(f.FlushExpired(Now.AddSeconds(1)));
        // clicks still wait for the page
        var click = hook with { Verb = "click" };
        Assert.Empty(f.Push(click));
        Assert.Empty(f.FlushExpired(Now.AddSeconds(1)));
    }

    [Fact]
    public void EncodedAiEventsValidateAndParse()
    {
        var map = Map(new RefRegistry());
        var window = new ValuePermission();
        window.Grant(TimeSpan.FromMinutes(5), Now.AddMinutes(-1));
        var raws = new[]
        {
            map.Map(Ev("ai_prompt", Prompt("OCRして")), Edge)!,
            map.Map(Ev("ai_answer", new JsonObject { ["turn"] = 3, ["conv"] = Conv }), Edge)! with { Time = Now.AddMilliseconds(-50) },
            map.Map(Ev("copy", new JsonObject { ["turn"] = 3, ["conv"] = Conv }, CopyButton()), Edge)! with { Time = Now.AddMilliseconds(-10) },
        };
        var privacy = Filter(window);
        var enc = new EventEncoder("rec-20261201-090000-abcd");
        var lines = raws.Select(r => privacy.Apply(F(r))).OfType<FusedEvent>().Select(enc.Encode).ToList();
        Assert.Equal(3, lines.Count);
        foreach (var l in lines) Assert.Empty(Repo.SchemaErrors(l));
        Assert.Equal(Conv, lines[0]["subject"]!["conversationHash"]!.GetValue<string>());
        Assert.Equal(3, lines[0]["subject"]!["turnIndex"]!.GetValue<int>());
        var events = Truestep.Record.Schema.Json.parseJsonl(lines.Select(l => l.ToJsonString()));
        Assert.Equal(3, events.Length);
        Assert.Equal(Truestep.Record.Schema.SubjectKind.AiTurn, events.Head.subject.kind);
        var text = Truestep.Record.Render.TextFormat.body(events.Head);
        Assert.Contains("turn 3", text);
        Assert.Contains("ocr", text);
    }

    [Fact]
    public void TheRecordersPolicyCarriesTheAiKeyOnlyWhenConfigured()
    {
        var src = new BrowserSource(new BrowserSourceOptions { Domains = Chat, Refs = new RefRegistry(), Listener = new NeverListener(), AiHashKey = AiHash.DeriveKey(new byte[32]) });
        Assert.NotNull(src.CurrentPolicy().HashKey);
        Assert.Null(new BrowserSource(new BrowserSourceOptions { Domains = Chat, Refs = new RefRegistry(), Listener = new NeverListener() }).CurrentPolicy().HashKey);
    }

    private sealed class NeverListener : IBrowserListener
    {
        public Task<Stream> AcceptAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith<Stream>(_ => throw new OperationCanceledException(), TaskScheduler.Default);
    }
}
