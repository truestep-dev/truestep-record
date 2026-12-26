using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>
/// Facts that help a tool replay what was recorded (docs/event-schema.md#replay-facts): the <c>Input</c> payload's
/// <c>uniqueness</c> and <c>target</c>. Builders only; the sources decide what they can observe.
/// </summary>
public static class ReplayFacts
{
    /// <summary>The control patterns of <c>target.patterns</c>, in this order.</summary>
    public static readonly IReadOnlyList<string> PatternNames = ["Invoke", "Value", "Toggle", "SelectionItem", "ExpandCollapse", "ScrollItem"];

    /// <summary>Counting stops here: 2 means "two or more".</summary>
    public const int Cap = 2;

    /// <summary><c>uniqueness</c>: per locator the number of elements with the same control type and value (capped at
    /// <see cref="Cap"/>); null and 0 counts are left out (0: the element was not found in its own scope, so the count
    /// says nothing); null when nothing was counted, except for scope <c>skipped-large</c> (an element inside a list,
    /// tree, grid or table: not counted on purpose). <paramref name="scope"/>: window | container | page | skipped-large.</summary>
    public static JsonObject? Uniqueness(int? automationId, int? name, int? path, string? scope = null)
    {
        var o = new JsonObject();
        if (automationId is >= 1 and var a) o["automationId"] = Math.Min(a, Cap);
        if (name is >= 1 and var n) o["name"] = Math.Min(n, Cap);
        if (path is >= 1 and var p) o["path"] = Math.Min(p, Cap);
        if (o.Count == 0 && scope != Sources.Desktop.ScopeCounter.SkippedLarge) return null;
        if (scope != null) o["scope"] = scope;
        return o;
    }

    /// <summary>The name to count, when the record keeps it as it is: a name the label redaction would change (an
    /// e-mail address, a long number) is not counted (null).</summary>
    public static string? KeptName(string? name) =>
        string.IsNullOrEmpty(name) || PrivacyFilter.Redact(name) != name || name.Length > 200 ? null : name;

    /// <summary><c>target</c>: the target's state when the input happened. <paramref name="patterns"/> are filtered to
    /// <see cref="PatternNames"/> and written in that order.</summary>
    public static JsonObject Target(bool enabled, bool? offscreen, bool? readOnly, IEnumerable<string> patterns)
    {
        var set = patterns.ToHashSet(StringComparer.Ordinal);
        var o = new JsonObject { ["enabled"] = enabled };
        if (offscreen is { } off) o["offscreen"] = off; // absent: not read
        if (readOnly is { } r) o["readOnly"] = r;
        o["patterns"] = new JsonArray(PatternNames.Where(set.Contains).Select(p => (JsonNode)JsonValue.Create(p)).ToArray());
        return o;
    }

    /// <summary>Adds <c>uniqueness</c> / <c>target</c> to an <c>Input</c> payload (in the schema's field order, after the
    /// lineage fields). Returns a copy; null parts are left out.</summary>
    public static JsonObject WithFacts(JsonObject? input, JsonObject? uniqueness, JsonObject? target)
    {
        var o = input == null ? new JsonObject { ["kind"] = "Input" } : (JsonObject)input.DeepClone();
        if (uniqueness != null) { o.Remove("uniqueness"); o["uniqueness"] = uniqueness; }
        if (target != null)
        {
            o.Remove("target"); // stays last
            o["target"] = target;
        }
        return o;
    }
}

/// <summary>
/// <c>target.enabledAt</c>: when an input's target last became enabled, from the recording's own
/// <c>enabled_change</c> events (UI Automation IsEnabled changes of subscribed windows; a reported "enabled" always
/// follows "disabled": the first, default value of an element is not reported). Single-threaded (pipeline consumer),
/// applied in event-time order after the element identity.
/// </summary>
public sealed class EnabledTracker(Func<string, IReadOnlyList<string>>? aliasesOf = null)
{
    public const int MaxElements = 20_000;
    private readonly Dictionary<string, DateTimeOffset> _enabledAt = [];

    public FusedEvent Apply(FusedEvent f)
    {
        var e = f.Event;
        if (e.Subject.Ref is not { } r) return f;
        if (e.Verb == "enabled_change")
        {
            switch (e.After)
            {
                case RawValue.Label { Text: "enabled" }:
                    if (_enabledAt.Count >= MaxElements) _enabledAt.Clear();
                    _enabledAt[r] = e.Time;
                    break;
                case RawValue.Label { Text: "disabled" }:
                    _enabledAt.Remove(r);
                    break;
            }
            return f;
        }
        if (!e.IsCause || e.Payload?["target"] is not JsonObject target || target.ContainsKey("enabledAt")) return f;
        // the element under any of its refs: an enabled_change written before a web element's two refs were matched
        // carries the other one
        DateTimeOffset? at = null;
        foreach (var x in (IEnumerable<string>)[r, .. aliasesOf?.Invoke(r) ?? []])
            if (_enabledAt.TryGetValue(x, out var t) && t <= e.Time && (at == null || t > at)) at = t;
        if (at == null) return f;
        var payload = (JsonObject)e.Payload.DeepClone();
        ((JsonObject)payload["target"]!)["enabledAt"] = at.Value;
        return f with { Event = e with { Payload = payload } };
    }
}

/// <summary>Version facts about an application's executable (<c>app_seen</c>). No path.</summary>
public sealed record AppVersionInfo(string? FileVersion, string? ProductVersion, int? Bitness);

/// <summary>
/// <c>app_seen</c>: written once per application (executable name, case-insensitive) right before its first event in
/// the recording, with the executable's version, bitness and UI technology. Applications the privacy filter does not
/// let through never get one (it is built from an event that passed the filter). Single-threaded.
/// </summary>
public sealed class AppSeenTracker(Func<int, string, AppVersionInfo?>? versionOf = null)
{
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<AppVersionInfo?>> _lookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long writing an event may wait for its application's version facts (they are looked up on the
    /// thread pool from the moment the application's first raw event enters the pipeline; <see cref="Prefetch"/>).</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Starts the version lookup of a raw event's application off the pipeline's consumer thread (reading an
    /// executable's version resource can take a while: a network drive, a scanner).</summary>
    public void Prefetch(RawEvent e)
    {
        if (versionOf == null || e.App is not { } app || string.IsNullOrEmpty(app.Exe)) return;
        var exe = Path.GetFileName(app.Exe.Replace('\\', '/'));
        if (_seen.Contains(exe) || _lookups.ContainsKey(exe) || _lookups.Count > 1000) return;
        _lookups[exe] = Task.Run(() =>
        {
            try { return versionOf(app.Pid, app.Exe); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { return null; }
        });
    }

    /// <summary>The <c>app_seen</c> event to write before <paramref name="f"/> (which passed the privacy filter), or null.</summary>
    public FusedEvent? FirstOf(FusedEvent f)
    {
        if (f.Event.App is not { } app || string.IsNullOrEmpty(app.Exe) || f.Event.Verb == "app_seen") return null;
        var exe = Path.GetFileName(app.Exe.Replace('\\', '/'));
        if (_seen.Contains(exe)) return null;
        if (!_lookups.ContainsKey(exe)) Prefetch(f.Event); // not seen as a raw event (a synthesized one): look it up now
        _seen.Add(exe);
        AppVersionInfo? v = null;
        _lookups.Remove(exe, out var lookup);
        if (lookup != null && lookup.Wait(Wait)) v = lookup.Result; // else written without versions
        var payload = new JsonObject { ["kind"] = "AppSeen", ["exe"] = exe };
        if (Clean(v?.FileVersion) is { } fv) payload["fileVersion"] = fv;
        if (Clean(v?.ProductVersion) is { } pv) payload["productVersion"] = pv;
        if (v?.Bitness is 32 or 64) payload["bitness"] = v.Bitness;
        if (app.Tech != null) payload["tech"] = app.Tech;
        var e = new RawEvent(SourceNames.Recorder, f.Event.Time, "app_seen", new RawSubject("Process") { Name = exe })
        {
            App = app with { Title = null },
            Payload = payload,
        };
        return new FusedEvent(e, [SourceNames.Recorder], 1);
    }

    /// <summary>A version string as written: trimmed, at most 64 characters, nothing that looks like a path.</summary>
    internal static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.Contains('\\') || s.Contains('/') || s.Contains(':')) return null;
        return s.Length > 64 ? s[..64] : s;
    }
}
