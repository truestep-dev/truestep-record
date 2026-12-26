using System.Text.Json;

namespace Truestep.Record.Store;

/// <summary>One event as stored: the columns a query or retention needs, and the full event JSON line (encrypted in
/// the database). <see cref="Json"/> is kept byte for byte, so an export reproduces exactly what was written.</summary>
public sealed record EventRow(long Seq, DateTimeOffset T, string Verb, string? Actor, string? AppExe, string? SubjectRef, long? CausedBy, string Json)
{
    /// <summary>The event holds data kept only because of the user's value window (column <c>has_values</c>; no content):
    /// it is redacted or deleted after the value retention.</summary>
    public bool HasValues { get; init; }

    /// <summary>Reads the indexed fields from an event JSON line (docs/event-schema.md). Throws <see cref="FormatException"/>
    /// when <c>seq</c>, <c>t</c> or <c>verb</c> is missing.</summary>
    public static EventRow Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) throw new FormatException("event is not a JSON object");
            long seq = e.TryGetProperty("seq", out var s) && s.TryGetInt64(out var sv) ? sv : throw new FormatException("event without seq");
            var t = e.TryGetProperty("t", out var tp) && tp.ValueKind == JsonValueKind.String && tp.TryGetDateTimeOffset(out var tv) ? tv : throw new FormatException("event without t");
            var verb = Str(e, "verb") ?? throw new FormatException("event without verb");
            string? exe = e.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.Object ? Str(app, "exe") : null;
            string? subjectRef = e.TryGetProperty("subject", out var subj) && subj.ValueKind == JsonValueKind.Object ? Str(subj, "ref") : null;
            long? causedBy = e.TryGetProperty("causedBy", out var c) && c.TryGetInt64(out var cv) ? cv : null;
            return new EventRow(seq, t, verb, Str(e, "actor"), exe, subjectRef, causedBy, json);
        }
        catch (JsonException ex) { throw new FormatException("event is not valid JSON: " + ex.Message, ex); }
    }

    /// <summary>The <c>seq</c> of a JSON line, or null if it has none.</summary>
    public static long? TrySeq(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("seq", out var s) && s.TryGetInt64(out var v) ? v : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}

/// <summary>One element-table entry as stored: the entry JSON (schema <c>ElementEntry</c>) is encrypted.</summary>
public sealed record ElementRow(string Ref, long FirstSeq, long LastSeq, string Json)
{
    /// <summary>The element was seen in an event with window-only data, so its names may come from page content.</summary>
    public bool HasValues { get; init; }
}
