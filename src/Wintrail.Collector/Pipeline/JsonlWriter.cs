using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wintrail.Collector.Pipeline;

/// <summary>Appends one JSON object per line (UTF-8, no BOM). Flushed after every line so readers can tail the file.</summary>
public sealed class JsonlWriter : IDisposable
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

    public void Write(JsonObject o)
    {
        _w.WriteLine(o.ToJsonString(Options));
        Written++;
    }

    public void Dispose()
    {
        _w.Flush();
        if (_owns) _w.Dispose();
    }
}
