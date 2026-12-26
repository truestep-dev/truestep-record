using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>
/// Last stage before the file: assigns <c>seq</c>, links effects to their likely cause (<c>causedBy</c> +
/// <c>causeConfidence</c>), derives the <c>actor</c> and encodes the event in the schema's JSON shape
/// (schema/truestep-record-event.schema.json). Single-threaded.
/// <para>Causality is a heuristic: an effect points at the latest input-family event within <see cref="CausalWindow"/>
/// in the same process (or where either process is unknown). Inputs never get a cause and effects are never causes,
/// so every effect of one click points at that click (star shape).</para>
/// </summary>
public sealed class EventEncoder(string recordingId, TimeSpan? causalWindow = null)
{
    public const string SchemaVersion = "0.2";

    public string RecordingId { get; } = recordingId;
    public TimeSpan CausalWindow { get; } = causalWindow ?? TimeSpan.FromSeconds(2);
    public long LastSeq { get; private set; }

    private (long seq, DateTimeOffset t, int? pid, string subjectKey, IReadOnlyList<string> ancestors)? _lastCause;

    /// <summary>Encodes one fused event (after the privacy filter) and returns its JSON object.</summary>
    public JsonObject Encode(FusedEvent f)
    {
        var e = f.Event;
        long seq = ++LastSeq;
        long? causedBy = null;
        string? confidence = null;
        if (e.IsCause)
            _lastCause = (seq, e.Time, e.App?.Pid, e.Subject.Key, e.Subject.AncestorRefs);
        else if (!Truestep.Record.Schema.Verbs.uncaused.Contains(e.Verb) && _lastCause is { } c && e.Time - c.t <= CausalWindow && e.Time >= c.t && (c.pid == null || e.App == null || c.pid == e.App.Pid))
        {
            causedBy = c.seq;
            confidence = c.pid == null || e.App == null ? "timeWindowOnly"
                : c.subjectKey == e.Subject.Key || (e.Subject.Ref != null && c.ancestors.Contains(e.Subject.Ref)) ? "sameElement"
                : "sameProcess";
        }
        var actor = Truestep.Record.Schema.ActorModule.Derive(e.Verb, e.Subject.Kind, e.App != null, confidence);

        // property order = schema order, so files are stable and diff-friendly
        var o = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["seq"] = seq,
            ["t"] = e.Time,
            ["session"] = RecordingId,
            ["source"] = new JsonArray(f.Sources.Select(s => (JsonNode)JsonValue.Create(s)).ToArray()),
        };
        if (e.App != null)
        {
            var app = new JsonObject { ["pid"] = e.App.Pid, ["exe"] = e.App.Exe };
            if (e.App.Title != null) app["title"] = e.App.Title;
            if (e.App.Tech != null) app["tech"] = e.App.Tech;
            o["app"] = app;
        }
        o["subject"] = Subject(e.Subject);
        o["verb"] = e.Verb;
        if (actor != null) o["actor"] = actor;
        if (Value(e.Before) is { } before) o["before"] = before;
        if (Value(e.After) is { } after) o["after"] = after;
        if (causedBy != null) { o["causedBy"] = causedBy; o["causeConfidence"] = confidence; }
        if (f.Count > 1) o["count"] = f.Count;
        if (e.PartialReason != null) { o["partial"] = true; o["partialReason"] = e.PartialReason; }
        if (e.Payload != null) o["payload"] = e.Payload.DeepClone();
        return o;
    }

    private static JsonObject Subject(RawSubject s)
    {
        var o = new JsonObject { ["kind"] = s.Kind };
        void Add(string k, string? v) { if (v != null) o[k] = v; }
        Add("ref", s.Ref); Add("topLevelRef", s.TopLevelRef); Add("name", s.Name); Add("controlType", s.ControlType); Add("automationId", s.AutomationId);
        Add("className", s.ClassName); Add("path", s.Path); Add("url", s.Url);
        Add("conversationHash", s.ConversationHash);
        if (s.TurnIndex is { } turn) o["turnIndex"] = turn;
        return o;
    }

    /// <summary>Schema ValueRepr. A <see cref="RawValue.Plain"/> reaching this point was allowed by the privacy filter.</summary>
    internal static JsonNode? Value(RawValue? v) => v switch
    {
        null => null,
        RawValue.NotRead => JsonValue.Create("NotRead"),
        RawValue.Empty => JsonValue.Create("Empty"),
        RawValue.Plain p => new JsonObject { ["kind"] = "Text", ["text"] = p.Text },
        RawValue.Label l => new JsonObject { ["kind"] = "Text", ["text"] = l.Text },
        RawValue.Masked m => m.Hash == null
            ? new JsonObject { ["kind"] = "Masked", ["valueType"] = m.ValueType, ["len"] = m.Length }
            : new JsonObject { ["kind"] = "Masked", ["valueType"] = m.ValueType, ["len"] = m.Length, ["hash"] = m.Hash },
        _ => null,
    };
}
