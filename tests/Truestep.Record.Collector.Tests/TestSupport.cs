using System.Text.Json.Nodes;
using System.Threading.Channels;
using Json.Schema;
using Truestep.Record.Collector.Pipeline;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>
/// Waiting in tests without racing the clock. Tests wait for what they need to have happened (an event written, a
/// source done, a health line) — never for a fixed time — and these bounds only end a test that would otherwise hang.
/// They are generous because the whole solution's test assemblies run in parallel on a loaded machine.
/// </summary>
internal static class Wait
{
    public static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    /// <summary>Polls <paramref name="condition"/> until it holds or <see cref="Generous"/> passes; the caller then
    /// asserts as before (so a timeout fails with the test's own message).</summary>
    public static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    /// <summary>Runs the pipeline until <paramref name="until"/> completes, then stops it like the recorder does
    /// (cancellation: the stop path drains the channel and flushes everything held) and waits for it to end.</summary>
    public static async Task RunUntilAsync(this RecordingPipeline pipeline, Task until)
    {
        using var cts = new CancellationTokenSource();
        var run = pipeline.RunAsync(cts.Token);
        try
        {
            // a pipeline that ends (or fails) on its own first is reported, not waited out
            await (await Task.WhenAny(until, run).WaitAsync(Generous));
        }
        finally
        {
            await cts.CancelAsync();
            await run.WaitAsync(Generous);
        }
    }
}

/// <summary>A source that writes its events, reports that it has (<see cref="Written"/>), then runs until stopped.</summary>
internal sealed class ScriptedSource(IEnumerable<RawEvent> events, string name = SourceNames.Uia) : ISource
{
    private readonly TaskCompletionSource _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string Name => name;
    public SourceHealth Health { get; } = new();
    public Task Written => _written.Task;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        foreach (var e in events) await output.WriteAsync(e, ct);
        _written.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
    }
}

/// <summary>
/// A sink that passes everything to <paramref name="inner"/> and lets a test wait until the pipeline has written an
/// event (<see cref="WhenWritten"/>) or finished more ticks (<see cref="AfterTicks"/>: the pipeline commits once per
/// tick). The pipeline calls it from its one consumer task; waits are completed asynchronously.
/// </summary>
internal sealed class WatchedSink(IEventSink inner) : IEventSink
{
    private readonly Lock _gate = new();
    private readonly List<JsonObject> _written = [];
    private readonly List<(Func<JsonObject, bool> match, int count, TaskCompletionSource done)> _waits = [];
    private readonly List<(long commits, TaskCompletionSource done)> _tickWaits = [];
    private long _commits;

    public long Written => inner.Written;

    public void Write(JsonObject encoded) => Write(encoded, false);

    public void Write(JsonObject encoded, bool hasValues)
    {
        inner.Write(encoded, hasValues);
        var copy = (JsonObject)encoded.DeepClone();
        lock (_gate)
        {
            _written.Add(copy);
            foreach (var w in _waits.ToList())
                if (_written.Count(w.match) >= w.count) { w.done.TrySetResult(); _waits.Remove(w); }
        }
    }

    public void Commit()
    {
        inner.Commit();
        lock (_gate)
        {
            _commits++;
            foreach (var w in _tickWaits.ToList())
                if (_commits >= w.commits) { w.done.TrySetResult(); _tickWaits.Remove(w); }
        }
    }

    /// <summary>Completes once <paramref name="count"/> written events match.</summary>
    public Task WhenWritten(Func<JsonObject, bool> match, int count = 1)
    {
        lock (_gate)
        {
            if (_written.Count(match) >= count) return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waits.Add((match, count, done));
            return done.Task;
        }
    }

    /// <summary>Completes after the pipeline has committed <paramref name="ticks"/> more times from now: everything it
    /// could read before this call has then been through at least one full tick.</summary>
    public Task AfterTicks(int ticks)
    {
        lock (_gate)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _tickWaits.Add((_commits + ticks, done));
            return done.Task;
        }
    }

    public static Func<JsonObject, bool> Verb(string verb) => o => (string?)o["verb"] == verb;
    public static Func<JsonObject, bool> State(string state) =>
        o => (string?)o["verb"] == "recording_state" && (string?)o["payload"]?["state"] == state;
}

/// <summary>A [Fact] that only runs on Windows (skipped elsewhere, e.g. on Linux CI).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "requires Windows";
    }
}

internal static class Repo
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "global.json"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    private static readonly Lazy<JsonSchema> EventSchema = new(() =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(Root, "schema", "truestep-record-event.schema.json"))));

    // JsonSchema.Net 7.x: evaluating one JsonSchema instance from several threads at once is not thread-safe (it
    // reports spurious oneOf / required failures under parallel test runs), so evaluations are serialised.
    private static readonly Lock EvaluateLock = new();

    public static IReadOnlyList<string> SchemaErrors(JsonNode node)
    {
        // re-parse: values created from CLR objects (e.g. DateTimeOffset) are only typed once written as JSON
        var instance = JsonNode.Parse(node.ToJsonString());
        EvaluationResults r;
        lock (EvaluateLock)
            r = EventSchema.Value.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
        if (r.IsValid) return [];
        return r.Details.Where(d => d.Errors != null)
            .SelectMany(d => d.Errors!.Select(kv => $"{d.InstanceLocation}: {kv.Key}: {kv.Value}")).DefaultIfEmpty("invalid").ToList();
    }
}
