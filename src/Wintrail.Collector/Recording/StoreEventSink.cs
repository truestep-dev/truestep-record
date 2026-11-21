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

    public void Write(JsonObject encoded) => writer.Add(JsonlWriter.Serialize(encoded));

    public void Commit() => writer.Commit();

    public void SaveElements(ElementTable table) =>
        writer.SaveElements(table.elements.Select(e => new ElementRow(e.@ref, e.firstSeq, e.lastSeq, Json.serialize(e))).ToList());

    public void Dispose() => writer.Dispose();
}
