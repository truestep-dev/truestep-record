using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Wintrail.Cli;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Recording;
using Wintrail.Store;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>The recorder writes to the store; `wintrail export` must give back exactly the JSONL it would have written.</summary>
public sealed class StoreSinkTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, "SampleOrderApp.exe", "受注入力 - ACME", "Wpf");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintrail-sink-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public async Task ExportedJsonlEqualsWhatThePipelineWrote()
    {
        const string id = "rec-20261201-090000-abcd";
        var store = new RecordingStore(_root, new InsecureTestKeyProvider(Path.Combine(_root, InsecureTestKeyProvider.FileName)));
        var now = T0;
        var src = new Scripted(
        [
            new RawEvent(SourceNames.Input, T0, "click", new RawSubject("Element") { Ref = "e6", TopLevelRef = "w7", ControlType = "Button", Name = "保存", Path = "/Button[@AutomationId='btnSave']" })
              { App = App, Payload = new JsonObject { ["kind"] = "Input" } },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(140), "dialog_open", new RawSubject("Dialog") { Ref = "d1", Name = "Confirm \"quoted\"", ClassName = "#32770" })
              { App = App, Payload = new JsonObject { ["kind"] = "Dialog", ["title"] = "Confirm", ["buttons"] = new JsonArray("Yes", "No"), ["text"] = new JsonArray("Save?"), ["modal"] = true } },
            new RawEvent(SourceNames.Uia, T0.AddMilliseconds(900), "value_change", new RawSubject("Element") { Ref = "e12" }) { App = App, After = new RawValue.Plain("secret") },
        ]);
        var catalog = new Catalog();
        var jsonl = new StringWriter();
        using (var tee = new Tee(new JsonlWriter(jsonl), new StoreEventSink(store.OpenWriter(id, new StoreWriterOptions { Clock = () => now }))))
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2.5)))
        {
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = id,
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "SampleOrderApp.exe" }, HashKey = new byte[32] },
                Elements = catalog,
                SaveElements = tee.Store.SaveElements,
                Clock = () => now = now.AddMilliseconds(100),
            }, tee).RunAsync(cts.Token);
        }

        var written = jsonl.ToString();
        Assert.Contains("dialog_open", written, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", written, StringComparison.Ordinal);

        var exported = Path.Combine(_root, "out.jsonl");
        Program.WriteJsonl(exported, store.Reader.ReadEvents(id).Lines);
        Assert.Equal(Encoding.UTF8.GetBytes(written), File.ReadAllBytes(exported)); // byte for byte, no BOM, '\n'
        foreach (var line in File.ReadAllLines(exported))
            Assert.Empty(Repo.SchemaErrors(JsonNode.Parse(line)!));

        var elements = Wintrail.Schema.Json.deserialize<Wintrail.Schema.ElementTable>(store.Reader.ReadElementsJson(id)!);
        Assert.Equal("e6", Assert.Single(elements.elements).@ref);
        Assert.Equal(id, store.Latest());
    }

    [Fact]
    public void ExportCommandWritesTheStoredRecordingAndItsElementTable()
    {
        var keys = DataKeys.ForRoot(_root); // what the CLI itself uses on this platform
        var lines = File.ReadAllLines(Path.Combine(Repo.Root, "samples", "events-sample.jsonl"));
        const string id = "rec-20261201-090000-7f3a";
        using (var w = StoreWriter.Open(_root, keys, id))
            foreach (var l in lines) w.Add(l);

        var outFile = Path.Combine(_root, "export.jsonl");
        var elementsFile = Path.Combine(_root, "export-elements.json");
        Assert.Equal(0, Program.Main(["--home", _root, "export", "--out", outFile, "--elements", elementsFile]));
        Assert.Equal(lines, File.ReadAllLines(outFile));
        Assert.False(File.Exists(elementsFile)); // nothing saved for this recording
        Assert.Equal(0, Program.Main(["--home", _root, "view", id, "--since", "50"]));
        Assert.Equal(0, Program.Main(["--home", _root, "status"]));
        Assert.Equal(0, Program.Main(["--home", _root, "prune", "--retain-days", "0", "--max-size-mb", "0"]));
        Assert.Equal(2, Program.Main(["--home", _root, "prune", "--retain-days", "-1"]));
        Assert.Equal(1, Program.Main(["--home", _root, "purge", id]));        // needs --yes
        Assert.Equal(0, Program.Main(["--home", _root, "purge", id, "--yes"]));
        Assert.Empty(new RecordingReader(_root, keys).List());
    }

    [Fact]
    public void RetentionOptions()
    {
        Assert.Equal(new RetentionPolicy(30, 1L << 30), Program.Retention(Args.Parse(["record"])));
        Assert.Equal(new RetentionPolicy(7, 200L * 1024 * 1024), Program.Retention(Args.Parse(["record", "--retain-days", "7", "--max-size-mb", "200"])));
        Assert.Throws<ArgumentException>(() => Program.Retention(Args.Parse(["record", "--retain-days", "x"])));
    }

    private sealed class Tee(JsonlWriter jsonl, StoreEventSink store) : IEventSink, IDisposable
    {
        public StoreEventSink Store => store;
        public long Written => jsonl.Written;
        public void Write(JsonObject encoded) { jsonl.Write(encoded); store.Write(encoded); }
        public void Commit() { jsonl.Commit(); store.Commit(); }
        public void Dispose() { jsonl.Dispose(); store.Dispose(); }
    }

    private sealed class Catalog : IElementCatalog
    {
        public ElementDescription? Describe(string localRef) =>
            localRef == "e6" ? new ElementDescription("btnSave", "保存", "Button", "Button", "WPF", [new PathStepInfo("Button", AutomationId: "btnSave")], "SampleOrderApp.exe") : null;
    }

    private sealed class Scripted(IEnumerable<RawEvent> events) : ISource
    {
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events) await output.WriteAsync(e, ct);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
