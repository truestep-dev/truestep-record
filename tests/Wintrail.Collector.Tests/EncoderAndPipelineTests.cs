using System.Text.Json.Nodes;
using System.Threading.Channels;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Recording;
using Xunit;

namespace Wintrail.Collector.Tests;

public class EncoderAndPipelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "Order entry", "Wpf");

    private static FusedEvent F(RawEvent e, int count = 1) => new(e, [e.Source], count);

    [Fact]
    public void EncodedEventsValidateAgainstTheSchemaAndParseWithTheFSharpTypes()
    {
        var enc = new EventEncoder("rec-20261201-090000-abcd");
        var events = new[]
        {
            F(new RawEvent(SourceNames.Input, T0, "input", new RawSubject("Element") { Ref = "e6", ControlType = "Button", Name = "Save" })
              { App = App, Payload = new JsonObject { ["kind"] = "Input", ["input"] = "Click" } }),
            F(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(140), "dialog_open", new RawSubject("Dialog") { Ref = "d1", Name = "Confirm", ClassName = "#32770" })
              { App = App, Payload = new JsonObject { ["kind"] = "Dialog", ["buttons"] = new JsonArray("Yes", "No"), ["texts"] = new JsonArray("Save?") } }),
            F(new RawEvent(SourceNames.Uia, T0.AddMilliseconds(900), "value_change", new RawSubject("Element") { Ref = "e12" })
              { App = App, Before = RawValue.EmptyValue, After = new RawValue.Masked("string", 4, "hmac:0011223344556677"), PartialReason = "uia_timeout" }, count: 3),
            F(new RawEvent(SourceNames.Session, T0.AddSeconds(60), "session_change", new RawSubject("Session"))
              { Payload = new JsonObject { ["kind"] = "Session", ["change"] = "Lock" } }),
        };
        var lines = events.Select(enc.Encode).ToList();
        foreach (var o in lines)
            Assert.True(Repo.SchemaErrors(o) is { Count: 0 }, o.ToJsonString() + "\n" + string.Join("\n", Repo.SchemaErrors(o)));

        var parsed = Wintrail.Schema.Json.parseJsonl(lines.Select(l => l.ToJsonString()));
        Assert.Equal([1L, 2L, 3L, 4L], parsed.Select(e => e.seq));
        Assert.Equal(1L, parsed[1].causedBy!.Value);   // dialog within 2 s of the click, same process
        Assert.Equal(1L, parsed[2].causedBy!.Value);
        Assert.Null(parsed[3].causedBy);              // a minute later: not caused by the click
        Assert.Equal(3, parsed[2].count!.Value);
        Assert.True(parsed[2].partial!.Value);
    }

    [Fact]
    public void CausalityRequiresTheSameProcess()
    {
        var enc = new EventEncoder("rec-x");
        enc.Encode(F(new RawEvent(SourceNames.Input, T0, "input", new RawSubject("Element")) { App = App }));
        var other = enc.Encode(F(new RawEvent(SourceNames.WinEvent, T0.AddMilliseconds(100), "window_show", new RawSubject("Window")) { App = new RawApp(999, "other.exe") }));
        Assert.Null(other["causedBy"]);
    }

    private sealed class ScriptedSource(IEnumerable<RawEvent> events) : ISource
    {
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events) await output.WriteAsync(e, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task PipelineWritesSchemaValidJsonlAndAppliesPrivacyRules()
    {
        var now = T0;
        var src = new ScriptedSource(
        [
            new RawEvent(SourceNames.Uia, T0, "focus", new RawSubject("Element") { Ref = "e1" }) { App = App },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(10), "focus", new RawSubject("Element") { Ref = "e9" }) { App = new RawApp(1, "secret.exe") },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(20), "value_change", new RawSubject("Element") { Ref = "e1" }) { App = App, After = new RawValue.Plain("ACME") },
        ]);
        var sw = new StringWriter();
        using var writer = new JsonlWriter(sw);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
        var pipeline = new RecordingPipeline([src], new PipelineOptions
        {
            RecordingId = "rec-test",
            Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "SampleOrderApp.exe" }, HashKey = new byte[32] },
            Clock = () => now = now.AddMilliseconds(100),
        }, writer);
        await pipeline.RunAsync(cts.Token);

        var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var nodes = lines.Select(l => JsonNode.Parse(l)!).ToList();
        foreach (var n in nodes) Assert.Empty(Repo.SchemaErrors(n));
        var verbs = nodes.Select(n => (string)n["verb"]!).ToList();
        Assert.Equal("recording_state", verbs[0]);
        Assert.Equal("recording_state", verbs[^1]);
        Assert.Contains("source_health", verbs);
        Assert.DoesNotContain(lines, l => l.Contains("secret.exe"));
        Assert.DoesNotContain(lines, l => l.Contains("ACME"));
        var change = nodes.Single(n => (string)n["verb"]! == "value_change");
        Assert.Equal("Masked", (string?)change["after"]!["kind"]);
        Assert.Equal(nodes.Select((_, i) => (long)i + 1), nodes.Select(n => (long)n["seq"]!));
    }
}

public class RecordingStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintrail-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public void PauseFlagAndPurge()
    {
        var store = new RecordingStore(_root);
        Assert.False(store.IsPaused());
        store.SetPaused(true);
        Assert.True(store.IsPaused());

        var id = RecordingStore.NewRecordingId(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        Assert.Matches("^rec-20261201-090000-[0-9a-f]{4}$", id);
        Directory.CreateDirectory(store.RecordingDir(id));
        File.WriteAllText(store.EventsFile(id), "{}\n");
        var key = store.GetOrCreateHashKey();
        Assert.Equal(key, store.GetOrCreateHashKey());
        Assert.Equal([id], store.List());

        Assert.Equal(1, store.Purge());
        Assert.Empty(store.List());
        Assert.False(File.Exists(store.KeyFile));   // purge also forgets the hash key: old hashes become unlinkable
        Assert.False(store.IsPaused());
    }
}
