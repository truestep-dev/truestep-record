namespace Wintrail.Collector.Pipeline;

/// <summary>
/// Decides whether a value typed in the value window may be written as text (docs/privacy.md, "Only settled values").
/// While a field is typed in, its value passes through prefixes of the final value ("MyNumber 1234567890" on the way to
/// a 12-digit number, "sato@e" on the way to an address) that no masking rule can recognise. This stage changes no
/// event — the events, their order, causes and lineage are the fusion stage's — it only replaces values that are not
/// settled with <c>NotRead</c>:
/// <list type="bullet">
/// <item>A <c>value_change</c> whose value would be written as text (<see cref="KeepsText"/>: inside the value window)
/// is held until it is decided: <b>settled</b> when no further <c>value_change</c> of the same field (process + subject)
/// comes within <see cref="Gap"/> of it, or the focus leaves the field first (a focus on another element of the
/// process, a foreground change); <b>not settled</b> when the next change of the field comes within the gap, or a cut
/// (<see cref="Cut"/>: the window's end, a lock, a pause, the stop) comes first.</item>
/// <item>The value after is text only when settled; the value before only when it is the field's last settled value
/// (or the field had no value change at all before: its value from before the recording saw it).</item>
/// <item>Everything else passes unchanged and at once — unless a held value is before it: events are released in the
/// order they came, so a held value holds the events after it too (at most <see cref="Gap"/> of wall time).</item>
/// </list>
/// Single-threaded (the pipeline's consumer).
/// </summary>
public sealed class ValueSettle(Func<FusedEvent, bool> keepsText, TimeSpan? gap = null)
{
    /// <summary>A value is settled when no change of its field follows within this time (event time), and held at most
    /// this long (wall time) for the decision.</summary>
    public TimeSpan Gap { get; } = gap ?? TimeSpan.FromMilliseconds(1500);

    /// <summary>Whether the privacy filter would write a value of this event as text (the value window).</summary>
    public Func<FusedEvent, bool> KeepsText { get; } = keepsText;

    private sealed class Item(FusedEvent f, DateTimeOffset arrived, string? field)
    {
        public FusedEvent Event = f;
        public readonly DateTimeOffset Arrived = arrived;
        /// <summary>The field of a held value change; null = passes as it is.</summary>
        public readonly string? Field = field;
        public bool? Settled = field == null ? true : null;
    }

    private readonly Queue<Item> _queue = new();
    private readonly Dictionary<string, string> _lastSettled = [];
    private readonly HashSet<string> _seen = [];

    public int Held => _queue.Count;

    private static string FieldOf(RawEvent e) => $"{e.App?.Pid}|{e.Subject.Key}";

    private static bool IsReadText(RawValue? v) => v is RawValue.Plain { IsPassword: false } or RawValue.Empty;

    /// <summary>A value change whose value would be written as text: held until it is decided.</summary>
    public bool Holds(FusedEvent f) =>
        f.Event.Verb == "value_change" && (IsReadText(f.Event.After) || f.Event.Before is RawValue.Plain { IsPassword: false }) && KeepsText(f);

    /// <summary>Adds a fused event; returns the events that can be written now, in the order they came.</summary>
    public IReadOnlyList<FusedEvent> Push(FusedEvent f, DateTimeOffset now)
    {
        var e = f.Event;
        foreach (var x in _queue)
        {
            if (x.Settled != null) continue;
            var held = x.Event.Event;
            if (e.Verb == "value_change" && FieldOf(e) == x.Field)
                x.Settled = e.Time - held.Time > Gap;                     // the next change of the field
            else if (e.Time - held.Time > Gap)
                x.Settled = true;                                          // later than the gap: nothing came in it
            else if (e.Verb == "foreground" || e.Verb == "focus" && e.App?.Pid == held.App?.Pid && e.Subject.Key != held.Subject.Key)
                x.Settled = true;                                          // the focus left the field
        }
        string? field = null;
        if (e.Verb == "value_change")
        {
            if (Holds(f)) field = FieldOf(e);
            else Seen(FieldOf(e), null);
        }
        _queue.Enqueue(new Item(f, now, field));
        return Release(now);
    }

    /// <summary>Decides the values held longer than <see cref="Gap"/> (settled) and returns what can be written.</summary>
    public IReadOnlyList<FusedEvent> Tick(DateTimeOffset now) => Release(now);

    /// <summary>A cut (the value window's end, a lock, a pause, the stop): the values not yet decided are not settled.
    /// Returns everything held.</summary>
    public IReadOnlyList<FusedEvent> Cut()
    {
        foreach (var x in _queue) x.Settled ??= false;
        return Release(DateTimeOffset.MinValue);
    }

    private List<FusedEvent> Release(DateTimeOffset now)
    {
        var outp = new List<FusedEvent>();
        foreach (var x in _queue)
            if (x.Settled == null && now - x.Arrived > Gap) x.Settled = true;
        while (_queue.TryPeek(out var head) && head.Settled != null)
        {
            _queue.Dequeue();
            outp.Add(head.Field == null ? head.Event : Decide(head));
        }
        return outp;
    }

    private FusedEvent Decide(Item x)
    {
        var e = x.Event.Event;
        var field = x.Field!;
        var before = e.Before;
        if (before is RawValue.Plain { IsPassword: false } b && _seen.Contains(field)
            && !(_lastSettled.TryGetValue(field, out var last) && last == b.Text))
            before = RawValue.NotReadValue;
        var after = e.After;
        if (x.Settled == true) Seen(field, after switch { RawValue.Plain p => p.Text, RawValue.Empty => "", _ => null });
        else
        {
            Seen(field, null);
            if (IsReadText(after)) after = RawValue.NotReadValue;
        }
        return ReferenceEquals(before, e.Before) && ReferenceEquals(after, e.After) ? x.Event : x.Event with { Event = e with { Before = before, After = after } };
    }

    /// <summary>Notes a value change of a field and, when settled, its value (null: none known now).</summary>
    private void Seen(string field, string? settled)
    {
        if (_seen.Count > 10_000) { _seen.Clear(); _lastSettled.Clear(); }
        _seen.Add(field);
        if (settled != null) _lastSettled[field] = settled;
        else _lastSettled.Remove(field);
    }
}
