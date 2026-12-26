namespace Truestep.Record.Collector.Pipeline;

/// <summary>
/// Decides whether a value typed in the value window may be written as text (docs/privacy.md, "Only settled values").
/// While a field is typed in, its value passes through prefixes of the final value ("MyNumber 1234567890" on the way to
/// a 12-digit number, "sato@e" on the way to an address) that no masking rule can recognise. This stage changes no
/// event — the events, their order, causes and lineage are the fusion stage's — it only replaces values that are not
/// settled with <c>NotRead</c>:
/// <list type="bullet">
/// <item>An event whose value would be written as text (<see cref="Holds"/>: a <c>value_change</c>, <c>name_change</c>
/// or <c>text_change</c> with a value read as text, inside the value window) is held until it is decided:
/// <b>settled</b> only when the pipeline's watermark (<see cref="Advance"/>: no event older than it can still come —
/// the clock minus the reorder hold and every source's lag, what fusion still holds, what a source has stamped but not
/// written yet) has passed its time by more than <see cref="Gap"/> with no further change of the same field (process +
/// element + verb) in between; <b>not settled</b> when a change of the field at the same time or within the gap after
/// it comes, or a cut (<see cref="Cut"/>: the window's end, a lock, a pause, the stop, a step of the clock) comes
/// first. A change later than the gap decides nothing: only the watermark settles.</item>
/// <item>The events (fusion's or the recorder's own) never move the stage's time; only the watermark does.</item>
/// <item>A change of the field that comes out of order (not later than one already seen) is never settled.</item>
/// <item>The value after is text only when settled; the value before only when it is the field's last settled value
/// (or the field had no change at all before: its value from before the recording saw it).</item>
/// <item>Everything else passes unchanged and at once — unless a held value is before it: events are released in the
/// order they came, so a held value holds the events after it too.</item>
/// </list>
/// Single-threaded (the pipeline's consumer).
/// </summary>
public sealed class ValueSettle(Func<FusedEvent, bool> keepsText, TimeSpan? gap = null, Func<RawEvent, string>? fieldOf = null,
    Func<TimeSpan>? elapsed = null)
{
    /// <summary>A monotonic time (e.g. a Stopwatch's elapsed time), when <see cref="Advance"/> is not given one: a wall
    /// clock that moves differently from it by more than <see cref="StepTolerance"/> has stepped, and settles nothing (a
    /// cut). Null and not given = only a backward step by more than <see cref="Gap"/> is noticed.</summary>
    private readonly Func<TimeSpan>? _elapsed = elapsed;
    private TimeSpan? _lastElapsed;

    /// <summary>How far the wall clock may move differently from the monotonic time between two ticks before it counts as
    /// a step.</summary>
    public static readonly TimeSpan StepTolerance = TimeSpan.FromMilliseconds(200);

    /// <summary>Raised by a step of the clock backwards: what is known about the fields' latest times is from the old
    /// clock.</summary>
    private int _epoch;

    /// <summary>A value is settled when the event time passes it by more than this with no change of its field. Fusion
    /// dates a coalesced event at its first report (later ones within 300 ms join it), so the gap after the last
    /// keystroke the event stands for can be as short as about 1.2 s.</summary>
    public TimeSpan Gap { get; } = gap ?? TimeSpan.FromMilliseconds(1500);

    /// <summary>Whether the privacy filter would write a value of this event as text (the value window).</summary>
    public Func<FusedEvent, bool> KeepsText { get; } = keepsText;

    /// <summary>The verbs whose value is a field's content.</summary>
    public static readonly IReadOnlySet<string> ValueVerbs = new HashSet<string> { "value_change", "name_change", "text_change" };

    private readonly Func<RawEvent, string> _fieldOf = fieldOf ?? (e => e.Subject.Key);

    private sealed class Item(FusedEvent f, string? field)
    {
        public readonly FusedEvent Event = f;
        /// <summary>The field of a held value; null = passes as it is.</summary>
        public readonly string? Field = field;
        public bool? Settled = field == null ? true : null;
    }

    /// <summary>Per field: its last settled value (null: none known) and the latest time of a change seen.</summary>
    private sealed record FieldState(string? Settled, DateTimeOffset Latest, int Epoch);

    private readonly Queue<Item> _queue = new();
    private readonly LruCache<string, FieldState> _fields = new(10_000);
    private DateTimeOffset _clock = DateTimeOffset.MinValue;

    public int Held => _queue.Count;

    /// <summary>The watermark the stage has been given (<see cref="Advance"/>).</summary>
    public DateTimeOffset Clock => _clock;

    private string FieldOf(RawEvent e) => $"{e.App?.Pid}|{e.Verb}|{_fieldOf(e)}";

    private static bool IsReadText(RawValue? v) => v is RawValue.Plain { IsPassword: false } or RawValue.Empty;

    /// <summary>A value that would be written as text: held until it is decided.</summary>
    public bool Holds(FusedEvent f) =>
        ValueVerbs.Contains(f.Event.Verb) && (f.Event.After is RawValue.Plain { IsPassword: false } || f.Event.Before is RawValue.Plain { IsPassword: false })
        && KeepsText(f);

    /// <summary>Adds an event; returns the events that can be written now, in the order they came.</summary>
    public IReadOnlyList<FusedEvent> Push(FusedEvent f)
    {
        var e = f.Event;
        string? field = null;
        bool outOfOrder = false;
        if (ValueVerbs.Contains(e.Verb) && e.App != null)
        {
            var key = FieldOf(e);
            var state = _fields.GetValueOrDefault(key);
            outOfOrder = state != null && state.Epoch == _epoch && e.Time <= state.Latest
                || _queue.Any(x => x.Field == key && x.Event.Event.Time >= e.Time);
            foreach (var x in _queue)
                if (x.Settled == null && x.Field == key && e.Time - x.Event.Event.Time <= Gap)
                    x.Settled = false;   // the field changed again within the gap (or a change from before it came late)
            if (Holds(f)) field = key;
            else Note(key, null, e.Time);                                // a value not kept as text: nothing settled
        }
        var item = new Item(f, field);
        // a late report of an earlier state; or older than the watermark (it said nothing older could still come: a
        // step of the clock, or a source later than it knew)
        if (field != null && (outOfOrder || _clock != DateTimeOffset.MinValue && e.Time <= _clock)) item.Settled = false;
        _queue.Enqueue(item);
        return Release();
    }

    /// <summary>The pipeline's watermark: no event older than <paramref name="watermark"/> can still come.
    /// <paramref name="wall"/> (default: the watermark) and <paramref name="real"/> (default: the monotonic time given
    /// to the constructor) are read together at the tick: a wall clock that moved differently from the monotonic time by
    /// more than <see cref="StepTolerance"/> — either way — has stepped, and that is a cut: time that did not pass
    /// settles nothing (without a monotonic time: a step back by more than <see cref="Gap"/>). A watermark that moves
    /// back (a source turned out to be late) is not a step: the stage follows it (less is known to be over).</summary>
    public IReadOnlyList<FusedEvent> Advance(DateTimeOffset watermark, DateTimeOffset? wall = null, TimeSpan? real = null)
    {
        real ??= _elapsed?.Invoke();
        var w = wall ?? watermark;
        if (_lastWall != DateTimeOffset.MinValue)
        {
            var moved = w - _lastWall;
            bool stepped = real is { } now && _lastElapsed is { } then
                ? (moved - (now - then)).Duration() > StepTolerance
                : moved < -Gap;
            if (stepped)
            {
                var cut = Cut();
                if (moved < TimeSpan.Zero) _epoch++;   // the fields' latest times are from the old clock
                _clock = watermark;
                _lastWall = w;
                _lastElapsed = real;
                return cut;
            }
        }
        _lastWall = w;
        _lastElapsed = real;
        _clock = watermark; // back too: a source turned out to be late, so less is known to be over
        return Release();
    }

    private DateTimeOffset _lastWall = DateTimeOffset.MinValue;

    /// <summary>A cut (the value window's end, a lock, a pause, the stop): the values not yet decided are not settled.
    /// Returns everything held.</summary>
    public IReadOnlyList<FusedEvent> Cut()
    {
        foreach (var x in _queue) x.Settled ??= false;
        return Release();
    }

    private List<FusedEvent> Release()
    {
        var outp = new List<FusedEvent>();
        foreach (var x in _queue)
            if (x.Settled == null && _clock - x.Event.Event.Time > Gap) x.Settled = true;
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
        var state = _fields.GetValueOrDefault(field);
        var before = e.Before;
        // the field's last settled value, when known: a field never seen has its value from before (unless states were
        // evicted: then a missing one is unknown)
        if (before is RawValue.Plain { IsPassword: false } b && (state != null ? state.Settled != b.Text : _fields.Evicted > 0))
            before = RawValue.NotReadValue;
        var after = e.After;
        if (x.Settled == true) Note(field, after switch { RawValue.Plain p => p.Text, RawValue.Empty => "", _ => null }, e.Time);
        else
        {
            Note(field, null, e.Time);
            if (IsReadText(after)) after = RawValue.NotReadValue;
        }
        return ReferenceEquals(before, e.Before) && ReferenceEquals(after, e.After) ? x.Event : x.Event with { Event = e with { Before = before, After = after } };
    }

    /// <summary>Notes a change of a field: its settled value (null: none known now) and its time.</summary>
    private void Note(string field, string? settled, DateTimeOffset t)
    {
        var old = _fields.GetValueOrDefault(field);
        _fields.Set(field, new FieldState(settled, old != null && old.Epoch == _epoch && old.Latest > t ? old.Latest : t, _epoch), out _);
    }
}
