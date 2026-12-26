using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Collector.Sources.Desktop;
using Truestep.Record.Store;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>A multi-day recording sees hundreds of thousands of elements: descriptors are capped (LRU), the element
/// table writer keeps only what changed since its last save, and a save writes only that.</summary>
public sealed class ElementTableGrowthTests : IDisposable
{
    private const string Id = "rec-20261201-090000-beef";
    private static readonly RawApp App = new(1, "App.exe", "t", "Wpf");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "truestep-record-growth-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static ElementDescription Desc(int i) =>
        new($"id{i}", $"Field {i}", "Edit", null, "WPF", [new PathStepInfo("Edit", AutomationId: $"id{i}")], @"C:\Apps\App.exe");

    private static JsonObject Encoded(long seq, string r) =>
        new() { ["seq"] = seq, ["subject"] = new JsonObject { ["kind"] = "Element", ["ref"] = r } };

    [Fact]
    public void TwoHundredThousandElementsStayBoundedAndEachSaveWritesOnlyChanges()
    {
        var refs = new RefRegistry();
        var privacy = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } });
        var writer = new ElementTableWriter(Id, refs, privacy);
        var saved = new List<int>();
        long seq = 0;
        const int total = 200_000, perInterval = 5_000;
        string? oldest = null;
        for (int i = 0; i < total; i++)
        {
            var r = refs.Element(new ElementInfo { Pid = 1, RuntimeId = $"42.{i}" }, Desc(i));
            oldest ??= r;
            writer.Observe(Encoded(++seq, r));
            if (i % 7 == 0) writer.Observe(Encoded(++seq, r));          // seen twice: still one entry
            if ((i + 1) % perInterval == 0) saved.Add(writer.TakeChanges().elements.Length);
            Assert.True(writer.Pending <= perInterval);
        }
        Assert.Equal(total / perInterval, saved.Count);
        Assert.All(saved, n => Assert.Equal(perInterval, n));        // every save: what changed in its interval
        Assert.Equal(refs.MaxDescriptions, refs.DescriptionCount);   // capped, least recently used evicted
        Assert.Equal(0, writer.Pending);

        // a quiet interval: two elements seen again → only they are pending; the one whose descriptor was evicted long
        // ago (its entry is already saved) is skipped, nothing else is re-encrypted
        writer.Observe(Encoded(++seq, oldest!));
        var recent = refs.Element(new ElementInfo { Pid = 1, RuntimeId = $"42.{total - 1}" });
        writer.Observe(Encoded(++seq, recent));
        Assert.Equal(2, writer.Pending);
        var changes = writer.TakeChanges();
        Assert.Equal(recent, Assert.Single(changes.elements).@ref);
        Assert.Equal((seq, seq), (changes.elements.Head.firstSeq, changes.elements.Head.lastSeq));
        Assert.Empty(writer.TakeChanges().elements);
    }

    [Fact]
    public void TakeChangesHonoursTheBatchLimitInFirstSeenOrder()
    {
        var refs = new RefRegistry();
        var privacy = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } });
        var writer = new ElementTableWriter(Id, refs, privacy);
        var r = Enumerable.Range(0, 5).Select(i => refs.Element(new ElementInfo { Pid = 1, RuntimeId = $"{i}" }, Desc(i))).ToList();
        for (int i = 0; i < 5; i++) writer.Observe(Encoded(i + 1, r[i]));
        Assert.Equal([r[0], r[1]], writer.TakeChanges(2).elements.Select(e => e.@ref));
        writer.Observe(Encoded(6, r[0]));                             // taken, then seen again: pending again
        Assert.Equal([r[2], r[3], r[4], r[0]], writer.TakeChanges().elements.Select(e => e.@ref));
    }

    [Fact]
    public void RecentlyUsedDescriptorsSurviveEviction()
    {
        var refs = new RefRegistry { MaxDescriptions = 3 };
        var a = refs.Element(new ElementInfo { Pid = 1, RuntimeId = "1" }, Desc(1));
        var b = refs.Element(new ElementInfo { Pid = 1, RuntimeId = "2" }, Desc(2));
        var c = refs.Element(new ElementInfo { Pid = 1, RuntimeId = "3" }, Desc(3));
        Assert.NotNull(refs.PathOf(b));                               // rendered (and cached)
        Assert.NotNull(refs.Describe(a));                             // a and c used: b is now the oldest
        Assert.NotNull(refs.Describe(c));
        refs.Element(new ElementInfo { Pid = 1, RuntimeId = "4" }, Desc(4));
        Assert.NotNull(refs.Describe(a));
        Assert.Null(refs.Describe(b));
        Assert.Null(refs.PathOf(b));                                  // the rendered path went with it
        Assert.Equal(b, refs.Element(new ElementInfo { Pid = 1, RuntimeId = "2" }, Desc(2))); // the ref itself is kept
        Assert.Equal(3, refs.DescriptionCount);
    }

    [Fact]
    public void TheStoreMergesSeqRangesOfIncrementalSaves()
    {
        using var w = StoreWriter.Open(_root, new InsecureTestKeyProvider(Path.Combine(_root, InsecureTestKeyProvider.FileName)), Id);
        w.SaveElements([new ElementRow("e1", 3, 5, "{\"ref\":\"e1\",\"firstSeq\":3,\"lastSeq\":5}"), new ElementRow("e2", 4, 4, "{\"ref\":\"e2\",\"firstSeq\":4,\"lastSeq\":4}")]);
        w.SaveElements([new ElementRow("e1", 9, 12, "{\"ref\":\"e1\",\"firstSeq\":9,\"lastSeq\":12,\"x\":1}")]);
        using var s = EventStore.OpenExisting(_root, new InsecureTestKeyProvider(Path.Combine(_root, InsecureTestKeyProvider.FileName)))!;
        var lines = s.ReadElements(Id).Lines.Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(["e1", "e2"], lines.Select(n => n["ref"]!.GetValue<string>()));
        Assert.Equal((3L, 12L, 1), (lines[0]["firstSeq"]!.GetValue<long>(), lines[0]["lastSeq"]!.GetValue<long>(), lines[0]["x"]!.GetValue<int>()));
    }

    [Fact]
    public async Task ThePipelineSavesOnlyNewlySeenElements()
    {
        var store = new RecordingStore(_root, new InsecureTestKeyProvider(Path.Combine(_root, InsecureTestKeyProvider.FileName)));
        var refs = new RefRegistry();
        var e1 = refs.Element(new ElementInfo { Pid = 1, RuntimeId = "1" }, Desc(1));
        var e2 = refs.Element(new ElementInfo { Pid = 1, RuntimeId = "2" }, Desc(2));
        var saves = new List<string>();
        var saved = new SemaphoreSlim(0);
        var src = new Paced(
        [
            new RawEvent(SourceNames.Input, DateTimeOffset.Now, "click", new RawSubject("Element") { Ref = e1 }) { App = App },
            new RawEvent(SourceNames.Input, DateTimeOffset.Now, "click", new RawSubject("Element") { Ref = e2 }) { App = App },
            new RawEvent(SourceNames.Input, DateTimeOffset.Now, "click", new RawSubject("Element") { Ref = e1 }) { App = App },
        ], ct => saved.WaitAsync(ct)); // the next click only once the previous one was written and saved
        using (var sink = new StoreEventSink(store.OpenWriter(Id, new StoreWriterOptions())))
        {
            await new RecordingPipeline([src], new PipelineOptions
            {
                RecordingId = Id,
                Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, HashKey = new byte[32] },
                Elements = refs,
                SaveElements = t => { saves.Add(string.Join(",", t.elements.Select(e => e.@ref))); sink.SaveElements(t); saved.Release(); },
                ElementSaveBatch = 1,                                   // save as soon as anything changed
                FusionWindow = TimeSpan.FromMilliseconds(10),
                ReorderHold = TimeSpan.FromMilliseconds(10),
            }, sink).RunUntilAsync(src.Done);
        }
        Assert.Equal([e1, e2, e1], saves);                            // one entry per save, never the whole table
        var table = Truestep.Record.Schema.Json.deserialize<Truestep.Record.Schema.ElementTable>(store.Reader.ReadElementsJson(Id)!);
        Assert.Equal([e1, e2], table.elements.Select(e => e.@ref));  // first-saved order is kept
        var seqs = store.Reader.ReadEvents(Id).Lines.Select(l => JsonNode.Parse(l)!)
            .Where(n => n["subject"]?["ref"]?.GetValue<string>() == e1).Select(n => n["seq"]!.GetValue<long>()).ToList();
        Assert.Equal(2, seqs.Count);
        Assert.Equal((seqs.Min(), seqs.Max()), (table.elements.Head.firstSeq, table.elements.Head.lastSeq));
    }

    /// <summary>Writes one event at a time, each after <paramref name="next"/> lets it (instead of after a fixed gap,
    /// which a loaded machine may not keep), then reports <see cref="Done"/>.</summary>
    private sealed class Paced(IEnumerable<RawEvent> events, Func<CancellationToken, Task> next) : ISource
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => SourceNames.Input;
        public SourceHealth Health { get; } = new();
        public Task Done => _done.Task;
        public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            foreach (var e in events)
            {
                await output.WriteAsync(e with { Time = DateTimeOffset.Now }, ct);
                await next(ct);
            }
            _done.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
