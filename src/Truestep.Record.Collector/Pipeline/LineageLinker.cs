using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>
/// Links a pasted image to the AI prompt it was attached to (docs/lineage.md): the browser probe reports a
/// <c>clipboard_image</c> attachment without a clipboard number (the page cannot know it); the input hook's
/// <c>paste</c> into the same browser carries it. Before the privacy filter, in event-time order (after fusion), this
/// stage remembers which clipboard numbers held an image and the pastes per process since that process's last prompt,
/// and gives each <c>clipboard_image</c> attachment without <c>clipSeq</c> the number of an image paste into the same
/// process (oldest unused first, at most <see cref="MaxAge"/> before the prompt). Single-threaded.
/// </summary>
public sealed class LineageLinker
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    private readonly HashSet<long> _bitmaps = [];
    private readonly Queue<long> _bitmapOrder = new();
    /// <summary>Image pastes per process and tab (the hook's paste does not know the tab: it is the tab the user last
    /// acted in, from the browser probe's events).</summary>
    private readonly Dictionary<(int pid, string? tab), List<(DateTimeOffset t, long clipSeq)>> _pastes = [];
    private readonly Dictionary<int, string> _activeTab = [];

    private static string? TabOf(RawSubject s) =>
        s.Kind == "Window" && s.Ref is { } r && r.StartsWith('t') ? r : s.TopLevelRef is { } t && t.StartsWith('t') ? t : null;

    public long Linked { get; private set; }

    private static long? Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public FusedEvent Apply(FusedEvent f)
    {
        var e = f.Event;
        var p = e.Payload;
        if (e.App is { } a0 && (e.Source == SourceNames.Browser || f.Sources.Contains(SourceNames.Browser)) && e.Verb != "ai_answer" && TabOf(e.Subject) is { } tab)
            _activeTab[a0.Pid] = tab; // the tab the user acts in
        if (p == null) return f;
        if (e.Verb == "clipboard_update" && Long(p["clipSeq"]) is { } seq)
        {
            bool bitmap = p["formats"] is JsonArray formats && Sources.Lineage.LineageState.IsBitmapFormats(formats.Select(x => Str(x) ?? "").ToList());
            if (bitmap && _bitmaps.Add(seq))
            {
                _bitmapOrder.Enqueue(seq);
                while (_bitmapOrder.Count > 256) _bitmaps.Remove(_bitmapOrder.Dequeue());
            }
            return f;
        }
        if (e.Verb == "paste" && e.App is { } app && Long(p["clipSeq"]) is { } pasted)
        {
            var key = (app.Pid, TabOf(e.Subject) ?? _activeTab.GetValueOrDefault(app.Pid));
            if (!_pastes.TryGetValue(key, out var list)) _pastes[key] = list = [];
            list.Add((e.Time, pasted));
            if (list.Count > 32) list.RemoveAt(0);
            return f;
        }
        if (e.Verb == "ai_prompt" && e.App is { } a && Str(p["kind"]) == "AiPrompt") return Prompt(f, p, (a.Pid, TabOf(e.Subject)));
        return f;
    }

    private FusedEvent Prompt(FusedEvent f, JsonObject p, (int pid, string? tab) pid)
    {
        var e = f.Event;
        var candidates = _pastes.TryGetValue(pid, out var l)
            ? l.Where(x => _bitmaps.Contains(x.clipSeq) && e.Time - x.t <= MaxAge && x.t <= e.Time).Select(x => x.clipSeq).Distinct().ToList()
            : [];
        _pastes.Remove(pid); // the next prompt only gets the pastes after this one
        if (p["attachments"] is not JsonArray atts || candidates.Count == 0) return f;
        JsonObject? copy = null;
        int next = 0;
        for (int i = 0; i < atts.Count && next < candidates.Count; i++)
        {
            if (atts[i] is not JsonObject att || Str(att["kind"]) != "clipboard_image" || att.ContainsKey("clipSeq")) continue;
            copy ??= (JsonObject)p.DeepClone();
            ((JsonObject)((JsonArray)copy["attachments"]!)[i]!)["clipSeq"] = candidates[next++];
            Linked++;
        }
        return copy == null ? f : f with { Event = e with { Payload = copy } };
    }
}
