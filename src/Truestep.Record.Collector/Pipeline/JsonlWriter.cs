using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>Where the pipeline's consumer task puts encoded events. Called from that one task only.</summary>
public interface IEventSink
{
    /// <summary>Events accepted so far.</summary>
    long Written { get; }

    void Write(JsonObject encoded);

    /// <summary>Writes an event that holds data kept only because of the user's value window (<paramref name="hasValues"/>):
    /// a sink with retention flags it (the store's <c>has_values</c>); others write it as usual.</summary>
    void Write(JsonObject encoded, bool hasValues) => Write(encoded);

    /// <summary>Called on every pipeline tick (about 4 times a second) and at stop: make what was written durable.</summary>
    void Commit();
}

/// <summary>Appends one JSON object per line (UTF-8, no BOM). Flushed after every line so readers can tail the file.
/// The recorder writes to the store; JSONL is the export format and what the tests read.</summary>
public sealed class JsonlWriter : IEventSink, IDisposable
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly TextWriter _w;
    private readonly bool _owns;
    public long Written { get; private set; }

    public JsonlWriter(TextWriter writer, bool ownsWriter = false) { _w = writer; _owns = ownsWriter; }

    public static JsonlWriter OpenFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        return new JsonlWriter(new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true }, ownsWriter: true);
    }

    /// <summary>The JSON line of an encoded event (no trailing newline): the same text in JSONL and in the store.</summary>
    public static string Serialize(JsonObject o) => o.ToJsonString(Options);

    public void Write(JsonObject o)
    {
        _w.Write(Serialize(o));
        _w.Write('\n');
        Written++;
    }

    public void Commit() => _w.Flush();

    public void Dispose()
    {
        _w.Flush();
        if (_owns) _w.Dispose();
    }
}
