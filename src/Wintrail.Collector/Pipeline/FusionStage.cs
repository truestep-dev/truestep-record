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
        public readonly List<string> Sources = [first.Source, .. first.AlsoFrom];
        /// <summary>Sources that reported (not just contributed to) a merged event: a repeat is a second report from one of them.</summary>
        public readonly HashSet<string> Reporters = [first.Source];
        public int Count = Math.Max(1, first.Count);
        public bool AnyComplete = first.PartialReason == null;
        public int PayloadRank = first.Payload == null ? int.MaxValue : BestRank(first);
    }

    private readonly List<Pending> _pending = [];

    private static string KeyOf(RawEvent e) => $"{e.Verb}|{e.App?.Pid}|{e.Subject.Key}";

    /// <summary>Per process: the subject of the latest focus report. A focus that comes back to an element after the
    /// focus was elsewhere is a new event, not a repeat (A → B → A within the window must stay three focus events).</summary>
    private readonly Dictionary<int, string> _lastFocus = [];

    /// <summary>Adds one raw event; returns the fused events that can no longer change (older than the window).</summary>
    public IReadOnlyList<FusedEvent> Push(RawEvent e)
    {
        var ready = FlushExpired(e.Time);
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
        }
        else if (!focusReturned)
        {
            var key = KeyOf(e);
            var p = _pending.LastOrDefault(x => !x.Merged.IsCause && KeyOf(x.Merged) == key && e.Time - x.FirstTime <= Window);
            if (p != null)
            {
                Merge(p, e);
                return ready;
            }
        }
        _pending.Add(new Pending(e));
        return ready;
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

    /// <summary>True for a desktop event in a browser window whose title the browser probe has not reported yet (see
    /// <c>AiTabTitles.AwaitsTitle</c>): re-checked at every flush; such an event (and the ones after it) is held while
    /// it is true, at most <see cref="TitleWait"/>. Null = no wait.</summary>
    public Func<RawEvent, bool>? WaitForTitle { get; init; }

    /// <summary>True for a desktop event in a browser window whose title the browser probe has not reported (while it is
    /// connected), checked when the event is released and no longer waits (the wait ran out, or the window does not
    /// wait during its cooldown): such an event is written with the browser's name as its title (<see cref="Untitled"/>),
    /// never the raw one, which may be an AI chat's. Null = titles as read.</summary>
    public Func<RawEvent, bool>? UnreportedTitle { get; init; }

    private bool Unreported(Pending p) =>
        UnreportedTitle != null && !p.Reporters.Contains(SourceNames.Browser) && p.Merged.Source != SourceNames.Browser && UnreportedTitle(p.Merged);

    /// <summary>The longest a desktop event waits for its browser window's title (see <see cref="WaitForTitle"/>).</summary>
    public TimeSpan TitleWait { get; init; } = TimeSpan.FromSeconds(6);

    private bool AwaitsTitle(Pending p) =>
        WaitForTitle != null && !p.Reporters.Contains(SourceNames.Browser) && p.Merged.Source != SourceNames.Browser && WaitForTitle(p.Merged);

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
            var age = now - p.FirstTime;
            if (age <= Hold || age <= HoldOf(p)) break;
            if (age <= TitleWait && AwaitsTitle(p)) break;
            done.Add(p);
        }
        foreach (var p in done) _pending.Remove(p);
        return done.Select(Released).ToList();
    }

    /// <summary>Emits everything (end of recording).</summary>
    public IReadOnlyList<FusedEvent> FlushAll()
    {
        var all = _pending.OrderBy(p => p.FirstTime).Select(Forced).ToList();
        _pending.Clear();
        return all;
    }

    /// <summary>A forced flush (the value window starts or ends, a pause, a resume, the stop): an event still waiting
    /// for its browser window's title (<see cref="WaitForTitle"/>) is written with a neutral title — never the raw one,
    /// which may be an AI chat's conversation title the extension has not reported yet.</summary>
    private FusedEvent Forced(Pending p)
    {
        var f = ToFused(p);
        return AwaitsTitle(p) || Unreported(p) ? f with { Event = Untitled(f.Event) } : f;
    }

    /// <summary>A release after the hold (and any wait): a title still not reported is written as the browser's name.</summary>
    private FusedEvent Released(Pending p)
    {
        var f = ToFused(p);
        return Unreported(p) ? f with { Event = Untitled(f.Event) } : f;
    }

    /// <summary>A browser's name for its windows ("Microsoft Edge"), the executable's name otherwise.</summary>
    public static string BrowserName(string exe) => Path.GetFileName(exe.Replace('\\', '/')).ToLowerInvariant() switch
    {
        "msedge.exe" => "Microsoft Edge",
        "chrome.exe" => "Google Chrome",
        "firefox.exe" => "Mozilla Firefox",
        "brave.exe" => "Brave",
        "opera.exe" => "Opera",
        "vivaldi.exe" => "Vivaldi",
        var other => Path.GetFileNameWithoutExtension(other),
    };

    /// <summary>An event of a browser window without its window title: the application's title, a window's name and a
    /// title change's new title become the browser's name, and the name of the path's first step (the browser's root
    /// pane, named after the page) is dropped.</summary>
    public static RawEvent Untitled(RawEvent e)
    {
        if (e.App is not { } app) return e;
        var neutral = BrowserName(app.Exe);
        var s = e.Subject;
        if (s.Kind is "Window" or "Dialog" && s.Name != null) s = s with { Name = neutral };
        if (s.Path != null && s.Kind == "Element")
        {
            if (Wintrail.Schema.ElementPath.tryParse(s.Path) is { } parsed && parsed.Value is { IsEmpty: false } steps)
            {
                var first = steps.Head;
                var list = Microsoft.FSharp.Collections.ListModule.OfSeq(
                    new[] { new Wintrail.Schema.PathStep(first.controlType, first.automationId, null, first.className, first.index) }.Concat(steps.Tail));
                s = s with { Path = Wintrail.Schema.ElementPath.render(list) };
            }
            else s = s with { Path = null };
        }
        return e with
        {
            App = app with { Title = app.Title == null ? null : neutral },
            Subject = s,
            After = e.Verb == "title_change" && e.After is RawValue.Label ? new RawValue.Label(neutral) : e.After,
            Before = e.Verb == "title_change" && e.Before is RawValue.Label ? new RawValue.Label(neutral) : e.Before,
        };
    }

    /// <summary>Pausing: emits what happened before <paramref name="cutoff"/> and discards what is still held from that
    /// moment on (the recorder notices a pause up to a second late). Returns the number discarded in <paramref name="dropped"/>.</summary>
    public IReadOnlyList<FusedEvent> FlushBefore(DateTimeOffset cutoff, out int dropped)
    {
        var before = _pending.Where(p => p.FirstTime < cutoff).OrderBy(p => p.FirstTime).Select(Forced).ToList();
        dropped = _pending.Count - before.Count;
        _pending.Clear();
        return before;
    }

    public int PendingCount => _pending.Count;

    /// <summary>The time of the oldest event still held (null: none): everything older has been released.</summary>
    public DateTimeOffset? OldestPending => _pending.Count == 0 ? null : _pending.Min(p => p.FirstTime);

    private static FusedEvent ToFused(Pending p)
    {
        var e = p.Merged;
        if (p.AnyComplete && e.PartialReason != null) e = e with { PartialReason = null };
        // primary (richest) source first, then the others in arrival order
        var sources = p.Sources.Distinct().OrderBy(SourceNames.RankOf).ToList();
        return new FusedEvent(e, sources, p.Count);
    }

    private static void Merge(Pending p, RawEvent e)
    {
        var m = p.Merged;
        bool sameSource = !p.Reporters.Add(e.Source);
        p.Sources.Add(e.Source);
        p.Sources.AddRange(e.AlsoFrom);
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
            After = e.After ?? m.After,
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
