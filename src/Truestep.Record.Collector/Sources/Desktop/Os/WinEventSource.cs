using System.Threading.Channels;
using Windows.Win32;
using Windows.Win32.UI.Accessibility;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// WinEvents (SetWinEventHook, out of context, own process skipped): foreground, window show / hide / destroy, title
/// changes, dialogs, focus, value and name changes, IME. The hook callback (message-loop thread) captures cheap Win32
/// facts and enqueues; a separate enrichment thread fills in the element with UI Automation (worker with timeouts,
/// MSAA fallback), the dialog's buttons and texts (direct children only) and the IME state, then writes raw events.
/// UIA is skipped for applications the user did not allow, and while the target's responsiveness ping is slow.
/// </summary>
public sealed class WinEventSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.WinEvent;
    public SourceHealth Health { get; } = new();

    private readonly record struct Fact(string Verb, nint Hwnd, int IdObject, int IdChild, nint Root, string ClassName,
        string RootClass, string Title, int Pid, DateTimeOffset T);

    private readonly Channel<Fact> _facts = Channel.CreateBounded<Fact>(new BoundedChannelOptions(20_000)
        { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = false }); // peeked by the pipeline (OldestPending)
    private readonly Dictionary<nint, (string cls, string title, int pid)> _known = []; // hook thread only
    private WINEVENTPROC? _proc;
    private long _raw, _dropped, _filtered, _leftToUia, _backlogShed, _commandBar;
    private readonly int _ownPid = Environment.ProcessId;
    private int _consolePid;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        var cw = Win.ConsoleWindow();
        _consolePid = cw != 0 ? Win.Pid(cw) : 0;
        using var worker = new UiaWorker("enrich", _opt.UiaTimeout);
        Health.OldestPending = OldestPending;
        var enrich = new Thread(() => Enrich(output, worker, ct)) { IsBackground = true, Name = "truestep-record-winevent-enrich" };
        enrich.Start();
        var loop = new MessageLoop("winevent");
        var run = loop.RunAsync(_ =>
        {
            _proc = Callback;
            var hooks = new List<UnhookWinEventSafeHandle>();
            foreach (var e in WinEventMap.Hooked)
            {
                var h = PInvoke.SetWinEventHook(e, e, null, _proc, 0, 0, 0x0000 /*OUTOFCONTEXT*/ | 0x0002 /*SKIPOWNPROCESS*/);
                if (h.IsInvalid) { Health.RecordError($"SetWinEventHook(0x{e:X4}) failed"); h.Dispose(); }
                else hooks.Add(h);
            }
            if (hooks.Count == 0) throw new InvalidOperationException("no WinEvent hook could be installed");
            return () => { foreach (var h in hooks) h.Dispose(); };
        }, null, ct);
        try { await run.ConfigureAwait(false); }
        finally
        {
            _facts.Writer.TryComplete();
            enrich.Join(TimeSpan.FromSeconds(5));
            Health.Detail = Stats(worker);
        }
    }

    private string Stats(UiaWorker w) =>
        $"raw={Interlocked.Read(ref _raw)} filtered={Interlocked.Read(ref _filtered)} dropped={Interlocked.Read(ref _dropped)} " +
        $"leftToUiaEvents={Interlocked.Read(ref _leftToUia)} backlogShed={Interlocked.Read(ref _backlogShed)} chrome={Interlocked.Read(ref _commandBar)} " +
        $"skippedSlow={context.Ping.Skipped} uia{{{w.Stats()}}}";

    // ------------------------------------------------------------------ hook callback (message-loop thread): enqueue only

    private void Callback(HWINEVENTHOOK hook, uint ev, Windows.Win32.Foundation.HWND hwndH, int idObject, int idChild, uint thread, uint msTime)
    {
        try
        {
            Interlocked.Increment(ref _raw);
            if (ev == WinEventMap.EVENT_SYSTEM_DESKTOPSWITCH) { context.RequestInputReset(); return; }
            nint hwnd = hwndH;
            if (hwnd == 0 && ev != WinEventMap.EVENT_SYSTEM_FOREGROUND) { Interlocked.Increment(ref _filtered); return; }
            // the callback time (out of context: always after the event), not dwmsEventTime: GetTickCount has 15.6 ms
            // steps, which could place an effect (dialog_close) before the key-down that caused it
            var t = context.Clock();
            bool top = Win.IsTopLevel(hwnd);
            nint root = top ? hwnd : Win.Root(hwnd);
            var verb = WinEventMap.Verb(ev, idObject, idChild, top, _known.ContainsKey(hwnd), root != 0 && root == Win.Foreground());
            if (verb == null) { Interlocked.Increment(ref _filtered); return; }

            string cls, rootCls, title;
            int pid;
            if (verb is "window_hide" or "window_destroy")
            {
                (cls, title, pid) = _known[hwnd];
                rootCls = cls;
                if (verb == "window_destroy") _known.Remove(hwnd);
            }
            else
            {
                cls = Win.ClassName(hwnd);
                rootCls = root == hwnd ? cls : Win.ClassName(root);
                title = Win.Text(root != 0 ? root : hwnd);
                pid = Win.Pid(hwnd);
                if (pid == _ownPid || (pid == _consolePid && _consolePid != 0)) { Interlocked.Increment(ref _filtered); return; }
                if (verb is "window_show" or "foreground" or "title_change" or "dialog_open" && root != 0)
                {
                    if (WinEventMap.IgnoredWindowClasses.Contains(rootCls)) { Interlocked.Increment(ref _filtered); return; }
                    if (_known.Count > 20_000) _known.Clear();
                    _known[root] = (rootCls, title, pid);
                }
            }
            if (!_facts.Writer.TryWrite(new Fact(verb, hwnd, idObject, idChild, root, cls, rootCls, title, pid, t)))
                Interlocked.Increment(ref _dropped);
        }
        catch (Exception ex) { Health.RecordError("callback: " + ex.GetType().Name); }
    }

    // ------------------------------------------------------------------ enrichment thread

    private readonly Dictionary<string, RawValue> _lastValue = [];

    /// <summary>The stamped time of the fact being enriched (null: none).</summary>
    private DateTimeOffset? _inFlight;
    private readonly Lock _inFlightLock = new();

    /// <summary>The oldest fact stamped but not written yet: the one being enriched (a UI Automation call can take
    /// seconds), else the head of the queue (<see cref="SourceHealth.OldestPending"/>).</summary>
    private DateTimeOffset? OldestPending()
    {
        lock (_inFlightLock) // with the enrichment thread's peek-and-take: never between the two
            return _inFlight ?? (_facts.Reader.TryPeek(out var head) ? head.T : null);
    }

    private void Enrich(ChannelWriter<RawEvent> output, UiaWorker worker, CancellationToken ct)
    {
        var reader = _facts.Reader;
        long lastStats = Environment.TickCount64;
        while (true)
        {
            try
            {
                if (!reader.WaitToReadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult()) break;
            }
            catch (ChannelClosedException) { break; }
            while (true)
            {
                // the head becomes "in flight" before it leaves the queue: OldestPending never misses it in between
                Fact f;
                lock (_inFlightLock)
                {
                    if (!reader.TryPeek(out var head)) break;
                    _inFlight = head.T;
                    if (!reader.TryRead(out f)) { _inFlight = null; break; }
                }
                try
                {
                    foreach (var e in Process(f, worker)) output.TryWrite(e);
                    Health.LastEventAt = f.T;
                }
                catch (Exception ex) { Health.RecordError($"{f.Verb}: {ex.GetType().Name}: {ex.Message}"); }
                finally { lock (_inFlightLock) _inFlight = null; } // written (or failed): no longer in flight
                if (Environment.TickCount64 - lastStats > 10_000) { lastStats = Environment.TickCount64; Health.Detail = Stats(worker); }
            }
            if (worker.InitError != null && Health.State == HealthState.Healthy) Health.RecordError(worker.InitError);
        }
        _ = ct;
    }

    private IEnumerable<RawEvent> Process(Fact f, UiaWorker worker)
    {
        if (context.IsPaused)
        {
            // nothing is recorded while paused: no UIA / MSAA / IME reads; only forget destroyed windows
            if (f.Verb == "window_destroy" && f.Root != 0) { context.Unsubscribe?.Invoke(f.Root); context.Refs.Forget(f.Root); _dialogFirst.Remove(f.Root); }
            yield break;
        }
        var exe = Processes.Exe(f.Pid);
        if (!context.Allowed(exe)) yield break; // never look into applications the user did not allow
        var app = Processes.App(f.Pid, f.Root != 0 ? f.Root : f.Hwnd);
        switch (f.Verb)
        {
            case "foreground" or "window_show" or "window_hide" or "window_destroy" or "title_change" or "dialog_open" or "dialog_close":
                foreach (var e in Window(f, app, exe!, worker)) yield return e;
                break;
            case "focus" or "value_change" or "name_change":
                if (ElementEvent(f, app, exe!, worker) is { } el) yield return el;
                break;
            case "ime_show" or "ime_hide" or "ime_change":
                yield return Ime(f, app);
                break;
        }
    }

    private IEnumerable<RawEvent> Window(Fact f, RawApp? app, string exe, UiaWorker worker)
    {
        nint w = f.Root != 0 ? f.Root : f.Hwnd;
        var verb = f.Verb;
        nint owner = Win.Owner(w);
        nint ownerRoot = owner != 0 ? Win.Root(owner) : 0;
        bool? ownerDisabled = ownerRoot != 0 && Win.IsWindow(ownerRoot) ? !Win.IsEnabled(ownerRoot) : null;
        // a dialog stays a dialog (its owner is enabled again by the time it hides)
        bool dialog = verb is "dialog_open" or "dialog_close" || context.Refs.IsDialog(w)
                      || (verb is not ("window_hide" or "window_destroy")
                          && WinEventMap.IsDialogWindow(f.RootClass, ownerRoot != 0, ownerDisabled, (Win.ExStyle(w) & WinEventMap.WS_EX_DLGMODALFRAME) != 0));
        if (dialog)
        {
            var dref = context.Refs.TopLevel(w, dialog: true);
            // the owner is disabled a few ms after the dialog shows: wait briefly when opening (rare, bounded)
            if (ownerDisabled == false && !context.Refs.IsDialogOpen(dref) && verb is not ("window_hide" or "window_destroy" or "dialog_close"))
                ownerDisabled = WaitDisabled(ownerRoot, TimeSpan.FromMilliseconds(100));
            ownerDisabled = ownerRoot == 0 ? ownerDisabled : context.Refs.Modal(dref, ownerDisabled);
            if (verb == "title_change" && DialogNoise.IsOwnTitle(context.Refs.DialogOpenInfo(dref)?.title, f.Title))
            {
                Interlocked.Increment(ref _filtered); // the dialog setting the title its dialog_open already has
                yield break;
            }
        }
        var fact = new WindowFact(w, f.RootClass, f.Title, app, ownerRoot, ownerDisabled);

        if (dialog && verb is "window_show" or "dialog_open")
        {
            if (DialogOpen(f, w, fact, ownerRoot, worker) is { } open) yield return open;
            yield break;
        }
        if (dialog && verb == "dialog_close")
        {
            var e = DesktopEvents.Window(SourceNames.WinEvent, f.T, "dialog_close", fact, context.Refs);
            if (context.Refs.DialogClosed(e.Subject.Ref!)) yield return e;
            yield break;
        }

        var ev = DesktopEvents.Window(SourceNames.WinEvent, f.T, verb, fact, context.Refs);
        bool ownTitle = false;
        // Office and WPF dialogs raise no DIALOGSTART and may show before their title / owner state is set: open the
        // dialog on its first window event that identifies it
        if (dialog && verb is "foreground" or "title_change" && !context.Refs.IsDialogOpen(ev.Subject.Ref!)
            && DialogOpen(f, w, fact, ownerRoot, worker) is { } opened)
        {
            yield return opened;
            ownTitle = verb == "title_change" && DialogNoise.IsOwnTitle((string?)opened.Payload?["title"], f.Title);
        }
        if (!ownTitle) yield return ev;
        if (dialog && verb is "window_hide" or "window_destroy" && context.Refs.DialogClosed(ev.Subject.Ref!))
            yield return DesktopEvents.Window(SourceNames.WinEvent, f.T, "dialog_close", fact, context.Refs);
        if (verb is "foreground" or "window_show" && app?.Tech is { } tech && _opt.UiaEventTechs.Contains(tech))
            context.Subscribe?.Invoke(w, f.Pid, tech, exe);
        if (verb == "window_destroy")
        {
            context.Unsubscribe?.Invoke(w);
            context.Refs.Forget(w);
            _dialogFirst.Remove(w);
        }
    }

    private static bool? WaitDisabled(nint owner, TimeSpan max)
    {
        long end = Environment.TickCount64 + (long)max.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            if (!Win.IsWindow(owner)) return null;
            if (!Win.IsEnabled(owner)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    /// <summary>First report of each dialog: when, and whether it had its contents.</summary>
    private readonly Dictionary<nint, (DateTimeOffset t, long seenAt, bool complete)> _dialogFirst = [];
    internal static readonly TimeSpan DialogFillIn = TimeSpan.FromSeconds(1);

    /// <summary>dialog_open once per dialog (see <see cref="DialogReports"/>); null = nothing to write.</summary>
    private RawEvent? DialogOpen(Fact f, nint w, WindowFact fact, nint ownerRoot, UiaWorker worker)
    {
        long now = Environment.TickCount64;
        bool open = _dialogFirst.TryGetValue(w, out var first) && context.Refs.IsDialogOpen(context.Refs.TopLevel(w, dialog: true));
        if (open && (first.complete || now - first.seenAt >= DialogFillIn.TotalMilliseconds)) return null; // nothing to add: no UIA call

        List<DialogChild>? children = null;
        string? partial = null, container = null;
        var also = new List<string>();
        if (context.Ping.IsSlow(f.Pid, context.Clock())) partial = "target_slow";
        else if (worker.TryRun(c => Uia.DialogChildren(c, w), out var found, out var err))
        {
            (children, container) = found;
            also.Add(SourceNames.Uia);
            if (!children.Any(ch => ch.ControlTypeId == UiaIds.ButtonType && !string.IsNullOrWhiteSpace(ch.Name))
                && worker.TryRun(c => Uia.DeepDialogButtons(c, w), out var deep, out _, TimeSpan.FromMilliseconds(1500)) && deep is { Count: > 0 })
                children = [.. children, .. deep.Select(b => new DialogChild(UiaIds.ButtonType, b))];
        }
        else partial = err;

        var action = DialogReports.Decide(open, first.complete, partial == null, TimeSpan.FromMilliseconds(now - first.seenAt), DialogFillIn);
        if (action == DialogReports.Action.Skip) return null;
        if (string.IsNullOrEmpty(fact.Title) && !string.IsNullOrWhiteSpace(container)) fact = fact with { Title = container };
        var ownerApp = ownerRoot != 0 ? Processes.App(Win.Pid(ownerRoot), ownerRoot) : null;
        var t = action == DialogReports.Action.FillIn ? first.t : f.T; // same time: fused into the held first report
        // replay facts of a standard dialog: icon and default button (two queries that change nothing)
        var facts = partial == null && WinEventMap.IsDialogClass(f.RootClass) && f.RootClass == "#32770" ? ReplayOs.DialogFactsOf(w, _opt.Log) : default;
        var e = DesktopEvents.Window(SourceNames.WinEvent, t, "dialog_open", fact, context.Refs, children, ownerApp, facts);
        context.Refs.DialogOpened(e.Subject.Ref!);
        if (action == DialogReports.Action.Emit) context.Refs.NoteDialogOpen(e.Subject.Ref!, t, fact.Title);
        if (_dialogFirst.Count > 1000) _dialogFirst.Clear();
        _dialogFirst[w] = action == DialogReports.Action.FillIn ? (first.t, first.seenAt, true) : (f.T, now, partial == null);
        // a fill-in reports UIA's content for the same fact: as a UIA report it is fused without counting as a repeat
        return action == DialogReports.Action.FillIn
            ? e with { Source = SourceNames.Uia, AlsoFrom = [SourceNames.WinEvent] }
            : e with { AlsoFrom = also, PartialReason = partial };
    }

    private RawEvent? ElementEvent(Fact f, RawApp? app, string exe, UiaWorker worker)
    {
        nint root = f.Root;
        var tech = AppTechMap.Classify(f.RootClass);
        if (context.IsUiaSubscribed(root) && tech is "Wpf" or "Uwp")
        {
            // WPF / XAML: these WinEvents come through the UIA→MSAA bridge and cannot be resolved to an element; the UIA
            // subscription reports the same change with the element
            Interlocked.Increment(ref _leftToUia);
            return null;
        }
        if (f.Verb == "name_change" && tech == "Chromium" && !_opt.ChromiumNameChanges) { Interlocked.Increment(ref _filtered); return null; }
        if (f.Verb is "value_change" or "name_change" && !_opt.KeepChromeChanges && WinEventMap.IsChrome(Win.AncestorClasses(f.Hwnd)))
        {
            Interlocked.Increment(ref _commandBar); // Ribbon / status bar state, not a user change (checked before any UIA call)
            return null;
        }

        string? partial = null;
        Resolved? res = null;
        bool backlog = _facts.Reader.CanCount && _facts.Reader.Count > 500;
        if (f.Verb == "name_change" && backlog) { partial = "backlog"; Interlocked.Increment(ref _backlogShed); }
        else if (context.Ping.IsSlow(f.Pid, context.Clock())) partial = "target_slow";
        else
        {
            var req = new Resolve.Request(f.Hwnd, f.IdObject, f.IdChild, f.Pid, f.Verb == "focus", f.Verb == "value_change" && context.Values.ReadsValues, root);
            if (!worker.TryRun(c => Resolve.FromEvent(c, req, context), out res, out var err)) partial = err;
            else if (res == null) partial = "no_element";
        }

        var topRef = root != 0 ? context.Refs.TopLevel(root, f.RootClass) : null;
        RawSubject subject;
        if (res != null)
        {
            var info = res.Info;
            if (res.Value != null && info.ControlTypeId is UiaIds.EditType or UiaIds.DocumentType && info.Name == res.Value)
                info.Name = null; // some edits expose their content as the name
            // the event's window is reliable unless the element was found as "the focused element"; then prefer the
            // element's own window handle, then the window it was last reliably seen in, then the event's window
            long reliable = ReliableWindow(res.ViaFocused, root, res.OwnRoot != 0 ? res.OwnRoot : info.NativeHwnd != 0 ? Win.Root((nint)info.NativeHwnd) : 0);
            nint top = (nint)context.Refs.ResolveTopLevel(context.Refs.Element(info), reliable, root, h => Win.IsWindow((nint)h));
            string topClass = top == root ? f.RootClass : Win.ClassName(top);
            if (top != 0) topRef = context.Refs.TopLevel(top, topClass);
            subject = DesktopEvents.ElementSubject(info, context.Refs, topRef, exe, topClass, top == root ? f.Title : Win.Text(top));
            if (f.Verb is "value_change" or "name_change" && !_opt.KeepChromeChanges && WinEventMap.IsChromeElement(subject.ControlType, subject.Path))
            {
                Interlocked.Increment(ref _commandBar);
                return null;
            }
            if (f.Verb == "name_change" && topRef is ['d', ..] && DialogNoise.IsBuilding(context.Refs.DialogOpenInfo(topRef)?.at, f.T, context.LastInput))
            {
                Interlocked.Increment(ref _filtered); // buttons and icons of a dialog that just opened getting their names
                return null;
            }
        }
        else subject = new RawSubject("Element") { TopLevelRef = topRef, ClassName = f.ClassName.Length > 0 ? f.ClassName : null };

        var also = new List<string>();
        if (res?.Info.FromUia == true) also.Add(SourceNames.Uia);
        if (res?.Info.FromMsaa == true) also.Add(SourceNames.Msaa);
        var e = new RawEvent(SourceNames.WinEvent, f.T, f.Verb, subject)
        {
            App = app == null ? null : app with { Tech = AppTechMap.Classify(f.RootClass, res?.Info.FrameworkId) },
            AlsoFrom = also,
            PartialReason = partial,
            Payload = DesktopEvents.ElementPayload(f.Verb switch { "value_change" => "Value", "name_change" => "Name", _ => null }, res?.Info.FrameworkId),
        };
        switch (f.Verb)
        {
            case "focus" when res != null:
                context.Refs.SetFocus(f.T, new FocusFact(f.Pid, subject, e.App));
                break;
            case "value_change":
                var after = res == null ? RawValue.NotReadValue : ValuePolicy.ToRaw(res.ValueSkip, res.Value);
                RawValue? before = null;
                if (after is not RawValue.NotRead && subject.Ref != null)
                {
                    before = _lastValue.GetValueOrDefault(subject.Ref);
                    if (_lastValue.Count > 20_000) _lastValue.Clear();
                    _lastValue[subject.Ref] = after;
                }
                e = e with { Before = before, After = after };
                break;
            case "name_change" when res?.Info is { Name: { } n } ni:
                // the name of an edit / document / value element may be its content: a value under the value policy
                e = e with { After = ValuePolicy.NameIsValue(ni) ? ValuePolicy.ToRaw(context.Values.DenyReason(ni, exe), n) : new RawValue.Label(n) };
                break;
        }
        return e;
    }

    /// <summary>The window an element event reliably names: the event's own window, unless the element was found as
    /// "the focused element" — then only the element's own window handle counts (a focus WinEvent can still name the
    /// dialog that is closing while the focus is already back in the main window). 0 = unknown.</summary>
    internal static long ReliableWindow(bool viaFocused, long eventRoot, long elementOwnRoot) =>
        elementOwnRoot != 0 ? elementOwnRoot : viaFocused ? 0 : eventRoot;

    private RawEvent Ime(Fact f, RawApp? app)
    {
        nint h = f.Hwnd != 0 ? f.Hwnd : f.Root;
        var (hkl, open, conv) = Win.InputState(h);
        var topRef = f.Root != 0 ? context.Refs.TopLevel(f.Root, f.RootClass) : null;
        return new RawEvent(SourceNames.WinEvent, f.T, f.Verb, new RawSubject("Ime") { TopLevelRef = topRef, ClassName = f.ClassName.Length > 0 ? f.ClassName : null })
        {
            App = app,
            Payload = DesktopEvents.ImePayload(hkl, open ?? false, conv),
            PartialReason = open == null ? "ime_query_failed" : null,
        };
    }
}
