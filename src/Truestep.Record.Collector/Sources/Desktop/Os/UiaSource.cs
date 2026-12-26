using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Interop.UIAutomationClient;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// UI Automation event subscriptions. WPF / UWP / WinUI raise UIA events but not (all) the corresponding WinEvents —
/// WPF text boxes raise none for focus or value changes — so these are the primary source there.
/// <list type="bullet">
/// <item>Global focus-changed handler (element-scope cache, no live reference); kept for UIA frameworks only (Win32 stays
/// on WinEvent + MSAA).</item>
/// <item>Per top-level window of a UIA application (asked for by the WinEvent source on foreground / show), removed on
/// destroy: property changes (Value, Name, ToggleState, IsSelected, ExpandCollapseState, IsEnabled, ItemStatus; Chromium
/// state properties only), Invoke, WindowOpened; StructureChanged only for allow-listed applications. One
/// IUIAutomation6 handler group per window (one registration round trip), individual registrations as a fallback.</item>
/// <item>Registration runs on its own MTA thread (never abandoned, so registrations always have an owner).</item>
/// <item>Callbacks read only the sender's cached properties (no call back into UIA, no cross-process call), enqueue with
/// TryWrite and return; a per-process token bucket bounds the rate. New values arrive in the event itself (no
/// ValuePattern call); they are kept only under the value policy.</item>
/// </list>
/// </summary>
public sealed class UiaSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.Uia;
    public SourceHealth Health { get; } = new();

    private readonly BlockingCollection<Action> _ops = [];
    private readonly ConcurrentDictionary<long, Sub> _subs = new();
    private readonly ConcurrentDictionary<int, Bucket> _buckets = new();
    private readonly ConcurrentDictionary<string, RawValue> _lastValue = new();
    private readonly HashSet<string> _frameworks = new(StringComparer.OrdinalIgnoreCase);
    private ChannelWriter<RawEvent>? _out;
    private IUIAutomation? _auto;
    private IUIAutomation6? _auto6;
    private IUIAutomationCacheRequest? _cache;
    private FocusHandler? _focus;
    private volatile bool _stopping;
    private readonly int _ownPid = Environment.ProcessId;
    private readonly Channel<(IUIAutomationElement element, int pid, string elementRef, nint top, int attempt)> _pathRequests =
        Channel.CreateBounded<(IUIAutomationElement, int, string, nint, int)>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private long _paths;
    private long _extractUs, _extractMaxUs, _lookupUs, _lookupMaxUs;
    private long _callbacks, _cbTotalUs, _cbMaxUs, _cbErrors, _throttled, _filtered, _subErrors;

    private sealed class Sub
    {
        public required long Hwnd; public required int Pid; public required string Tech;
        public bool Structure;
        public volatile int State; // 0 pending, 1 subscribed, -1 failed, 2 removed
        public IUIAutomationElement? Element;
        public IUIAutomationEventHandlerGroup? Group;
        public WindowHandler? Handler;
        public int[] Props = [];
        public int[] Events = [];
    }

    private sealed class Bucket { public double Tokens; public long Last; }

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        _out = output;
        foreach (var t in _opt.UiaEventTechs)
            _frameworks.Add(t switch { "Wpf" => "WPF", "Uwp" => "XAML", "Chromium" => "Chrome", "WinForms" => "WinForm", _ => t });
        var thread = new Thread(Loop) { IsBackground = true, Name = "truestep-record-uia-events" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        var init = new TaskCompletionSource();
        _ops.Add(() =>
        {
            for (int i = 0; i < 4 && !_stopping; i++)
            {
                try { lock (Uia.InitLock) Init(); init.TrySetResult(); return; }
                catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
                {
                    Health.RecordError($"init attempt {i + 1}: 0x{ex.HResult:X8} {ex.Message}");
                    Thread.Sleep(300);
                }
            }
            init.TrySetResult();
        });
        await init.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (_auto == null) { Health.State = HealthState.Stopped; _ops.CompleteAdding(); return; }

        var paths = _opt.ElementPaths ? Task.Run(PathsAsync, CancellationToken.None) : Task.CompletedTask;
        context.IsUiaSubscribed = h => _subs.TryGetValue(h, out var s) && s.State == 1;
        context.Subscribe = EnsureSubscribed;
        context.Unsubscribe = h => { if (_subs.TryRemove(h, out var s)) _ops.Add(() => Remove(s)); };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                Health.Detail = Stats();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            _stopping = true;
            context.Subscribe = null;
            context.Unsubscribe = null;
            var done = new TaskCompletionSource();
            _ops.Add(() =>
            {
                try { _auto?.RemoveAllEventHandlers(); }
                catch (COMException ex) { Health.RecordError("RemoveAllEventHandlers: " + ex.Message); }
                finally { done.TrySetResult(); }
            });
            await Task.WhenAny(done.Task, Task.Delay(3000, CancellationToken.None)).ConfigureAwait(false);
            _ops.CompleteAdding();
            _pathRequests.Writer.TryComplete();
            await paths.ConfigureAwait(false);
            Health.Detail = Stats();
        }
    }

    /// <summary>
    /// Paths of elements first seen through focus events, computed off the callback threads from the focus event's own
    /// element (the focus handler's cache request keeps a live reference, so the path does not depend on the element
    /// still having the focus). While the application is slow the request is retried later (up to 3 times, 1 s apart)
    /// instead of being dropped. The pipeline fills the path into events still held for reordering (1.5 s).
    /// </summary>
    private async Task PathsAsync()
    {
        using var worker = new UiaWorker("paths", _opt.UiaTimeout);
        await foreach (var (element, pid, elementRef, top, attempt) in _pathRequests.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (_stopping || context.Refs.HasPath(elementRef) || context.IsPaused) continue; // paused: no reads
            if (context.Ping.IsSlow(pid, context.Clock()))
            {
                if (attempt < 3)
                    _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => _pathRequests.Writer.TryWrite((element, pid, elementRef, top, attempt + 1)), TaskScheduler.Default);
                continue;
            }
            bool browser = ValuePolicy.IsBrowser(Processes.Exe(pid));
            if (worker.TryRun(c => (path: Uia.Path(c, element, top, browser, out var w), web: w), out var found, out _) && found.path is { } path)
            {
                context.Refs.SetPath(elementRef, path, found.web);
                Interlocked.Increment(ref _paths);
            }
        }
    }

    private string Stats()
    {
        long cb = Interlocked.Read(ref _callbacks);
        return $"subscriptions={_subs.Values.Count(s => s.State == 1)} subErrors={Interlocked.Read(ref _subErrors)} callbacks={cb} " +
               $"cbAvgUs={(cb == 0 ? 0 : Interlocked.Read(ref _cbTotalUs) / cb)} cbMaxUs={Interlocked.Read(ref _cbMaxUs)} " +
               $"cbErrors={Interlocked.Read(ref _cbErrors)} throttled={Interlocked.Read(ref _throttled)} filtered={Interlocked.Read(ref _filtered)} " +
               $"initialDropped={context.Properties.Dropped} paths={Interlocked.Read(ref _paths)} " +
               $"extract{{avgUs={(cb == 0 ? 0 : Interlocked.Read(ref _extractUs) / cb)} maxUs={Interlocked.Read(ref _extractMaxUs)}}} " +
               $"lookup{{avgUs={(cb == 0 ? 0 : Interlocked.Read(ref _lookupUs) / cb)} maxUs={Interlocked.Read(ref _lookupMaxUs)}}} " +
               $"process{{{Processes.Stats()}}}";
    }

    private void Loop()
    {
        foreach (var op in _ops.GetConsumingEnumerable())
        {
            try { op(); }
            catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
        }
    }

    private void Init()
    {
        var auto = Uia.Automation();
        _auto = auto;
        if (auto is IUIAutomation6 a6)
        {
            _auto6 = a6;
            try { a6.CoalesceEvents = (CoalesceEventsOptions)1; } catch (COMException) { } // UIA drops duplicate events
            try { a6.ConnectionRecoveryBehavior = (ConnectionRecoveryBehaviorOptions)1; } catch (COMException) { }
        }
        _cache = Uia.ElementCache(auto, live: false);
        // warm up what the callbacks use (time zone, F# path rendering, process lookup), so the first callbacks do not
        // pay for one-time initialisation
        _ = context.Clock();
        _ = PathStepInfo.Render([new PathStepInfo("Pane", Name: "warm-up")]);
        _ = Processes.Exe(Environment.ProcessId);
        _focus = new FocusHandler(this);
        // the focus handler keeps a live reference to the sender (for its path); every other handler uses cached data only
        auto.AddFocusChangedEventHandler(_opt.ElementPaths ? Uia.ElementCache(auto, live: true) : _cache, _focus);
    }

    // ------------------------------------------------------------------ per-window subscriptions

    private void EnsureSubscribed(long hwnd, int pid, string tech, string exe)
    {
        if (_stopping || _auto == null || hwnd == 0 || pid == _ownPid || _subs.ContainsKey(hwnd)) return;
        if (_subs.Count > 500) return;
        var sub = new Sub { Hwnd = hwnd, Pid = pid, Tech = tech, Structure = _opt.UiaStructureApps.Contains(Path.GetFileName(exe)) };
        if (_subs.TryAdd(hwnd, sub)) _ops.Add(() => Subscribe(sub));
    }

    private void Subscribe(Sub sub)
    {
        if (_stopping || _auto == null || _cache == null) return;
        try
        {
            var el = _auto.ElementFromHandle((nint)sub.Hwnd);
            if (el == null) { sub.State = -1; return; }
            sub.Element = el;
            var props = new List<int> { UiaIds.ValueValue, UiaIds.ToggleState, UiaIds.SelectionItemIsSelected, UiaIds.ExpandCollapseState };
            // Chromium already raises plenty of name WinEvents; WPF / XAML get the full set (validation text is ItemStatus)
            if (sub.Tech != "Chromium") props.AddRange([UiaIds.Name, UiaIds.IsEnabled, UiaIds.ItemStatus]);
            sub.Props = [.. props];
            sub.Events = [UiaIds.InvokeInvokedEvent, UiaIds.WindowOpenedEvent];
            var h = new WindowHandler(this, sub.Hwnd, sub.Pid);
            sub.Handler = h;
            var scope = TreeScope.TreeScope_Subtree;
            if (_auto6 != null)
            {
                _auto6.CreateEventHandlerGroup(out var g);
                g.AddPropertyChangedEventHandler(scope, _cache, h, ref sub.Props[0], sub.Props.Length);
                foreach (var ev in sub.Events) g.AddAutomationEventHandler(ev, scope, _cache, h);
                if (sub.Structure) g.AddStructureChangedEventHandler(scope, _cache, h);
                _auto6.AddEventHandlerGroup(el, g);
                sub.Group = g;
            }
            else
            {
                _auto.AddPropertyChangedEventHandler(el, scope, _cache, h, sub.Props);
                foreach (var ev in sub.Events) _auto.AddAutomationEventHandler(ev, el, scope, _cache, h);
                if (sub.Structure) _auto.AddStructureChangedEventHandler(el, scope, _cache, h);
            }
            sub.State = 1;
            if (_stopping || !_subs.ContainsKey(sub.Hwnd)) Remove(sub); // destroyed while registering
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException)
        {
            sub.State = -1;
            Interlocked.Increment(ref _subErrors);
        }
    }

    private void Remove(Sub sub)
    {
        if (sub.State != 1 || _auto == null || sub.Element == null) { sub.State = 2; return; }
        sub.State = 2;
        try
        {
            if (sub.Group != null) _auto6!.RemoveEventHandlerGroup(sub.Element, sub.Group);
            else
            {
                _auto.RemovePropertyChangedEventHandler(sub.Element, sub.Handler);
                foreach (var ev in sub.Events) _auto.RemoveAutomationEventHandler(ev, sub.Element, sub.Handler);
                if (sub.Structure) _auto.RemoveStructureChangedEventHandler(sub.Element, sub.Handler);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
    }

    // ------------------------------------------------------------------ callbacks (UIA's threads): enqueue only

    private bool Admit(int pid)
    {
        int rate = Math.Max(1, _opt.UiaEventRate);
        var b = _buckets.GetOrAdd(pid, _ => new Bucket { Tokens = rate * 2, Last = Stopwatch.GetTimestamp() });
        lock (b)
        {
            long now = Stopwatch.GetTimestamp();
            b.Tokens = Math.Min(rate * 2, b.Tokens + (now - b.Last) * (double)rate / Stopwatch.Frequency);
            b.Last = now;
            if (b.Tokens < 1) { Interlocked.Increment(ref _throttled); return false; }
            b.Tokens -= 1;
            return true;
        }
    }

    private void Measured(Action a)
    {
        long t0 = Stopwatch.GetTimestamp();
        try { if (!_stopping && !context.IsPaused) a(); } // paused: no reads of the sender, nothing written
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException or InvalidOperationException)
        { Interlocked.Increment(ref _cbErrors); }
        finally
        {
            long us = (long)Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
            Interlocked.Increment(ref _callbacks);
            Interlocked.Add(ref _cbTotalUs, us);
            if (us > Interlocked.Read(ref _cbMaxUs)) Interlocked.Exchange(ref _cbMaxUs, us);
        }
    }

    /// <summary>Element subject + app of a callback's sender, or null when it must not be recorded.</summary>
    /// <param name="root">the subscribed window the event came from (reliable), or 0 (focus events).</param>
    /// <param name="fallbackRoot">used only when neither the event nor earlier events tell the element's window.</param>
    private (ElementInfo info, RawSubject subject, RawApp app, string exe)? Describe(IUIAutomationElement sender, long root, int pid, long fallbackRoot = 0)
    {
        long t0 = Stopwatch.GetTimestamp();
        var info = Uia.Extract(sender); // cached properties: in-process COM calls only
        long t1 = Stopwatch.GetTimestamp();
        Add(ref _extractUs, ref _extractMaxUs, t0, t1);
        try { return Describe(info, root, pid, fallbackRoot); }
        finally { Add(ref _lookupUs, ref _lookupMaxUs, t1, Stopwatch.GetTimestamp()); }
    }

    private static void Add(ref long total, ref long max, long from, long to)
    {
        long us = (to - from) * 1_000_000 / Stopwatch.Frequency;
        Interlocked.Add(ref total, us);
        if (us > Interlocked.Read(ref max)) Interlocked.Exchange(ref max, us);
    }

    /// <summary>Process, window and ref lookups for an extracted element (Win32 calls that do not message the target).</summary>
    private (ElementInfo info, RawSubject subject, RawApp app, string exe)? Describe(ElementInfo info, long root, int pid, long fallbackRoot)
    {
        if (info.Pid == 0) info.Pid = pid;
        if (info.Pid == _ownPid) return null;
        var exe = Processes.Exe(info.Pid);
        if (!context.Allowed(exe)) { Interlocked.Increment(ref _filtered); return null; }
        long reliable = root != 0 ? root : info.NativeHwnd != 0 ? Win.Root((nint)info.NativeHwnd) : 0;
        var elementRef = context.Refs.Element(info);
        nint top = (nint)context.Refs.ResolveTopLevel(elementRef, reliable, fallbackRoot, h => Win.IsWindow((nint)h));
        var app = Processes.App(info.Pid, top, info.FrameworkId);
        if (app == null) return null;
        var topClass = top != 0 ? Win.ClassName(top) : null;
        var topRef = top != 0 ? context.Refs.TopLevel(top, topClass) : null;
        var subject = DesktopEvents.ElementSubject(info, context.Refs, topRef, exe, topClass, app.Title);
        return (info, subject, app, exe!);
    }

    private void Emit(RawEvent e)
    {
        Health.LastEventAt = e.Time;
        _out?.TryWrite(e);
    }

    private void OnFocus(IUIAutomationElement sender) => Measured(() =>
    {
        if (sender.GetCachedPropertyValue(UiaIds.FrameworkId) is not string fw || !_frameworks.Contains(fw))
        {
            Interlocked.Increment(ref _filtered); // Win32 etc.: the WinEvent path reports it
            return;
        }
        var pidObj = sender.GetCachedPropertyValue(UiaIds.ProcessId);
        int pid = pidObj is int p ? p : 0;
        if (pid == 0 || !Admit(pid)) return;
        var t = context.Clock();
        var fg = Win.Foreground();
        long fallback = fg != 0 && Win.Pid(fg) == pid ? fg : 0;
        if (Describe(sender, 0, pid, fallback) is not { } d) return;
        context.Refs.SetFocus(t, new FocusFact(d.info.Pid, d.subject, d.app));
        long root = context.Refs.KnownTopLevel(d.subject.Ref!) is var k && k != 0 ? k : fallback;
        if (_opt.ElementPaths && d.info.RuntimeId != null && d.subject.Path == null && root != 0)
            _pathRequests.Writer.TryWrite((sender, d.info.Pid, d.subject.Ref!, (nint)root, 0));
        Emit(new RawEvent(SourceNames.Uia, t, "focus", d.subject)
            { App = d.app, Payload = DesktopEvents.ElementPayload(null, d.info.FrameworkId) });
    });

    private void OnProperty(long root, int pid, IUIAutomationElement sender, int propertyId, object? newValue) => Measured(() =>
    {
        if (UiaEventMap.Property(propertyId) is not { } map || !Admit(pid)) return;
        if (Describe(sender, root, pid) is not { } d) return;
        if (propertyId is UiaIds.ValueValue or UiaIds.Name && !_opt.KeepChromeChanges && WinEventMap.IsChromeElement(d.subject.ControlType, d.subject.Path)) return;
        var t = context.Clock();
        var r = d.subject.Ref!;
        RawValue? before = null, after;
        if (propertyId == UiaIds.ValueValue)
        {
            // the value came with the event (no read, no side effect); it is still kept only under the value policy
            var deny = context.Values.DenyReason(d.info, d.exe);
            after = ValuePolicy.ToRaw(deny, newValue as string);
            if (after is not RawValue.NotRead)
            {
                before = _lastValue.GetValueOrDefault(r);
                if (_lastValue.Count > 20_000) _lastValue.Clear();
                _lastValue[r] = after;
            }
        }
        else
        {
            var label = UiaEventMap.StateLabel(propertyId, newValue);
            if (!context.Properties.Accept(r, propertyId, label, t, out var previous)) return;
            if (propertyId == UiaIds.Name && ValuePolicy.NameIsValue(d.info))
            {
                // the name of an edit / document / value element may be its content: a value under the value policy
                after = ValuePolicy.ToRaw(context.Values.DenyReason(d.info, d.exe), label);
                before = null;
            }
            else
            {
                after = string.IsNullOrEmpty(label) ? RawValue.EmptyValue : new RawValue.Label(label);
                before = previous == null ? null : previous.Length == 0 ? RawValue.EmptyValue : new RawValue.Label(previous);
            }
        }
        Emit(new RawEvent(SourceNames.Uia, t, map.verb, d.subject)
            { App = d.app, Before = before, After = after, Payload = DesktopEvents.ElementPayload(map.property, d.info.FrameworkId) });
    });

    private void OnAutomationEvent(long root, int pid, IUIAutomationElement sender, int eventId) => Measured(() =>
    {
        if (UiaEventMap.Automation(eventId) is not { } verb || !Admit(pid)) return;
        if (verb == "window_show")
        {
            // WPF windows opened inside the app; #32770 dialogs are reported (with their contents) by the WinEvent source
            var info = Uia.Extract(sender);
            if (info.NativeHwnd == 0 || WinEventMap.IsDialogClass(info.ClassName)) return;
            nint h = (nint)info.NativeHwnd;
            if (!Win.IsTopLevel(h)) return;
            var exe = Processes.Exe(info.Pid != 0 ? info.Pid : pid);
            if (!context.Allowed(exe)) return;
            var app = Processes.App(info.Pid != 0 ? info.Pid : pid, h, info.FrameworkId);
            Emit(DesktopEvents.Window(SourceNames.Uia, context.Clock(), "window_show", new WindowFact(h, Win.ClassName(h), Win.Text(h), app), context.Refs));
            return;
        }
        if (Describe(sender, root, pid) is not { } d) return;
        Emit(new RawEvent(SourceNames.Uia, context.Clock(), verb, d.subject)
            { App = d.app, Payload = DesktopEvents.ElementPayload(null, d.info.FrameworkId) });
    });

    private void OnStructure(long root, int pid, IUIAutomationElement sender, StructureChangeType type) => Measured(() =>
    {
        if (!Admit(pid) || Describe(sender, root, pid) is not { } d) return;
        var change = (int)type switch
        {
            0 => "child_added", 1 => "child_removed", 2 => "children_invalidated",
            3 => "children_bulk_added", 4 => "children_bulk_removed", 5 => "children_reordered", _ => "changed",
        };
        var t = context.Clock();
        if (change == "child_added") context.Properties.ChildAdded(d.subject.Ref!, t);
        Emit(new RawEvent(SourceNames.Uia, t, "structure_change", d.subject)
            { App = d.app, After = new RawValue.Label(change), Payload = DesktopEvents.ElementPayload(null, d.info.FrameworkId) });
    });

    // ------------------------------------------------------------------ COM handler objects

    [ComVisible(true)]
    public sealed class FocusHandler : IUIAutomationFocusChangedEventHandler
    {
        private readonly UiaSource _s;
        internal FocusHandler(UiaSource s) { _s = s; }
        public void HandleFocusChangedEvent(IUIAutomationElement sender) { if (sender != null) _s.OnFocus(sender); }
    }

    /// <summary>One object per subscribed window: knows its root hwnd and pid, so every event gets its app.</summary>
    [ComVisible(true)]
    public sealed class WindowHandler : IUIAutomationPropertyChangedEventHandler, IUIAutomationEventHandler, IUIAutomationStructureChangedEventHandler
    {
        private readonly UiaSource _s;
        private readonly long _root;
        private readonly int _pid;
        internal WindowHandler(UiaSource s, long root, int pid) { _s = s; _root = root; _pid = pid; }

        public void HandlePropertyChangedEvent(IUIAutomationElement sender, int propertyId, object newValue)
        { if (sender != null) _s.OnProperty(_root, _pid, sender, propertyId, newValue); }
        public void HandleAutomationEvent(IUIAutomationElement sender, int eventId)
        { if (sender != null) _s.OnAutomationEvent(_root, _pid, sender, eventId); }
        public void HandleStructureChangedEvent(IUIAutomationElement sender, StructureChangeType changeType, int[] runtimeId)
        { if (sender != null) _s.OnStructure(_root, _pid, sender, changeType); }
    }
}

/// <summary>The MSAA fallback as a source of its own for health reporting: it runs inside the WinEvent enrichment
/// (accName / accRole / accState, accValue only under the value policy) and contributes <c>Msaa</c> to those events.</summary>
public sealed class MsaaSource(DesktopContext context) : ISource
{
    public string Name => SourceNames.Msaa;
    public SourceHealth Health => context.MsaaHealth;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        try { await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
