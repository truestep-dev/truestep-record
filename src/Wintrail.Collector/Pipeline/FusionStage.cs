using System.Text.Json.Nodes;

namespace Wintrail.Collector.Pipeline;

/// <summary>A fused event: one fact, possibly reported by several sources and/or coalesced from repeats.</summary>
public sealed record FusedEvent(RawEvent Event, IReadOnlyList<string> Sources, int Count);

/// <summary>
/// Fusion and coalescing (single-threaded, deterministic; driven by event time, not wall clock):
/// <list type="bullet">
/// <item>Reports with the same verb about the same subject (same pid + subject key) that start within
/// <see cref="Window"/> of the first one are merged into one event; <c>source</c> lists every contributing source.</item>
/// <item>The richest source supplies the payload (e.g. COM beats UIA beats WinEvent); missing subject fields are filled
/// from the others; the event is partial only if no contributor was complete.</item>
/// <item>Repeats (e.g. a burst of value changes while typing) keep the first <c>before</c> and the last <c>after</c>
/// and count how many raw events were merged.</item>
/// <item>Input events (<see cref="RawEvent.IsCause"/>) are never merged with each other: every click counts.</item>
/// <item>A typing burst in one field (<see cref="IsValueBurst"/>: value changes whose value was read) is merged for as
/// long as its changes keep coming within <see cref="BurstGap"/> of each other (up to <see cref="MaxBurst"/>), so only
/// the value before the burst and the value it ended with are kept: the states in between are prefixes of what was
/// being typed ("MyNumber 1234567890" on the way to a 12-digit number, "sato@e" on the way to an e-mail address),
/// which no masking rule can recognise as what they will become.</item>
/// <item>Value changes are never merged across a <em>cut</em>: an input of the same process that is not typing
/// (a paste, a click, a shortcut, Enter …: its change gets its own event, and its own cause), or an event that ends
/// the value window (<see cref="CutsBursts"/>). A cut reported after the changes that followed it splits the event
/// that already took them (each value change keeps its raw reports until it is written).</item>
/// </list>
/// Output order is by first time of each fused event.
/// </summary>
public sealed class FusionStage(TimeSpan? window = null, TimeSpan? hold = null)
{
    public TimeSpan Window { get; } = window ?? TimeSpan.FromMilliseconds(300);

    /// <summary>How long a fused event is held before it is emitted (at least <see cref="Window"/>). A longer hold lets a
    /// report that arrives late (e.g. a click whose element took UI Automation 200 ms to identify) still be emitted in
    /// event-time order, before the effects it caused. Merging still uses <see cref="Window"/>.</summary>
    public TimeSpan Hold { get; } = hold is { } h && h > (window ?? TimeSpan.FromMilliseconds(300)) ? h : window ?? TimeSpan.FromMilliseconds(300);

    private sealed class Pending(RawEvent first)
    {
        public RawEvent Merged = first;
        public readonly DateTimeOffset FirstTime = first.Time;
        /// <summary>Time of the latest report merged (value bursts: a burst ends <see cref="BurstGap"/> after it).</summary>
        public DateTimeOffset LastTime = first.Time;
        /// <summary>A value change whose value was read is part of it: a typing burst.</summary>
        public bool Burst = IsValueBurst(first);
        /// <summary>A report of a password field is part of it: never a burst, values stay password values.</summary>
        public bool Password = IsPassword(first);
        /// <summary>Time of the report the <c>after</c> value comes from.</summary>
        public DateTimeOffset AfterTime = first.Time;
        /// <summary>The raw reports of a value change, in arrival order (to split it at a cut reported late).</summary>
        public readonly List<RawEvent>? Reports = first.Verb == ValueChange ? [first] : null;
        /// <summary>The value change continues one written at <see cref="MaxBurst"/> while typing went on: its
        /// <c>before</c> was a state in the middle of the burst (written as not read).</summary>
        public bool HideBefore;
        /// <summary>Written at <see cref="MaxBurst"/> while typing went on: its <c>after</c> is a state in the middle of
        /// the burst (written as not read).</summary>
        public bool LimitCut;
        public readonly List<string> Sources = [first.Source, .. first.AlsoFrom];
        /// <summary>Sources that reported (not just contributed to) a merged event: a repeat is a second report from one of them.</summary>
        public readonly HashSet<string> Reporters = [first.Source];
        public int Count = Math.Max(1, first.Count);
        public bool AnyComplete = first.PartialReason == null;
        public int PayloadRank = first.Payload == null ? int.MaxValue : BestRank(first);
    }

    private const string ValueChange = "value_change";

    private readonly List<Pending> _pending = [];

    /// <summary>A typing burst ends when no value change of the field came for this long.</summary>
    public TimeSpan BurstGap { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>A typing burst is written after this long even while typing goes on (everything after it waits for
    /// it). Its <c>after</c> and the next event's <c>before</c> are then written as not read: they are states in the
    /// middle of the typing.</summary>
    public TimeSpan MaxBurst { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether the value window is on at a time (the privacy filter decides by the event's time): value changes
    /// are never merged across the window's start or end, so a value typed outside it is never written under the time
    /// of a change inside it. Null = no value window.</summary>
    public Func<DateTimeOffset, bool>? ValueWindowAt { get; init; }

    /// <summary>Events that end the value window (a lock, sign-out, sleep): a cut for every process. Null = none.</summary>
    public Func<RawEvent, bool>? CutsBursts { get; init; }

    /// <summary>A value change whose value was read (text, or emptied): the reports a typing burst is made of.</summary>
    public static bool IsValueBurst(RawEvent e) =>
        e.Verb == ValueChange && e.After is RawValue.Plain { IsPassword: false } or RawValue.Empty;

    private static bool IsPassword(RawEvent e) =>
        e.After is RawValue.Plain { IsPassword: true } || e.Before is RawValue.Plain { IsPassword: true };

    /// <summary>Typing: a <c>key</c> without <c>keys</c> (characters, Backspace, arrows …). Every other input is a cut.</summary>
    public static bool IsTyping(RawEvent e) => e.Verb == "key" && e.Payload?["keys"] == null;

    /// <summary>Cuts seen recently: the process (null = every process), the time, and whether the input writes a value
    /// itself (a paste or a cut: the change right after it is its effect).</summary>
    private readonly List<(int? pid, DateTimeOffset t, bool writes)> _cuts = [];

    /// <summary>Per field: when a burst was written at <see cref="MaxBurst"/> with typing still going on.</summary>
    private readonly Dictionary<string, DateTimeOffset> _limitCuts = [];

    private bool CutBetween(int? pid, DateTimeOffset after, DateTimeOffset upTo) =>
        _cuts.Exists(c => (c.pid == null || c.pid == pid) && c.t > after && c.t <= upTo);

    /// <summary>The value change starts right after a paste or a cut (it is that input's effect): it is that input's
    /// event, not the start of a typing burst (typing after it is a new event).</summary>
    private bool CausedStart(Pending p) =>
        _cuts.Exists(c => c.writes && c.pid == p.Merged.App?.Pid && c.t <= p.FirstTime && p.FirstTime - c.t <= Window);

    /// <summary>Value changes merge only within one span between cuts and on one side of the value window's edges.</summary>
    private bool SameSpan(Pending p, RawEvent e)
    {
        var lo = e.Time < p.FirstTime ? e.Time : p.FirstTime;
        var hi = e.Time > p.LastTime ? e.Time : p.LastTime;
        return !CutBetween(e.App?.Pid, lo, hi) && (ValueWindowAt == null || ValueWindowAt(p.FirstTime) == ValueWindowAt(e.Time));
    }

    private bool BurstEligible(Pending p) => p.Burst && !p.Password && !CausedStart(p);

    /// <summary>A later value change of the field continues a burst unless it holds a value that must stay masked.</summary>
    private bool ContinuesBurst(Pending p, RawEvent e) =>
        BurstEligible(p) && e.Verb == ValueChange && e.After is not RawValue.Masked && !IsPassword(e)
        && e.Time - p.LastTime <= BurstGap && e.Time - p.FirstTime <= MaxBurst;

    private static string KeyOf(RawEvent e) => $"{e.Verb}|{e.App?.Pid}|{e.Subject.Key}";

    /// <summary>Per process: the subject of the latest focus report. A focus that comes back to an element after the
    /// focus was elsewhere is a new event, not a repeat (A → B → A within the window must stay three focus events).</summary>
    private readonly Dictionary<int, string> _lastFocus = [];

    /// <summary>Adds one raw event; returns the fused events that can no longer change (older than the window).</summary>
    public IReadOnlyList<FusedEvent> Push(RawEvent e)
    {
        var ready = FlushExpired(e.Time);
        if (CutsBursts?.Invoke(e) == true) Cut(null, e.Time, false);
        else if (e.IsCause && !IsTyping(e) && e.App is { } ca) Cut(ca.Pid, e.Time, e.Verb is "paste" or "cut");
        bool focusReturned = false;
        if (e.Verb == "focus" && e.App is { } fa)
        {
            focusReturned = _lastFocus.TryGetValue(fa.Pid, out var last) && last != e.Subject.Key;
            _lastFocus[fa.Pid] = e.Subject.Key;
        }
        if (e.IsCause)
        {
            // one physical click seen by the input hook and by the page (browser probe): one event. The closest in time
            // wins (oldest first on a tie): page clicks arrive in batches, after the hook's next click may be pending.
            var p = _pending.Where(x => SameInputOtherSide(x, e)).OrderBy(x => (e.Time - x.FirstTime).Duration()).ThenBy(x => x.FirstTime).FirstOrDefault();
            if (p != null)
            {
                MergeBrowserInput(p, e);
                return ready;
            }
            _pending.Add(new Pending(e));
        }
        else if (!focusReturned) Place(e);
        else _pending.Add(new Pending(e));
        return ready;
    }

    /// <summary>Merges a report into the pending event it repeats, or starts a new one.</summary>
    private void Place(RawEvent e)
    {
        var key = KeyOf(e);
        bool value = e.Verb == ValueChange;
        var p = _pending.LastOrDefault(x => !x.Merged.IsCause && KeyOf(x.Merged) == key
            && (!value || SameSpan(x, e)) && (e.Time - x.FirstTime <= Window || value && ContinuesBurst(x, e)));
        if (p != null)
        {
            Merge(p, e);
            return;
        }
        var n = new Pending(e);
        if (value)
        {
            // typing went on past MaxBurst: the burst before this one was written then
            var cont = _pending.LastOrDefault(x => KeyOf(x.Merged) == key && x.Reports != null && BurstEligible(x) && SameSpan(x, e)
                && e.Time > x.LastTime && e.Time - x.LastTime <= BurstGap && e.Time - x.FirstTime > MaxBurst);
            if (cont != null)
            {
                cont.LimitCut = true;
                n.HideBefore = true;
            }
            else if (_limitCuts.TryGetValue(key, out var at) && e.Time > at && e.Time - at <= BurstGap && !CutBetween(e.App?.Pid, at, e.Time))
                n.HideBefore = true;
        }
        _pending.Add(n);
    }

    /// <summary>A cut at <paramref name="at"/> for a process (null: every process): value changes that already took
    /// reports from both sides of it, or that took typing after the change the cut caused, are split again.</summary>
    private void Cut(int? pid, DateTimeOffset at, bool writes)
    {
        _cuts.Add((pid, at, writes));
        if (_cuts.Count > 256) _cuts.RemoveRange(0, _cuts.Count - 256);
        var affected = _pending.Where(x => x.Reports is { Count: > 1 } && (pid == null || x.Merged.App?.Pid == pid)
            && x.LastTime >= at && x.FirstTime - at <= Window).ToList();
        foreach (var x in affected) Rebuild(x, x.Reports!);
    }

    /// <summary>Replaces a pending value change by what its reports give now (cuts known since are applied).</summary>
    private void Rebuild(Pending x, IEnumerable<RawEvent> reports)
    {
        _pending.Remove(x);
        var made = new List<Pending>();
        foreach (var r in reports)
        {
            int before = _pending.Count;
            Place(r);
            if (_pending.Count > before) made.Add(_pending[^1]);
        }
        // the parts keep what was known about the start and the end of the event they were split from
        if (made.Count == 0) return;
        if (x.HideBefore) made[0].HideBefore = true;
        if (x.LimitCut) made.MaxBy(p => p.LastTime)!.LimitCut = true;
    }

    /// <summary>True for a hook click in a browser process whose page reports arrive through a connected browser host:
    /// such a click is held up to <see cref="PageWait"/> (instead of <see cref="Hold"/>) for the page's report of the
    /// same click, which can arrive seconds late (the extension batches, a tab's first events wait for its script).
    /// Null = no browser.</summary>
    public Func<RawEvent, bool>? WaitForPage { get; init; }

    /// <summary>True for a hook copy in a browser whose current page has a working AI-chat adapter: held like a click
    /// for the page's copy (which names the answer's turn). Null = as <see cref="WaitForPage"/>.</summary>
    public Func<RawEvent, bool>? WaitForPageCopy { get; init; }

    /// <summary>How long a hook click waits for its page counterpart (see <see cref="WaitForPage"/>).</summary>
    public TimeSpan PageWait { get; init; } = TimeSpan.FromSeconds(3);

    private TimeSpan HoldOf(Pending p) =>
        WaitForPage != null && p.Reporters.Count == 1 && !p.Reporters.Contains(SourceNames.Browser)
        && (MouseClicks.Contains(p.Merged.Verb) && WaitForPage(p.Merged) || p.Merged.Verb == "copy" && (WaitForPageCopy ?? WaitForPage)(p.Merged))
        && PageWait > Hold
            ? PageWait : Hold;

    /// <summary>Emits, in event-time order, the held events whose hold has passed at <paramref name="now"/> — up to the
    /// first one still held: an event is never written before an earlier one (a click waiting for its page report keeps
    /// the events after it waiting too). Call periodically when idle.</summary>
    public IReadOnlyList<FusedEvent> FlushExpired(DateTimeOffset now)
    {
        var done = new List<Pending>();
        foreach (var p in _pending.OrderBy(p => p.FirstTime))
        {
            if (now - p.FirstTime <= HoldOf(p) || BurstOpen(p, now)) break;
            done.Add(p);
        }
        foreach (var p in done)
        {
            _pending.Remove(p);
            // written at MaxBurst while typing may go on: the value it has now is a state in the middle of the typing
            if (p.Reports != null && BurstEligible(p) && now - p.LastTime <= BurstGap)
            {
                p.LimitCut = true;
                _limitCuts[KeyOf(p.Merged)] = p.LastTime;
                if (_limitCuts.Count > 1000) _limitCuts.Clear();
            }
        }
        if (_cuts.Count > 0 && _pending.Count == 0) _cuts.RemoveAll(c => now - c.t > MaxBurst + Hold + BurstGap);
        return done.Select(ToFused).ToList();
    }

    private static bool IsReadValue(RawValue? v) => v is RawValue.Plain or RawValue.Empty;

    /// <summary>A typing burst that a value change coming now could still continue.</summary>
    private bool BurstOpen(Pending p, DateTimeOffset now) =>
        BurstEligible(p) && now - p.LastTime <= BurstGap && now - p.FirstTime <= MaxBurst;

    /// <summary>Emits everything (end of recording).</summary>
    public IReadOnlyList<FusedEvent> FlushAll()
    {
        var all = _pending.OrderBy(p => p.FirstTime).Select(ToFused).ToList();
        _pending.Clear();
        return all;
    }

    /// <summary>Pausing: emits what happened before <paramref name="cutoff"/> and discards what is still held from that
    /// moment on (the recorder notices a pause up to a second late) — also the reports from the cutoff on that a value
    /// change starting before it took. Returns the number discarded in <paramref name="dropped"/>.</summary>
    public IReadOnlyList<FusedEvent> FlushBefore(DateTimeOffset cutoff, out int dropped)
    {
        foreach (var x in _pending.Where(x => x.Reports != null && x.FirstTime < cutoff && x.LastTime >= cutoff).ToList())
            Rebuild(x, x.Reports!.Where(r => r.Time < cutoff).ToList());
        var before = _pending.Where(p => p.FirstTime < cutoff).OrderBy(p => p.FirstTime).Select(ToFused).ToList();
        dropped = _pending.Count - before.Count;
        _pending.Clear();
        return before;
    }

    public int PendingCount => _pending.Count;

    private static FusedEvent ToFused(Pending p)
    {
        var e = p.Merged;
        if (p.AnyComplete && e.PartialReason != null) e = e with { PartialReason = null };
        if (p.AfterTime > e.Time) e = e with { ValueTime = p.AfterTime };
        if (p.HideBefore) e = e with { Before = RawValue.NotReadValue };
        if (p.LimitCut) e = e with { After = RawValue.NotReadValue };
        if (p.Password) e = e with { Before = AsPassword(e.Before), After = AsPassword(e.After) };
        // primary (richest) source first, then the others in arrival order
        var sources = p.Sources.Distinct().OrderBy(SourceNames.RankOf).ToList();
        return new FusedEvent(e, sources, p.Count);
    }

    private static RawValue? AsPassword(RawValue? v) => v is RawValue.Plain pl ? pl with { IsPassword = true } : v;

    private void Merge(Pending p, RawEvent e)
    {
        var m = p.Merged;
        bool sameSource = !p.Reporters.Add(e.Source);
        p.Sources.Add(e.Source);
        p.Sources.AddRange(e.AlsoFrom);
        p.Reports?.Add(e);
        bool latest = e.Time >= p.LastTime;
        var previousLast = p.LastTime;
        if (latest) p.LastTime = e.Time;
        p.Burst |= IsValueBurst(e);
        p.Password |= IsPassword(e);
        // the value after: the latest report's. A late report of an earlier state does not replace it; a latest report
        // without the value (a source that did not read it) gives "not read" — unless it is another source's report of
        // the change whose value was read (same fact, within the window)
        RawValue? after;
        if (!latest) after = m.After ?? e.After;
        else if (e.After == null) after = m.After;
        else if (!IsReadValue(e.After) && IsReadValue(m.After) && p.Reports != null
                 && p.Reports.Exists(r => r.Source != e.Source && IsReadValue(r.After) && (e.Time - r.Time).Duration() <= Window && r.Time >= previousLast - Window))
            after = m.After;
        else after = e.After;
        if (!ReferenceEquals(after, m.After)) p.AfterTime = e.Time;
        if (sameSource) p.Count += Math.Max(1, e.Count); // a repeat from the same source = coalesced; another source = fused (same fact)
        p.AnyComplete |= e.PartialReason == null;

        JsonObject? payload = m.Payload;
        int rank = e.Payload == null ? int.MaxValue : BestRank(e);
        if (e.Payload != null && (payload == null || rank < p.PayloadRank || (sameSource && rank == p.PayloadRank)))
        {
            payload = e.Payload;
            p.PayloadRank = rank;
        }

        var s = m.Subject;
        var o = e.Subject;
        p.Merged = m with
        {
            App = MergeApp(m.App, e.App),
            Subject = s with
            {
                Ref = s.Ref ?? o.Ref,
                TopLevelRef = s.TopLevelRef ?? o.TopLevelRef,
                Name = s.Name ?? o.Name,
                ControlType = s.ControlType ?? o.ControlType,
                AutomationId = s.AutomationId ?? o.AutomationId,
                ClassName = s.ClassName ?? o.ClassName,
                Path = s.Path ?? o.Path,
                Url = s.Url ?? o.Url,
            },
            Before = m.Before ?? e.Before,
            After = after,
            PartialReason = m.PartialReason ?? e.PartialReason,
            Payload = payload,
        };
    }

    /// <summary>An input reported by the browser probe and the same input reported by another source (the hook): same
    /// verb, same process (the browser's main process owns the window under the pointer), within the window (either
    /// side may come first), and neither already fused with its counterpart.</summary>
    private bool SameInputOtherSide(Pending x, RawEvent e)
    {
        var m = x.Merged;
        return m.IsCause && (m.Verb == e.Verb || (MouseClicks.Contains(m.Verb) && MouseClicks.Contains(e.Verb))) && e.App != null && m.App?.Pid == e.App.Pid && x.Reporters.Count == 1
            && x.Reporters.Contains(SourceNames.Browser) != (e.Source == SourceNames.Browser)
            && (e.Time - x.FirstTime).Duration() <= Window;
    }

    /// <summary>click and double_click match each other across the two sides (they may classify a press differently).</summary>
    private static readonly HashSet<string> MouseClicks = ["click", "double_click"];

    /// <summary>The page's description of the element wins (it names the DOM element that was clicked); the other
    /// side's ref is kept as an alias so its effects (UIA invoke) still count as <c>sameElement</c>; the hook's time is
    /// kept (taken in the hook, before the application saw the click).</summary>
    private static void MergeBrowserInput(Pending p, RawEvent e)
    {
        var (page, other) = e.Source == SourceNames.Browser ? (e, p.Merged) : (p.Merged, e);
        p.Reporters.Add(e.Source);
        p.Sources.Add(e.Source);
        p.Sources.AddRange(e.AlsoFrom);
        p.AnyComplete |= e.PartialReason == null;
        IEnumerable<string> aliases = [.. page.Subject.AncestorRefs, .. other.Subject.Ref is { } r ? [r] : Array.Empty<string>(), .. other.Subject.AncestorRefs];
        p.Merged = page with
        {
            Verb = other.Verb, // the hook classifies with the system's double-click time and rectangle
            Time = other.Time,
            App = page.App is { } a ? a with { Title = a.Title ?? other.App?.Title } : other.App,
            Subject = page.Subject with
            {
                AncestorRefs = aliases.Where(x => x != page.Subject.Ref).Distinct().ToList(),
                FusedWith = other.Subject.Kind == "Element" ? other.Subject : null,
            },
            Payload = MergePayload(page.Payload, other.Payload),
            PartialReason = page.PartialReason ?? other.PartialReason,
        };
        if (p.Merged.Payload != null) p.PayloadRank = SourceNames.RankOf(SourceNames.Browser);
    }

    /// <summary>Both sides' payload fields: the page's win, the other side adds what the page does not know (a
    /// <c>copy</c> from an AI answer carries the page's <c>aiTurn</c> and the hook's clipboard fields).</summary>
    internal static JsonObject? MergePayload(JsonObject? page, JsonObject? other)
    {
        if (page == null || other == null) return page ?? other;
        var merged = (JsonObject)page.DeepClone();
        foreach (var (k, v) in other)
            if (!merged.ContainsKey(k)) merged[k] = v?.DeepClone();
        return merged;
    }

    private static int BestRank(RawEvent e) => e.AlsoFrom.Count == 0 ? SourceNames.RankOf(e.Source) : e.AlsoFrom.Append(e.Source).Min(SourceNames.RankOf);

    private static RawApp? MergeApp(RawApp? a, RawApp? b) =>
        a == null ? b : b == null ? a : a with { Title = b.Title ?? a.Title, Tech = a.Tech ?? b.Tech };
}
