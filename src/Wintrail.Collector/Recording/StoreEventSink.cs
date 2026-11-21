using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Wintrail.Schema;
using Wintrail.Store;

namespace Wintrail.Collector.Recording;

/// <summary>Pipeline sink that writes to the store (<see cref="StoreWriter"/>): events are buffered on the consumer
/// task and committed in batches on its ticks; the element table goes to the <c>elements</c> table.</summary>
public sealed class StoreEventSink(StoreWriter writer) : IEventSink, IDisposable
{
    public long Written => writer.Written;

    /// <summary>Health of the store side: Degraded while writes fail (events are kept in memory and retried).</summary>
    public (Pipeline.HealthState State, string? Detail) Health =>
        writer.Degraded ? (Pipeline.HealthState.Degraded, writer.LastError) : (Pipeline.HealthState.Healthy, null);

    public void Write(JsonObject encoded) => writer.Add(JsonlWriter.Serialize(encoded));

    public void Commit() => writer.Commit();

    public void SaveElements(ElementTable table) =>
        writer.SaveElements(table.elements.Select(e => new ElementRow(e.@ref, e.firstSeq, e.lastSeq, Json.serialize(e))).ToList());

    public void Dispose() => writer.Dispose();
}
