using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Truestep.Record.Collector.Pipeline;

public sealed class PipelineOptions
{
    public required string RecordingId { get; init; }
    public required PrivacyOptions Privacy { get; init; }
    public TimeSpan FusionWindow { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>How long fused events are held before they are written, so late reports (a click whose element UI
    /// Automation took a moment to identify, a coalesced burst of typing) are still written before their effects.</summary>
    internal static readonly TimeSpan DefaultReorderHold = TimeSpan.FromMilliseconds(1500);
    public TimeSpan ReorderHold { get; init; } = DefaultReorderHold;
    /// <summary>A value typed in the value window is text only when no change of its field follows within this time
    /// (<see cref="ValueSettle"/>).</summary>
    public TimeSpan ValueSettleGap { get; init; } = TimeSpan.FromMilliseconds(1500);
    /// <summary>A monotonic time (the recorder: a Stopwatch): a wall clock that jumps ahead of it settles no value
    /// (<see cref="ValueSettle"/>). Null = not checked (tests drive <see cref="Clock"/> themselves).</summary>
    public Func<TimeSpan>? Monotonic { get; init; }
    /// <summary>How long the pipeline waits for new events before an idle tick (flushes, polls, the watermark).</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>A source whose oldest stamped-but-unwritten event is older than this is stalled: it no longer holds the
    /// watermark back (it is reported degraded), and held values are cut. Also when the watermark itself falls this far
    /// behind the clock.</summary>
    public TimeSpan StallLimit { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Hook clicks for which a browser host may still report the page side (see <see cref="FusionStage.WaitForPage"/>).</summary>
    public Func<RawEvent, bool>? WaitForPage { get; init; }
    /// <summary>Hook copies for which the page may still report its copy (an AI chat page; <see cref="FusionStage.WaitForPageCopy"/>).</summary>
    public Func<RawEvent, bool>? WaitForPageCopy { get; init; }
    /// <summary>Desktop events whose browser window title the browser probe has not reported yet (see <see cref="FusionStage.WaitForTitle"/>).</summary>
    public Func<RawEvent, bool>? WaitForTitle { get; init; }
    /// <summary>Element descriptors for the element table (null = no element table).</summary>
    public IElementCatalog? Elements { get; init; }
    /// <summary>Saves element-table entries that changed since the last save (every health interval, early when
    /// <see cref="ElementSaveBatch"/> are pending, and at stop); the receiver merges them into what it saved before
    /// (see <see cref="ElementTableWriter"/>). null = not saved.</summary>
    public Action<Truestep.Record.Schema.ElementTable>? SaveElements { get; init; }
    /// <summary>At most this many element entries are saved per tick, so a save never stalls the consumer.</summary>
    public int ElementSaveBatch { get; init; } = 2_000;
    /// <summary>Raw events buffered between the sources and the fusion stage; beyond this, events are dropped and counted.</summary>
    public int ChannelCapacity { get; init; } = 10_000;
    public TimeSpan HealthInterval { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>Polled about once a second; true = pause (events are discarded, not buffered).</summary>
    public Func<bool> IsPaused { get; init; } = static () => false;
    /// <summary>When the current pause began (null = unknown). Events still held from that moment on are discarded when
    /// the pause is noticed.</summary>
    public Func<DateTimeOffset?> PausedSince { get; init; } = static () => null;
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;
    public Action<string> Log { get; init; } = static _ => { };
    /// <summary>The user's time-boxed value permission, polled with the pause flag. The pipeline writes
    /// <c>values_on</c> / <c>values_off</c> at the edges of its windows (with the window's own start and end times).
    /// A <see cref="ValuePermission"/> is also followed in <c>values.json</c> (<see cref="ValuePermission.Sync"/>) and
    /// ended on pause, session lock / sign-out / sleep / disconnect and at stop. Null = no permission.</summary>
    public IValuePermission? Values { get; init; }
    /// <summary>Where the recording is made (<c>env</c> of <c>recording_state</c> Started: OS version, DPI, screens, UI
    /// language; schema <c>RecordingEnv</c>). Null or a null result = not written.</summary>
    public Func<JsonObject?>? Environment { get; init; }
    /// <summary>Version facts of an application's executable for its <c>app_seen</c> (pid, exe as the source reported
    /// it). Null = <c>app_seen</c> carries the executable name and technology only.</summary>
    public Func<int, string, AppVersionInfo?>? AppVersion { get; init; }
}

/// <summary>
/// sources --(Channel&lt;RawEvent&gt;)--> fusion --> privacy filter --> encoder (seq, causedBy) --> sink (store or JSONL).
/// Sources run concurrently and only enqueue; everything after the channel — including every write to the sink — runs
/// on one consumer task.
/// </summary>
public sealed class RecordingPipeline(IReadOnlyList<ISource> sources, PipelineOptions options, IEventSink writer)
{
    private long _channelDropped;
    private readonly ConcurrentQueue<string> _marks = new();
    public long ChannelDropped => Interlocked.Read(ref _channelDropped);

    /// <summary>Places a <c>mark</c> (a bookmark the user placed, e.g. "invoice 1 done") in the recording. Thread-safe;
    /// written on the next tick. Like every event, a mark is discarded while the recording is paused.</summary>
    public void Mark(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        _marks.Enqueue(label);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var channel = Channel.CreateBounded<RawEvent>(
            new BoundedChannelOptions(options.ChannelCapacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true },
            _ => Interlocked.Increment(ref _channelDropped));
        var fusion = new FusionStage(options.FusionWindow, options.ReorderHold) { WaitForPage = options.WaitForPage, WaitForPageCopy = options.WaitForPageCopy, WaitForTitle = options.WaitForTitle };
        var privacy = new PrivacyFilter(options.Privacy);
        var linker = new LineageLinker();
        // a browser profile learned from a fused click: AI tab titles read " - <profile> - Microsoft Edge" as a profile
        var identity = new ElementAliases(options.Elements)
        {
            ProfileLearned = (app, profile) => options.Privacy.AiTabTitles?.NoteProfile(app.Exe, profile, app.Pid),
            TitleForTabs = options.Privacy.AiTabTitles is { } aiTitles ? (app, title) => aiTitles.Scrub(aiTitles.StoreKey(app.Exe, app.Pid), title) : null,
        };
        // a field is its element's canonical ref (a web element seen by UI Automation and by the probe is one field)
        var settle = new ValueSettle(privacy.KeepsValueText, options.ValueSettleGap, elapsed: options.Monotonic);
        var lag = new LagTracker();
        var enabled = new EnabledTracker(identity.AliasesOf);
        var apps = new AppSeenTracker(options.AppVersion);
        var encoder = new EventEncoder(options.RecordingId);
        var elements = options.Elements is { } catalog && options.SaveElements != null
            ? new ElementTableWriter(options.RecordingId, catalog, privacy, identity) : null;
        ValueWindow? values = null; // the window values_on was written for
        string? endValues = null;   // set by Emit when a session event ends the permission; handled on the tick
        var owned = options.Values as ValuePermission; // one the pipeline can end and sync with values.json

        void Emit(FusedEvent f)
        {
            f = linker.Apply(enabled.Apply(f));
            foreach (var r in identity.TakeChanged()) elements?.Touch(r); // aliases changed: save the entry again
            if (f.Event.Verb == Sources.Browser.BrowserEventMap.TabLeave) return; // internal: the window ↔ tab mapping only
            if (privacy.Apply(f) is not { } ok) return;
            if (apps.FirstOf(ok) is { } seen) writer.Write(encoder.Encode(seen), false);
            var o = encoder.Encode(ok);
            writer.Write(o, privacy.LastHadWindowData);
            if (EndsValuePermission(ok.Event.Verb))
            {
                // always, even when no window is known yet: a window granted before the lock but not yet seen by the
                // poll must not start after it. Values observed after the lock are no longer allowed.
                owned?.End(ok.Event.Time);
                if (values != null) endValues ??= "session";
            }
            elements?.Observe(o);
        }
        void WriteElements(int max)
        {
            if (elements == null || elements.Pending == 0) return;
            var changes = elements.TakeChanges(max);
            if (changes.elements.IsEmpty) return;
            try { options.SaveElements!(changes); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { options.Log($"element table: {ex.Message}"); }
        }
        // fused events go through the value settle stage (it holds a value typed in the value window until it is known
        // to be settled, and the events after it with it); the recorder's own events too, so the order stays. Only the
        // watermark moves its time.
        void EmitAll(IEnumerable<FusedEvent> fs)
        {
            foreach (var f in fs)
            {
                // a lock settles nothing: what was settled before it (fusion releases in time order: nothing older than
                // the lock is still in fusion) is decided first, the rest is cut
                if (EndsValuePermission(f.Event.Verb)) Cut(f.Event.Time);
                var withPath = WithKnownPath(f, options.Elements);
                if (withPath.TitleNeutralized) withPath = withPath with { Event = FusionStage.Untitled(withPath.Event) };
                foreach (var s in settle.Push(identity.Apply(withPath))) Emit(s);
            }
        }
        // a cut: first the values the watermark settles now (at most <paramref name="upTo"/>), then the rest not settled
        void Cut(DateTimeOffset? upTo = null)
        {
            var wall = options.Clock();
            var mark = Watermark(upTo is { } u ? u + options.ReorderHold : wall, upTo == null ? fusion.OldestPending : null, lag.Max(wall), sources.Select(x => x.Health.OldestPending?.Invoke()));
            if (upTo is { } limit && mark > limit) mark = limit;
            foreach (var s in settle.Advance(mark, wall)) Emit(s);
            foreach (var s in settle.Cut()) Emit(s);
        }
        IReadOnlyList<FusedEvent> Push(RawEvent raw)
        {
            identity.Learn(raw); // the page's elements are known before the UI Automation events of the same moment are written
            if (raw.App is { } ra && options.Privacy.AllowsApp(Path.GetFileName(ra.Exe.Replace('\\', '/'))))
                apps.Prefetch(raw); // version facts are looked up off this thread (recorded applications only)
            return fusion.Push(raw);
        }
        void Recorder(string verb, JsonObject payload, string kind = "Recording", string? name = null, DateTimeOffset? at = null, string? subjectRef = null) =>
            EmitAll([new(new RawEvent(SourceNames.Recorder, at ?? options.Clock(), verb, new RawSubject(kind) { Name = name, Ref = subjectRef }) { Payload = payload }, [SourceNames.Recorder], 1)]);
        void HealthOf(ISource s) =>
            Recorder("source_health", new JsonObject
            {
                ["kind"] = "SourceHealth", ["source"] = s.Name, ["state"] = s.Health.State.ToString(),
                ["dropped"] = ChannelDropped, ["errors"] = s.Health.Errors,
                ["detail"] = s.Health.Detail,
            }.WithoutNulls(), "Source", s.Name);
        void Health() { foreach (var s in sources) HealthOf(s); }
        // every raw event taken off the channel: its lag is noted (the watermark waits for a late source)
        void Drain(Func<RawEvent, bool> keep)
        {
            DateTimeOffset? at = null;
            while (channel.Reader.TryRead(out var raw))
            {
                lag.Observe(raw.Time, at ??= options.Clock());
                if (keep(raw)) EmitAll(Push(raw));
            }
        }
        var stalled = new HashSet<ISource>();

        // Which values are text is decided by event time (IValuePermission.IsActive(t) in the privacy filter); the
        // values_on / values_off events carry the window's own start and end, so readers can do the same.
        ValueWindow? Current(DateTimeOffset now) =>
            owned != null ? owned.Current(now)
            : options.Values is { } p && p.IsActive(now) && p.ExpiresAt is { } until ? new ValueWindow(now, until) : null;
        void ValuesOff(string reason, DateTimeOffset at, bool drain = true)
        {
            if (values is not { } w) return;
            // what was observed inside the window (also what is still in the channel) is written before its end
            if (drain) Drain(_ => true);
            EmitAll(fusion.FlushAll());
            var end = new[] { at, w.Until, options.Values?.ExpiresAt ?? at }.Min();
            // like a lock: what the watermark settles up to the window's end (everything observed is drained and
            // flushed above), then the rest is cut — a value typed within the last 1.5 s (plus how late the sources
            // were) before the end is not known to be settled: not read
            Cut(upTo: end < w.StartedAt ? w.StartedAt : end);
            // `since` = the window's start, so the window is known even if its values_on is pruned first
            Recorder("values_off", new JsonObject
            {
                ["kind"] = "Recording", ["state"] = "Stopped", ["reason"] = reason,
                ["since"] = w.StartedAt.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", System.Globalization.CultureInfo.InvariantCulture),
            }, at: end < w.StartedAt ? w.StartedAt : end, subjectRef: w.Ref);
            values = null;
        }
        void ValuesOn(ValueWindow w, DateTimeOffset now)
        {
            EmitAll(fusion.FlushAll()); // what was observed before the window is written before it
            values = w;
            int minutes = (int)Math.Round((w.Until - w.StartedAt).TotalMinutes);
            Recorder("values_on", new JsonObject
            {
                ["kind"] = "Recording", ["state"] = "Started",
                ["reason"] = $"{minutes} min, until {w.Until.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}",
            }, at: w.StartedAt <= now ? w.StartedAt : now, subjectRef: w.Ref);
        }

        var started = new JsonObject { ["kind"] = "Recording", ["state"] = "Started" };
        try
        {
            if (options.Environment?.Invoke() is { } env) started["env"] = env;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { options.Log($"environment: {ex.Message}"); }
        Recorder("recording_state", started);
        using var stopSources = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = sources.Select(s => Task.Run(() => RunSource(s, channel.Writer, stopSources.Token), CancellationToken.None)).ToList();
        var allDone = Task.WhenAll(running);
        Health();

        bool paused = false;
        var lastHealth = options.Clock();
        var lastPausePoll = DateTimeOffset.MinValue;
        var lastValuesPoll = DateTimeOffset.MinValue;
        try
        {
            while (true)
            {
                bool more;
                using (var tick = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    tick.CancelAfter(options.Tick);
                    try { more = await channel.Reader.WaitToReadAsync(tick.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { more = true; } // idle tick, or stop (checked below)
                }
                if (ct.IsCancellationRequested) break;
                _ = more;

                // read together at the tick's start: the clock, the monotonic time, and what each source has stamped but
                // not written yet — before the channel is drained, so an event written meanwhile is either drained now
                // or still counted as pending
                var now = options.Clock();
                var real = options.Monotonic?.Invoke();
                var pending = sources.Select(x => (source: x, oldest: x.Health.OldestPending?.Invoke())).ToList();
                var lagBefore = lag.Max(now);
                if (now - lastPausePoll >= TimeSpan.FromSeconds(1))
                {
                    lastPausePoll = now;
                    bool p = options.IsPaused();
                    if (p != paused)
                    {
                        if (p)
                        {
                            // the flag is polled once a second: what happened after the pause began is still held by
                            // the fusion stage (1.5 s) and is discarded, not written
                            var since = PauseCutoff(options.PausedSince(), now);
                            EmitAll(fusion.FlushBefore(since, out _));
                            Drain(late => late.Time < since);
                            EmitAll(fusion.FlushBefore(since, out _));
                            Cut(upTo: since); // what was typed after the pause began is discarded: it settles nothing
                        }
                        else EmitAll(fusion.FlushAll());
                        if (p)
                        {
                            owned?.End(now);
                            ValuesOff("paused", now, drain: false); // drained above, up to the pause
                        }
                        paused = p;
                        Recorder("recording_state", new JsonObject { ["kind"] = "Recording", ["state"] = p ? "Paused" : "Resumed", ["reason"] = "user" });
                    }
                }
                // a session event written at the end of the last tick ended the window: its reason first (the poll
                // below would see the window gone and call it "stopped")
                if (endValues != null) { ValuesOff(endValues, now); endValues = null; }
                if (options.Values != null && now - lastValuesPoll >= TimeSpan.FromSeconds(1))
                {
                    lastValuesPoll = now;
                    if (!paused) owned?.Sync(now); // started or stopped by another process (`truestep-record values`)
                    var cur = paused ? null : Current(now);
                    if (values is { } w && cur != w)
                        ValuesOff(cur != null ? "restarted" : now >= w.Until ? "expired" : "stopped",
                            cur != null && cur.StartedAt < now ? cur.StartedAt : now); // a renewal ends the old window where the new one starts
                    if (cur != null && values == null) ValuesOn(cur, now);
                }
                while (channel.Reader.TryRead(out var raw))
                {
                    if (paused) continue;
                    lag.Observe(raw.Time, now);
                    EmitAll(Push(raw));
                }
                // a source stalled for longer than the limit no longer holds the watermark back: reported once, and the
                // values held while it did are not settled
                foreach (var (source, oldest) in pending)
                {
                    bool stuck = oldest is { } o && now - o > options.StallLimit;
                    if (stuck && stalled.Add(source))
                    {
                        source.Health.RecordError($"stalled: its oldest event not yet written is {(now - oldest!.Value).TotalSeconds:F0} s old (no longer awaited for typed values)");
                        HealthOf(source);
                        Cut();
                    }
                    else if (!stuck) stalled.Remove(source);
                }
                if (endValues != null) { ValuesOff(endValues, now); endValues = null; }
                while (_marks.TryDequeue(out var label))
                    if (!paused) Recorder("mark", new JsonObject { ["kind"] = "Mark", ["label"] = label });
                EmitAll(fusion.FlushExpired(now));
                // the channel is drained: the watermark — no event older than it can still come — is how far the event
                // time has come: the clock minus the reorder hold and the largest recent lag of a source, what fusion
                // still holds, what a source has stamped but not written yet
                // (not settled on the tick a source turned out to be later than estimated: what it still has is unknown)
                var mark = Watermark(now, fusion.OldestPending, lag.Max(now), pending.Where(x => !stalled.Contains(x.source)).Select(x => x.oldest));
                if (now - mark > options.StallLimit) Cut();          // far behind: nothing is settled, nothing waits
                else if (lag.Max(now) <= lagBefore) foreach (var s in settle.Advance(mark, now, real)) Emit(s);
                if (now - lastHealth >= options.HealthInterval) { lastHealth = now; Health(); WriteElements(options.ElementSaveBatch); }
                else if (elements?.Pending >= options.ElementSaveBatch) WriteElements(options.ElementSaveBatch);
                writer.Commit();
            }
        }
        finally
        {
            await stopSources.CancelAsync().ConfigureAwait(false);
            try { await allDone.ConfigureAwait(false); } catch (Exception ex) { options.Log($"source shutdown: {ex.Message}"); }
            Drain(_ => !paused);
            EmitAll(fusion.FlushAll());
            Cut();
            var stoppedAt = options.Clock();
            owned?.End(stoppedAt); // a value permission never outlives its recording
            ValuesOff(endValues ?? "recording stopped", stoppedAt);
            Health();
            Recorder("recording_state", new JsonObject { ["kind"] = "Recording", ["state"] = "Stopped" });
            writer.Commit();
            WriteElements(int.MaxValue);
            options.Log($"recording {options.RecordingId}: {writer.Written} events written, {privacy.Dropped} filtered by privacy rules, {ChannelDropped} dropped (channel full)");
        }
    }

    /// <summary>The time no event older than which can still come: <paramref name="now"/> minus the reorder hold and the
    /// largest recent lag of a source, the oldest event fusion still holds, the oldest a source has stamped but not
    /// written yet.</summary>
    internal DateTimeOffset Watermark(DateTimeOffset now, DateTimeOffset? fusionOldest, TimeSpan lag, IEnumerable<DateTimeOffset?> sourceOldest)
    {
        var mark = now - options.ReorderHold - lag;
        if (fusionOldest is { } f && f < mark) mark = f;
        foreach (var s in sourceOldest) if (s is { } t && t < mark) mark = t;
        return mark;
    }

    /// <summary>Session events that end the value permission: lock, sign-out, sleep, remote / console disconnect.</summary>
    internal static bool EndsValuePermission(string verb) =>
        verb is "session_lock" or "logoff" or "power_suspend" or "remote_disconnect" or "console_disconnect";

    /// <summary>
    /// From when held events are discarded on noticing a pause: the pause's start when it is known and not in the
    /// future; otherwise everything still held (the flag is noticed up to a second late, so "now" would let that second
    /// through).
    /// </summary>

    internal static DateTimeOffset PauseCutoff(DateTimeOffset? pausedSince, DateTimeOffset now) =>
        pausedSince is { } s && s <= now ? s : DateTimeOffset.MinValue;

    /// <summary>Fills <c>subject.path</c> of an element event from the catalog when a source learned the path after it
    /// reported the event (paths are computed off the event path; the reorder hold gives them time to arrive).</summary>
    internal static FusedEvent WithKnownPath(FusedEvent f, IElementCatalog? catalog)
    {
        var s = f.Event.Subject;
        if (catalog == null || s.Kind != "Element" || s.Ref is not { } r || !r.StartsWith('e')) return f;
        var d = catalog.Describe(r);
        // an element in or below a browser's address-bar dropdown (history, open tabs, typed text): no name, and no
        // names in its path from the dropdown down (the source left them out; a path learned earlier is re-rendered)
        if (d != null && PrivacyFilter.InOmniboxPopup(Path.GetFileName(d.TopLevelExe.Replace('\\', '/')), d.ClassName ?? s.ClassName, d.Path))
        {
            var e = f.Event;
            bool change = e.Verb == "name_change";
            return f with
            {
                Event = e with
                {
                    Subject = s with { Name = null, Path = d.Path is { } p ? PathStepInfo.Render(BlankFromPopup(p)) : null },
                    Before = change && e.Before is RawValue.Label ? RawValue.NotReadValue : e.Before,
                    After = change && e.After is RawValue.Label ? RawValue.NotReadValue : e.After,
                },
            };
        }
        if (s.Path != null) return f;
        return d?.Path is { } path
            ? f with { Event = f.Event with { Subject = s with { Path = PathStepInfo.Render(path) } } }
            : f;
    }

    /// <summary>Path steps without names from the first address-bar dropdown step down.</summary>
    internal static IEnumerable<PathStepInfo> BlankFromPopup(IEnumerable<PathStepInfo> path)
    {
        bool popup = false;
        foreach (var p in path)
        {
            popup |= PrivacyFilter.IsOmniboxPopupClass(p.ClassName);
            yield return popup ? p with { Name = null } : p;
        }
    }

    private async Task RunSource(ISource s, ChannelWriter<RawEvent> w, CancellationToken ct)
    {
        try { await s.RunAsync(w, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            s.Health.State = HealthState.Stopped;
            s.Health.RecordError($"{ex.GetType().Name}: {ex.Message}");
            options.Log($"source {s.Name} stopped: {ex.Message}");
        }
    }
}

internal static class JsonObjectExtensions
{
    public static JsonObject WithoutNulls(this JsonObject o)
    {
        foreach (var k in o.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) o.Remove(k);
        return o;
    }
}

/// <summary>How late events reach the pipeline (arrival clock minus the event's own time): the largest lag of the last
/// minute, so a source that runs behind (a backlog in front of the channel) moves the watermark back with it.</summary>
internal sealed class LagTracker
{
    private TimeSpan _max, _current;
    private DateTimeOffset _since = DateTimeOffset.MinValue;

    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(1);

    public void Observe(DateTimeOffset eventTime, DateTimeOffset now)
    {
        if (now < _since) { _since = now; _max = _current = TimeSpan.Zero; } // the clock stepped back: start over
        var l = now - eventTime;
        if (l < TimeSpan.Zero) l = TimeSpan.Zero;
        if (now - _since > Memory) { _max = _current; _since = now; _current = TimeSpan.Zero; }
        if (l > _current) _current = l;
        if (l > _max) _max = l;
    }

    public TimeSpan Max(DateTimeOffset now) => now - _since > 2 * Memory ? TimeSpan.Zero : _max > _current ? _max : _current;
}
