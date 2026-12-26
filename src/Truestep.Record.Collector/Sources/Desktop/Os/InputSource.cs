using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Lineage;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// Input facts from low-level hooks (WH_MOUSE_LL, WH_KEYBOARD_LL) on a dedicated thread (a slow hook makes the whole
/// desktop's mouse sluggish — screenpipe #7059 / #7569 — so nothing else runs on it):
/// <list type="bullet">
/// <item>mouse: button presses only (movement and wheel are passed on untouched) → <c>click</c> / <c>double_click</c> /
/// <c>right_click</c>; the element under the pointer is identified afterwards with UIA (short timeout);</item>
/// <item>keyboard: never characters. Typing → coalesced <c>key</c> events with a count and no key; Enter / Escape / Delete
/// / Tab → their own <c>key</c> with <c>keys</c>; modifier combinations and F-keys → <c>shortcut</c> ("Ctrl+S", "F5");
/// Ctrl+C / X / V (and Ctrl+Insert, Shift+Delete, Shift+Insert) → <c>copy</c> / <c>cut</c> / <c>paste</c>.</item>
/// </list>
/// The hook callbacks only copy the message, key code / position and time into a lock-free queue; classification and
/// attribution happen on a consumer thread (polling every 15 ms), so the callback does no lookups and no allocation.
/// One exception, still without a message to any window: a button press in a standard dialog in front also copies the
/// dialog and the button under the point (<see cref="DialogPress"/>), because a message box closes on the release,
/// before the consumer could look the element up.
/// </summary>
public sealed partial class InputSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.Input;
    public SourceHealth Health { get; } = new();

    private const uint WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105,
        WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;

    /// <summary>What a hook callback captures: the message, the key code or pointer position, and the OS time. Nothing
    /// else happens in the callback; the key code is classified (and dropped for typing) on the consumer thread.</summary>
    /// <remarks><c>Stamp</c> is a Stopwatch timestamp taken in the callback: the OS times in the hook structs come from
    /// GetTickCount (15.6 ms steps), too coarse to order a key before the dialog_close it caused a few ms later.</remarks>
    internal readonly record struct RawInput(bool Mouse, uint Message, int Vk, int X, int Y, long Stamp, nint Foreground = 0, bool Extended = false, Modifiers Mods = Modifiers.None, long ClipSeq = 0, bool InOverlay = false, DialogPress Dialog = default);

    /// <summary>A button's text as the hook copies it (plain data: the hook record holds no reference).</summary>
    [System.Runtime.CompilerServices.InlineArray(PressTextLength)]
    internal struct PressText { private char _c; }

    internal const int PressTextLength = 64;

    /// <summary>What the mouse hook saw under a press in a standard dialog in front (<see cref="DialogHit"/>), as plain
    /// data. <c>Dialog</c> = 0: none.</summary>
    internal struct DialogPress
    {
        public long Dialog, Control;
        public int Pid, ControlId, ControlStyle, TextLength;
        public bool Button;
        public PressText Text;

        public readonly DialogHit? ToHit(string? title)
        {
            if (Dialog == 0) return null;
            var text = Text; // a copy: an inline array of a readonly instance is read through a local
            ReadOnlySpan<char> chars = text;
            return new DialogHit(Dialog, Pid, title, Control, ControlId, Control == 0 ? null : Button ? "Button" : "", ControlStyle,
                Button && TextLength > 0 ? new string(chars[..TextLength]) : null);
        }
    }

    /// <summary>Keys whose press reads the clipboard sequence number in the hook (C, V, X, Insert, Delete: copy / paste /
    /// cut with Ctrl or Shift), before the application acts on them.</summary>
    internal static bool ReadsClipSeq(int vk) => vk is 'C' or 'V' or 'X' or KeyClassifier.VK_INSERT or KeyClassifier.VK_DELETE;

    /// <summary>The capture overlay window in front (0 = none; <see cref="CaptureArming"/>, decided by the consumer per
    /// foreground change). The mouse hook compares the foreground window with it — one cheap call — and only then
    /// queues the left button's release (its position is the region's corner); otherwise releases are passed on
    /// untouched, as all movement is.</summary>
    private long _overlayHwnd;
    private int _leftDown;

    private readonly CaptureArming _arming = new();
    private nint _lastForeground = -1;

    /// <summary>Wall-clock time of a Stopwatch timestamp taken earlier (<paramref name="stamp"/>), given the wall clock
    /// <paramref name="now"/> read at Stopwatch time <paramref name="nowStamp"/>. Sub-millisecond resolution.</summary>
    internal static DateTimeOffset WallClock(DateTimeOffset now, long nowStamp, long stamp) =>
        now - TimeSpan.FromTicks((long)((nowStamp - stamp) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));

    /// <summary>
    /// What was known about the target of a key when it was taken off the hook queue (within ~15 ms of the press):
    /// the foreground window, its process and app, and its window subject. Captured then, because the window can be gone
    /// by the time the key is attributed (Alt+Y closes the dialog it was pressed in). Equal = same window and process.
    /// </summary>
    internal sealed record KeyContext(long Foreground, int Pid, RawApp? App, RawSubject? Window)
    {
        public bool Equals(KeyContext? other) => other is not null && other.Foreground == Foreground && other.Pid == Pid;
        public override int GetHashCode() => HashCode.Combine(Foreground, Pid);
    }

    /// <summary>
    /// App and subject of a key: the element focused at key time when it belongs to the key's process; else the window
    /// captured at key time; the app from the key-time capture, else from the focus. Null when nothing at all is known
    /// (then the key cannot be attributed to an application and would not be recorded anyway).
    /// </summary>
    internal static (RawApp app, RawSubject subject)? Attribute(KeyContext ctx, FocusFact? focusAtKeyTime)
    {
        int pid = ctx.Pid != 0 ? ctx.Pid : focusAtKeyTime?.Pid ?? 0;
        var app = ctx.App ?? (focusAtKeyTime != null && focusAtKeyTime.Pid == pid ? focusAtKeyTime.App : null);
        if (app == null) return null;
        var subject = KeySubject(focusAtKeyTime, pid) ?? ctx.Window ?? new RawSubject("Process") { Name = Path.GetFileName(app.Exe) };
        return (app, subject);
    }

    private readonly ConcurrentQueue<RawInput> _queue = new();
    private int _queued;
    private const int MaxQueued = 10_000;
    private HOOKPROC? _mouseProc, _keyProc;
    private HHOOK _mouseHook, _keyHook;
    private long _hookCalls, _hookTotalUs, _hookMaxUs, _dropped, _emitted;

    /// <summary>Keys other than typing are attributed after this delay, so a focus change reported just before the key
    /// (UIA callbacks arrive a few ms after the OS event) is already in the focus history.</summary>
    internal static readonly TimeSpan KeyAttributionDelay = TimeSpan.FromMilliseconds(150);

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        using var worker = new UiaWorker("click", _opt.ClickUiaTimeout);
        using var stop = new CancellationTokenSource();
        var consumer = new Thread(() => Consume(output, worker, stop.Token)) { IsBackground = true, Name = "truestep-record-input-consumer" };
        consumer.Start();
        var loop = new MessageLoop("input-hooks", ThreadPriority.AboveNormal);
        try
        {
            await loop.RunAsync(_ =>
            {
                _mouseProc = MouseProc;
                _keyProc = KeyProc;
                // compile the callbacks and warm the queue before the first real event (a first-call JIT inside a
                // low-level hook delays every mouse message of the desktop)
                RuntimeHelpers.PrepareMethod(typeof(InputSource).GetMethod(nameof(MouseProc), BindingFlags.NonPublic | BindingFlags.Instance)!.MethodHandle);
                RuntimeHelpers.PrepareMethod(typeof(InputSource).GetMethod(nameof(KeyProc), BindingFlags.NonPublic | BindingFlags.Instance)!.MethodHandle);
                RuntimeHelpers.PrepareMethod(typeof(InputSource).GetMethod(nameof(Enqueue), BindingFlags.NonPublic | BindingFlags.Instance)!.MethodHandle);
                _queue.Enqueue(default);
                _queue.TryDequeue(out var _);
                var module = (HINSTANCE)(nint)PInvoke.GetModuleHandle((PCWSTR)default);
                _mouseHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_MOUSE_LL, _mouseProc, module, 0);
                _keyHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _keyProc, module, 0);
                if (_mouseHook.IsNull) Health.RecordError("SetWindowsHookEx(WH_MOUSE_LL) failed");
                if (_keyHook.IsNull) Health.RecordError("SetWindowsHookEx(WH_KEYBOARD_LL) failed");
                if (_mouseHook.IsNull && _keyHook.IsNull) throw new InvalidOperationException("no input hook could be installed");
                return () =>
                {
                    if (!_mouseHook.IsNull) PInvoke.UnhookWindowsHookEx(_mouseHook);
                    if (!_keyHook.IsNull) PInvoke.UnhookWindowsHookEx(_keyHook);
                };
            }, null, ct).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            consumer.Join(TimeSpan.FromSeconds(3));
            Health.Detail = Stats(worker);
            _counter?.Dispose();
            _menuWorker?.Dispose();
        }
    }

    private string Stats(UiaWorker w)
    {
        long n = Interlocked.Read(ref _hookCalls);
        return $"events={Interlocked.Read(ref _emitted)} dropped={Interlocked.Read(ref _dropped)} " +
               $"hook{{avgUs={(n == 0 ? 0 : (double)Interlocked.Read(ref _hookTotalUs) / n):F1} maxUs={Interlocked.Read(ref _hookMaxUs)} " +
               $"deliveryMaxMs={Interlocked.Read(ref _deliveryMaxMs)} deliveredLate={Interlocked.Read(ref _deliveryLate)}}} uia{{{w.Stats()}}}";
    }

    // ------------------------------------------------------------------ hook callbacks: copy a few fields, enqueue, return

    private void Enqueue(in RawInput r)
    {
        if (Interlocked.Increment(ref _queued) > MaxQueued) { Interlocked.Decrement(ref _queued); Interlocked.Increment(ref _dropped); return; }
        _queue.Enqueue(r);
    }

    private unsafe LRESULT MouseProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0)
        {
            uint msg = (uint)(nuint)wParam;
            if (msg == WM_LBUTTONDOWN) Volatile.Write(ref _leftDown, 1); // the button state only, no position (an overlay that
            else if (msg == WM_LBUTTONUP) Volatile.Write(ref _leftDown, 0); // comes to the front under a held press takes it over)
            long overlay = Interlocked.Read(ref _overlayHwnd);
            bool inOverlay = overlay != 0 && msg is WM_LBUTTONDOWN or WM_LBUTTONUP && (nint)PInvoke.GetForegroundWindow() == (nint)overlay;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN || (msg == WM_LBUTTONUP && inOverlay)) // movement, wheel, other button-ups: untouched
            {
                long t0 = Stopwatch.GetTimestamp();
                var s = (MSLLHOOKSTRUCT*)(nint)lParam;
                nint fg = msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN ? PInvoke.GetForegroundWindow() : 0;
                Enqueue(new RawInput(true, msg, 0, s->pt.X, s->pt.Y, t0, msg == WM_LBUTTONDOWN ? fg : 0, ClipSeq: msg == WM_LBUTTONDOWN ? CaptureOs.ClipSeq() : 0, InOverlay: inOverlay,
                    Dialog: msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN ? HitDialog(fg, s->pt) : default)); // the foreground at the press: a popup menu (InputSource.Menus), a message box
                Delivery(s->time);
                Measure(t0);
            }
        }
        return PInvoke.CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private unsafe LRESULT KeyProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0)
        {
            long t0 = Stopwatch.GetTimestamp();
            var s = (KBDLLHOOKSTRUCT*)(nint)lParam;
            uint msg = (uint)(nuint)wParam;
            int vk = (int)s->vkCode;
            Enqueue(new RawInput(false, msg, vk, 0, 0, t0, PInvoke.GetForegroundWindow(),
                ((uint)s->flags & 0x01) != 0 /* LLKHF_EXTENDED */, ModifiersNow(),
                msg is WM_KEYDOWN or WM_SYSKEYDOWN && ReadsClipSeq(vk) ? CaptureOs.ClipSeq() : 0));
            Delivery(s->time);
            Measure(t0);
        }
        return PInvoke.CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    private static readonly int OwnPid = Environment.ProcessId;

    /// <summary>
    /// A press in a standard dialog (<c>#32770</c>) in front of another process (<see cref="DialogHit"/>): read in the
    /// hook because a message box closes on the release, before the consumer looks the element up. Only window queries
    /// that send no message (rectangle, class, process, child under the point, control id and style, the text Windows
    /// keeps for the window); nothing for other windows (one rectangle and one class read), and the text only of a
    /// button (an edit control's text is its content).
    /// </summary>
    private static unsafe DialogPress HitDialog(nint fg, System.Drawing.Point pt)
    {
        var d = new DialogPress();
        if (fg == 0 || !PInvoke.GetWindowRect((HWND)fg, out var rc) || pt.X < rc.left || pt.X >= rc.right || pt.Y < rc.top || pt.Y >= rc.bottom) return d;
        Span<char> cls = stackalloc char[16];
        if (!cls[..PInvoke.GetClassName((HWND)fg, cls)].SequenceEqual("#32770")) return d;
        uint pid = 0;
        PInvoke.GetWindowThreadProcessId((HWND)fg, &pid);
        if (pid == 0 || pid == OwnPid) return d;
        var client = pt;
        if (!PInvoke.ScreenToClient((HWND)fg, ref client)) return d;
        d.Dialog = fg;
        d.Pid = (int)pid;
        var child = (nint)PInvoke.ChildWindowFromPointEx((HWND)fg, client, CWP_FLAGS.CWP_SKIPINVISIBLE | CWP_FLAGS.CWP_SKIPTRANSPARENT);
        if (child == 0 || child == fg) return d;
        d.Control = child;
        d.ControlId = PInvoke.GetDlgCtrlID((HWND)child);
        d.ControlStyle = PInvoke.GetWindowLong((HWND)child, WINDOW_LONG_PTR_INDEX.GWL_STYLE);
        Span<char> childCls = stackalloc char[16];
        d.Button = childCls[..PInvoke.GetClassName((HWND)child, childCls)].Equals("Button", StringComparison.OrdinalIgnoreCase);
        if (d.Button)
        {
            Span<char> text = d.Text;
            d.TextLength = Math.Clamp(PInvoke.InternalGetWindowText((HWND)child, text), 0, PressTextLength - 1);
        }
        return d;
    }

    /// <summary>The modifiers down at this moment (8 GetAsyncKeyState calls: cheap, no allocation). In a low-level hook
    /// the state already includes earlier key events, not the one being reported.</summary>
    private static Modifiers ModifiersNow()
    {
        var m = Modifiers.None;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_LCONTROL) < 0) m |= Modifiers.LCtrl;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_RCONTROL) < 0) m |= Modifiers.RCtrl;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_LMENU) < 0) m |= Modifiers.LAlt;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_RMENU) < 0) m |= Modifiers.RAlt;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_LSHIFT) < 0) m |= Modifiers.LShift;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_RSHIFT) < 0) m |= Modifiers.RShift;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_LWIN) < 0) m |= Modifiers.LWin;
        if (PInvoke.GetAsyncKeyState(KeyClassifier.VK_RWIN) < 0) m |= Modifiers.RWin;
        return m;
    }

    /// <summary>How late the system delivered the input to the hook (GetTickCount steps of 15.6 ms): a stalled hook
    /// thread delays every keystroke of the desktop (up to LowLevelHooksTimeout), which this would show.</summary>
    private void Delivery(uint osTime)
    {
        long ms = unchecked((int)(PInvoke.GetTickCount() - osTime));
        if (ms > Interlocked.Read(ref _deliveryMaxMs)) Interlocked.Exchange(ref _deliveryMaxMs, ms);
        if (ms >= 100) Interlocked.Increment(ref _deliveryLate);
    }

    private long _deliveryMaxMs, _deliveryLate;

    private void Measure(long t0)
    {
        long ticks = Stopwatch.GetTimestamp() - t0;
        long us = ticks * 1_000_000 / Stopwatch.Frequency;
        Interlocked.Increment(ref _hookCalls);
        Interlocked.Add(ref _hookTotalUs, us);
        if (us > Interlocked.Read(ref _hookMaxUs)) Interlocked.Exchange(ref _hookMaxUs, us);
    }

    // ------------------------------------------------------------------ consumer thread: classify, attribute, write

    /// <summary>Key-down / button-down time: the Stopwatch stamp taken in the hook callback, which runs before the target
    /// application receives the message, so the input is never later than its effects.</summary>
    private DateTimeOffset StampTime(long stamp) => WallClock(context.Clock(), Stopwatch.GetTimestamp(), stamp);

    private void Consume(ChannelWriter<RawEvent> output, UiaWorker worker, CancellationToken stop)
    {
        var keys = new KeyClassifier();
        long resets = context.InputResets;

        var slicer = new KeySlicer<KeyContext>();
        var clicks = new ClickClassifier(Win.DoubleClickTime(), Win.Metric(SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK), Win.Metric(SYSTEM_METRICS_INDEX.SM_CYDOUBLECLK));
        var deferred = new Queue<(DateTimeOffset t, KeyFact fact, KeyContext ctx, long clipSeq)>();
        long lastStats = Environment.TickCount64;
        void Write(RawEvent? e)
        {
            if (e == null) return;
            Interlocked.Increment(ref _emitted);
            Health.LastEventAt = e.Time;
            output.TryWrite(e);
        }
        void Flush(bool all)
        {
            var now = context.Clock();
            while (deferred.TryPeek(out var d) && (all || now - d.t >= KeyAttributionDelay))
            {
                deferred.Dequeue();
                Write(KeyEvent(d.fact.Verb!, d.t, d.ctx, d.fact.Keys, 1, d.clipSeq));
            }
        }
        while (true)
        {
            bool stopping = stop.WaitHandle.WaitOne(15);
            while (_queue.TryDequeue(out var r))
            {
                Interlocked.Decrement(ref _queued);
                try
                {
                    var t = StampTime(r.Stamp);
                    context.InputSeen(t);
                    if (r.Mouse)
                    {
                        Write(Slice(slicer.Interrupt()));
                        var button = r.Message == WM_LBUTTONDOWN ? ClickClassifier.Button.Left : r.Message == WM_RBUTTONDOWN ? ClickClassifier.Button.Right : ClickClassifier.Button.Middle;
                        if (r.Message == WM_LBUTTONUP) { CaptureUp(r.InOverlay, r.X, r.Y, t); continue; }
                        if (r.Message == WM_LBUTTONDOWN) CaptureDown(r.InOverlay, r.X, r.Y, t);
                        if (clicks.Classify(button, t, r.X, r.Y) is { } verb)
                            foreach (var e in MenuClick(verb, t, r.X, r.Y, r.ClipSeq, r.Foreground) ?? Click(verb, t, r.X, r.Y, r.ClipSeq, worker, DialogTitled(r.Dialog))) Write(e);
                        continue;
                    }
                    bool down = r.Message is WM_KEYDOWN or WM_SYSKEYDOWN;
                    if (!down && r.Message is not (WM_KEYUP or WM_SYSKEYUP)) continue;
                    if (context.InputResets != resets) { resets = context.InputResets; keys.Reset(); }
                    var fact = keys.OnKey(r.Vk, down, r.Mods, r.Extended, (vk, mods) => Win.TypesCharacter(r.Foreground, vk, mods)); // the key code goes no further than this
                    if (fact.Kind == KeyKind.None) continue;
                    var ctx = Capture(r.Foreground != 0 ? r.Foreground : Win.Foreground());
                    if (fact.Kind == KeyKind.Typing) Write(Slice(slicer.Key(t, ctx)));
                    else
                    {
                        Write(Slice(slicer.Interrupt()));
                        if (fact.Kind is KeyKind.Copy or KeyKind.Cut) context.CopyInputSeen();
                        CaptureKey(fact.Keys, ctx, t);
                        // Enter in a desktop AI app's composer: a prompt candidate, read now (the composer is emptied
                        // right after a send) and confirmed later
                        if (fact.Keys == "Enter" && ctx.App is { } ai && ToolCatalog.IsAiChatApp(ai.Exe) && context.Allowed(ai.Exe)
                            && context.Refs.FocusAt(t) is { } focus && focus.Pid == ai.Pid
                            && AiAppAdapters.IsComposer(ai.Exe, focus.Subject.ControlType, focus.Subject.AutomationId, focus.Subject.ClassName))
                            PromptCandidate(ctx, t, worker);
                        deferred.Enqueue((t, fact, ctx, r.ClipSeq));
                    }
                }
                catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
            }
            Flush(stopping);
            OverlayTick();
            MenuTick();
            foreach (var p in ConfirmPrompts(worker)) Write(p);
            CaptureElement(worker);
            Write(Slice(stopping ? slicer.Interrupt() : slicer.Tick(context.Clock())));
            if (Environment.TickCount64 - lastStats > 10_000) { lastStats = Environment.TickCount64; Health.Detail = Stats(worker); }
            if (stopping) break;
        }
    }

    private RawEvent? Slice(KeySlicer<KeyContext>.Slice? s) => s == null ? null : KeyEvent("key", s.Start, s.Target, null, s.Count);

    private KeyContext Capture(nint fg)
    {
        if (fg == 0) return new KeyContext(0, 0, null, null);
        int pid = Win.Pid(fg);
        return pid == 0 ? new KeyContext(fg, 0, null, null) : new KeyContext(fg, pid, Processes.App(pid, fg), WindowSubject(fg));
    }

    /// <summary>A keyboard fact, attributed to the element that had the focus when the key was pressed (the focus
    /// history at <paramref name="t"/>, not the focus now: the key may have opened a dialog that took the focus).</summary>
    private RawEvent? KeyEvent(string verb, DateTimeOffset t, KeyContext ctx, string? keys, int count, long clipSeq = 0)
    {
        if (Attribute(ctx, context.Refs.FocusAt(t)) is not var (app, subject)) return null;
        if (!context.Observes(app.Pid, app.Exe)) return null;
        var payload = verb is "copy" or "cut" or "paste"
            ? ClipboardInput(verb, app, ctx.Foreground, clipSeq, null, keys)
            : DesktopEvents.InputPayload(keys);
        return new RawEvent(SourceNames.Input, t, verb, subject) { App = app, Payload = payload, Count = count };
    }

    /// <summary>The payload of a copy / cut / paste (docs/event-schema.md#lineage-fields): the clipboard number read in
    /// the hook, how it was given, the Excel range (Excel's selection), the AI turn of a copy in a desktop AI app. A paste
    /// of an image into a desktop AI app is remembered for its next prompt.</summary>
    private System.Text.Json.Nodes.JsonObject ClipboardInput(string verb, RawApp app, long window, long clipSeq, string? via, string? keys = null)
    {
        if (clipSeq != 0) clipSeq = context.Lineage.Canonical(clipSeq); // a delayed render's new number stands for the recorded one
        var range = Path.GetFileName(app.Exe).Equals("EXCEL.EXE", StringComparison.OrdinalIgnoreCase) ? ExcelSelections.Of(app.Pid) : null;
        string? aiTurn = null;
        if (ToolCatalog.IsAiChatApp(app.Exe))
        {
            if (verb is "copy" or "cut") aiTurn = context.AiApps.LastTurn(window);
            else if (clipSeq != 0) context.AiApps.Pasted(window, clipSeq, context.Lineage.IsBitmap(clipSeq) == true);
        }
        return DesktopEvents.InputPayload(keys, clipSeq != 0 ? clipSeq : null, via, aiTurn, range);
    }

    private RawSubject WindowSubject(nint top)
    {
        var cls = Win.ClassName(top);
        var r = context.Refs.TopLevel(top, cls);
        var title = Win.Text(top);
        return new RawSubject(r[0] == 'd' ? "Dialog" : "Window") { Ref = r, Name = title.Length > 0 ? title : null, ClassName = cls };
    }

    /// <summary>The focused element at key time if it belongs to the foreground process.</summary>
    internal static RawSubject? KeySubject(FocusFact? focusAtKeyTime, int foregroundPid) =>
        focusAtKeyTime != null && focusAtKeyTime.Pid == foregroundPid ? focusAtKeyTime.Subject : null;

    /// <summary>A click, and — when the clicked element is a Paste / Copy / Cut command (menu item, ribbon or toolbar
    /// button, an AI answer's Copy button) — the paste / copy / cut it gives (<c>via: command</c>, right after the click,
    /// so effects such as Excel's SheetChange are attributed to it). A click on a desktop AI app's Send button also
    /// sends a prompt.</summary>
    private IEnumerable<RawEvent> Click(string verb, DateTimeOffset t, int x, int y, long clipSeq, UiaWorker worker, DialogHit? dialog = null)
    {
        if (ClickOnly(verb, t, x, y, worker, out var res, out var top, dialog) is not { } click) yield break;
        yield return click;
        if (verb != "click" || res == null || click.App is not { } app) yield break;
        if (ClipboardCommands.Classify(res.Info.Name, res.Info.ControlTypeId) is { } command)
        {
            if (command is "copy" or "cut") context.CopyInputSeen();
            yield return new RawEvent(SourceNames.Input, t + TimeSpan.FromTicks(1), command, click.Subject)
            {
                App = app,
                AlsoFrom = [SourceNames.Uia],
                Payload = ClipboardInput(command, app, top, clipSeq, "command"),
            };
        }
        else if (ToolCatalog.IsAiChatApp(app.Exe) && AiAppTurns.IsSendButton(res.Info.Name, res.Info.ControlTypeId))
            PromptCandidate(new KeyContext(top, app.Pid, app, null), t + TimeSpan.FromTicks(1), worker); // only a Send click reads the composer
    }

    private RawEvent? ClickOnly(string verb, DateTimeOffset t, int x, int y, UiaWorker worker, out Resolved? res, out long topLevel, DialogHit? dialog = null)
    {
        res = null;
        topLevel = 0;
        if (context.IsPaused) return null; // paused: no element lookup (the event would be discarded anyway)
        nint top = Win.Root(Win.FromPoint(x, y));
        // the press went to a message box that has closed since (on the release), or to a dialog that has opened another
        // dialog over the point since: the button seen under the press
        if (dialog != null && DialogClicks.Applies(dialog, top, PInvoke.IsWindowVisible((HWND)(nint)dialog.Dialog), top != 0 && Win.Owner(top) == (nint)dialog.Dialog))
        {
            topLevel = (nint)dialog!.Dialog;
            return DialogClick(verb, t, dialog);
        }
        topLevel = top;
        if (top == 0) return null;
        int pid = Win.Pid(top);
        var exe = Processes.Exe(pid);
        if (!context.Observes(pid, exe)) return null;
        var app = Processes.App(pid, top);
        string? partial = null;
        if (context.Ping.IsSlow(pid, context.Clock())) partial = "target_slow";
        else if (!worker.TryRun(c => Resolve.FromPoint(c, x, y, top, context), out res, out var err)) partial = err;
        // the dialog is still under the point but closing: UI Automation no longer sees its button (it found the window
        // underneath, or nothing) — the button seen under the press
        if (DialogClicks.Contradicts(dialog, top, res?.Info))
        {
            res = null;
            return DialogClick(verb, t, dialog!);
        }
        var topClass = Win.ClassName(top);
        var topRef = context.Refs.TopLevel(top, topClass);
        RawSubject subject;
        System.Text.Json.Nodes.JsonObject? target = null, uniqueness = null;
        if (res != null && res.Info.Pid == pid)
        {
            subject = DesktopEvents.ElementSubject(res.Info, context.Refs, topRef, exe, topClass, app?.Title) with { AncestorRefs = [.. res.Inner, .. res.Ancestors] };
            context.Refs.NoteTopLevel(subject.Ref!, top);
            target = TargetFacts.Of(res.Info);
            (uniqueness, var countPartial) = CountUniqueness(res, subject, pid, top, exe!);
            partial ??= countPartial;
            if (context.Refs.PathOf(subject.Ref!) is { } indexed) subject = subject with { Path = indexed }; // sibling indexes learned while counting
        }
        else subject = WindowSubject(top);
        return new RawEvent(SourceNames.Input, t, verb, subject)
        {
            App = app == null ? null : app with { Tech = AppTechMap.Classify(topClass, res?.Info.FrameworkId) },
            AlsoFrom = res != null ? [SourceNames.Uia] : [],
            PartialReason = partial,
            Payload = ReplayFacts.WithFacts(DesktopEvents.InputPayload(null), uniqueness, target),
        };
    }

    /// <summary>The hook's dialog press with the dialog's title: the one its <c>dialog_open</c> was written with (the
    /// window may be gone), else its window text now.</summary>
    private DialogHit? DialogTitled(in DialogPress press)
    {
        if (press.Dialog == 0 || !context.Allowed(Processes.Exe(press.Pid))) return null;
        var r = context.Refs.RecentTopLevel(press.Dialog);
        var title = r != null ? context.Refs.DialogOpenInfo(r)?.title : null;
        if (string.IsNullOrEmpty(title) && Win.IsWindow((nint)press.Dialog)) title = Win.Text((nint)press.Dialog);
        return press.ToHit(title);
    }

    /// <summary>A click in a standard dialog that closed before it was attributed, from what the hook saw under the press
    /// (<see cref="DialogHit"/>): the button as an element of the dialog (the ref UI Automation gave it when it was
    /// seen, e.g. focused), else the dialog itself. No <c>uniqueness</c> / <c>target</c> (there is no live element).</summary>
    private RawEvent? DialogClick(string verb, DateTimeOffset t, DialogHit hit)
    {
        var exe = Processes.Exe(hit.Pid);
        if (exe == null || !context.Allowed(exe)) return null;
        string? title = string.IsNullOrEmpty(hit.Title) ? null : hit.Title;
        var topRef = context.Refs.RecentTopLevel(hit.Dialog) ?? (Win.IsWindow((nint)hit.Dialog) ? context.Refs.TopLevel(hit.Dialog, dialog: true) : null);
        RawSubject subject;
        if (DialogClicks.Element(hit) is { } info)
        {
            info.RuntimeId = context.Refs.RuntimeIdOf(hit.Pid, hit.Control);
            subject = DesktopEvents.ElementSubject(info, context.Refs, topRef, exe, "#32770", title);
        }
        else subject = new RawSubject("Dialog") { Ref = topRef, Name = title, ClassName = "#32770" };
        return new RawEvent(SourceNames.Input, t, verb, subject)
        {
            App = new RawApp(hit.Pid, exe, title, AppTechMap.Classify("#32770")),
            Payload = DesktopEvents.InputPayload(null),
        };
    }

    /// <summary>Applications whose in-process UI Automation providers are known to be heavy: their walk reads fewer
    /// elements (a small container only).</summary>
    internal static readonly IReadOnlySet<string> HeavyProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "WINWORD.EXE", "devenv.exe", "POWERPNT.EXE", "OUTLOOK.EXE" };

    /// <summary>
    /// W1 <c>uniqueness</c> of a clicked element (docs/event-schema.md#replay-facts): a bounded walk around the element
    /// (<see cref="ScopeCounter"/>) on its own worker with a short timeout. Not counted: when turned off; in browsers
    /// (the page counts web content itself; browser UI is not counted); for a slow application or one where counting
    /// timed out within the backoff; while an earlier count is still stuck in a provider (requests are dropped, threads
    /// never pile up). On a timeout the click carries no <c>uniqueness</c> and <c>partialReason</c> =
    /// <c>uniqueness_timeout</c>. The name is counted only when it is the name the record keeps (redaction leaves it
    /// as it is).
    /// </summary>
    private (System.Text.Json.Nodes.JsonObject? counts, string? partial) CountUniqueness(Resolved res, RawSubject subject, int pid, nint top, string exe)
    {
        var now = context.Clock();
        if (!_opt.CountUniqueness || res.Live is not Interop.UIAutomationClient.IUIAutomationElement live || subject.Ref is not { } r) return (null, null);
        if (ValuePolicy.IsBrowser(exe) || !context.MayCount(pid, now) || context.Ping.IsSlow(pid, now)) return (null, null);
        var counter = _counter ??= new UiaWorker("uniqueness", _opt.UniquenessTimeout);
        if (counter.Stuck) return (null, null);
        var path = context.Refs.Describe(r)?.Path;
        var info = res.Info;
        var name = ReplayFacts.KeptName(subject.Name);
        int max = HeavyProviders.Contains(Path.GetFileName(exe)) ? _opt.UniquenessMaxNodes / 3 : _opt.UniquenessMaxNodes;
        if (!counter.TryRun(c => Uia.Uniqueness(c, live, info, name, top, path, max), out var u, out var err, _opt.UniquenessTimeout))
        {
            if (err == "uia_timeout") context.CountTimedOut(pid, now);
            return (null, err == "uia_timeout" ? "uniqueness_timeout" : null);
        }
        if (u == null) return (null, null); // too big even for the parent's subtree, or the window was not reached
        if (u.IndexedPath != null) context.Refs.SetPath(r, u.IndexedPath, context.Refs.WebRootOf(r));
        return (ReplayFacts.Uniqueness(u.AutomationId, u.Name, u.Path, u.Scope), null);
    }

    private UiaWorker? _counter;

    // ------------------------------------------------------------------ screen captures (docs/lineage.md#screen-captures)

    private List<TopWindow>? _zOrder;
    private bool _centreTried = true;

    /// <summary>The foreground window, checked once per consumer tick and classified only when it changed: is it a
    /// capture tool's region overlay? Publishes the overlay handle for the hook; cancels a capture whose overlay closed
    /// without its image.</summary>
    private void OverlayTick()
    {
        var now = context.Clock();
        nint fg = Win.Foreground();
        if (fg != _lastForeground)
        {
            _lastForeground = fg;
            bool overlay = false;
            string? exe = null;
            if (context.Options.ObserveCaptures && !context.IsPaused && fg != 0)
            {
                exe = Processes.Exe(Win.Pid(fg));
                if (ToolCatalog.IsCaptureOverlay(exe) && CaptureOs.Bounds(fg) is { } bounds)
                    overlay = CaptureArming.IsOverlay(exe, (Win.ExStyle(fg) & 0x8) != 0 /* WS_EX_TOPMOST */, bounds, CaptureOs.PrimaryScreen(), CaptureOs.VirtualScreen(), CaptureOs.MonitorOf(fg));
            }
            // an overlay that comes to the front under a held button (the classic Snipping Tool) takes over that press
            if (_arming.Foreground(fg, overlay, exe == null ? null : Path.GetFileName(exe.Replace('\\', '/')), now, overlay && Volatile.Read(ref _leftDown) == 1))
                _zOrder = CaptureOs.ZOrder(new HashSet<int> { Win.Pid(fg), Environment.ProcessId });
        }
        _arming.Tick(now);
        if (_arming.AdoptHeldPress(fg, now, Volatile.Read(ref _leftDown) == 1)) // a press the toolbar caught in a flicker
            _zOrder = CaptureOs.ZOrder(new HashSet<int> { Win.Pid(fg), Environment.ProcessId });
        if (_arming.OverlayClosedLongAgo(now) && context.Lineage.Capture is { } p && p.Tool != ClipboardLineage.PrintScreenOwner && p.Time < now - CaptureArming.CloseGrace)
            context.Lineage.CancelCapture();
        if (_arming.OverlayHwnd == 0 && !_arming.PressPending) _zOrder = null; // a press in the overlay keeps its windows until the release
        Interlocked.Exchange(ref _overlayHwnd, _arming.OverlayHwnd);
    }

    /// <summary>A left press the hook saw in the overlay: the region's first corner, and the windows in z-order now
    /// (the overlay and truestep-record excluded).</summary>
    private void CaptureDown(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        if (!_arming.Down(inOverlay, x, y, t)) { _zOrder = null; return; }
        int overlayPid = Win.Pid((nint)_arming.OverlayHwnd);
        _zOrder = CaptureOs.ZOrder(new HashSet<int> { overlayPid, Environment.ProcessId });
    }

    /// <summary>The release in the overlay: a drag is a region, a click a window (the one under the point). A release
    /// outside the overlay, or without its press, gives nothing.</summary>
    private void CaptureUp(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        var tool = _arming.PressTool ?? _arming.OverlayExe;
        var rect = _arming.Up(inOverlay, x, y, t);
        var z = _zOrder;
        _zOrder = null;
        if (rect is not { } rr || z == null || tool == null) return;
        bool drag = CaptureRegion.IsDrag(rr);
        var region = drag ? rr : z.FirstOrDefault(w => w.Rect.Contains(x, y))?.Rect;
        var hits = region is { } r ? CaptureRegion.Select(z, r) : [];
        context.Lineage.StartCapture(new PendingCapture(t, tool, drag ? "region" : region != null ? "window" : "unknown", region,
            hits.Select(h => CapturedEntry(h.Window)).ToList()));
        _centreTried = !drag;
    }

    /// <summary>A window under a capture as recorded: exe, ref and title for applications that are recorded, the
    /// marker for the others (never-recorded applications, password managers).</summary>
    private System.Text.Json.Nodes.JsonObject CapturedEntry(TopWindow w)
    {
        bool recorded = context.Allowed(w.Exe);
        return CaptureRegion.CapturedEntry(recorded, w.Exe, recorded ? context.Refs.TopLevel(w.Hwnd, Win.ClassName((nint)w.Hwnd)) : null, recorded ? (ToolCatalog.Of(w.Exe) is { Role: "ai_chat" } ai ? ai.Name : w.Title) : null, null); // an AI app's title is its conversation
    }

    /// <summary>Capture keys: PrintScreen (full screen), Alt+PrintScreen (the window in front), Win+PrintScreen, and
    /// Win+Shift+S (the snipping overlay, which then gives the region). Win+V opens the clipboard history.</summary>
    private void CaptureKey(string? keys, KeyContext ctx, DateTimeOffset t)
    {
        if (keys == null || !context.Options.ObserveCaptures || context.IsPaused) return;
        if (keys == "Win+V") { context.Lineage.HistoryOpened(t); return; }
        if (keys == "Escape" && context.Lineage.Capture != null) { context.Lineage.CancelCapture(); return; } // the capture was abandoned
        string? mode = keys switch
        {
            "PrintScreen" or "Win+PrintScreen" or "Ctrl+PrintScreen" or "Shift+PrintScreen" => "fullscreen",
            "Alt+PrintScreen" => "window",
            "Shift+Win+S" => "unknown",
            _ => null,
        };
        if (mode == null) return;
        var captured = new List<System.Text.Json.Nodes.JsonObject>();
        CaptureRect? rect = null;
        if (mode != "unknown" && ctx.Foreground != 0)
        {
            var bounds = CaptureOs.Bounds((nint)ctx.Foreground);
            captured.Add(CapturedEntry(new TopWindow(ctx.Foreground, ctx.Pid, ctx.App?.Exe, Win.Text((nint)ctx.Foreground), bounds ?? default)));
            if (mode == "window") rect = bounds;
        }
        context.Lineage.StartCapture(new PendingCapture(t, mode == "unknown" ? "ScreenClippingHost.exe" : "PrintScreen", mode, rect, captured));
        _centreTried = true;
    }

    /// <summary>Once the overlay is gone: the UI Automation element at the region's centre, when its application is
    /// recorded and answers a ping (never while the overlay covers it).</summary>
    private void CaptureElement(UiaWorker worker)
    {
        if (_centreTried) return;
        var c = context.Lineage.Capture;
        if (c?.Rect is not { } r) { _centreTried = true; return; }
        if (ToolCatalog.IsCaptureOverlay(Processes.Exe(Win.Pid(Win.Foreground())))) return; // still in front
        _centreTried = true;
        if (context.Clock() - c.Time > TimeSpan.FromSeconds(5)) return;
        var (cx, cy) = CaptureRegion.Centre(r);
        nint top = Win.Root(Win.FromPoint(cx, cy));
        if (top == 0) return;
        int pid = Win.Pid(top);
        var exe = Processes.Exe(pid);
        if (!context.Observes(pid, exe) || context.Ping.IsSlow(pid, context.Clock()) || !Win.Ping(top, 200)) return;
        if (!worker.TryRun(w => Resolve.FromPoint(w, cx, cy, top, context), out var res, out _) || res == null || res.Info.Pid != pid) return;
        var topClass = Win.ClassName(top);
        var topRef = context.Refs.TopLevel(top, topClass);
        var subject = DesktopEvents.ElementSubject(res.Info, context.Refs, topRef, exe, topClass, Win.Text(top));
        context.Lineage.UpdateCapture(p => p with
        {
            ElementRef = subject.Ref,
            Captured = p.Captured.Select(e => (string?)e["windowRef"] == topRef && subject.Ref != null
                ? CaptureRegion.CapturedEntry(true, (string?)e["exe"], topRef, (string?)e["title"], subject.Ref) : e).ToList(),
        });
    }

    // ------------------------------------------------------------------ desktop AI apps (docs/lineage.md#desktop-ai-apps)

    private readonly PromptConfirmations _prompts = new();

    /// <summary>A prompt candidate in a desktop AI app (Enter in its composer, or a click on its Send button): the
    /// composer is read once, now, to classify and hash it; the prompt is written only once it is confirmed (the
    /// composer emptied, <see cref="ConfirmPrompts"/>), with the time of the Enter / click. Never while paused.</summary>
    private void PromptCandidate(KeyContext ctx, DateTimeOffset t, UiaWorker worker)
    {
        if (ctx.App is not { } app || context.IsPaused || ctx.Foreground == 0) return;
        var exe = Path.GetFileName(app.Exe.Replace('\\', '/'));
        if (context.Options.ValueDenyApps.Contains(exe) || context.Ping.IsSlow(app.Pid, context.Clock())) return;
        if (!worker.TryRun(c => ComposerRead(c, app.Pid, exe), out var read, out _) || read is not { } r) return; // not the composer
        // an empty composer sends nothing — unless images were pasted (an image-only prompt)
        if (string.IsNullOrWhiteSpace(r.text) && !context.AiApps.HasImages(ctx.Foreground)) return;
        _prompts.Add(new PromptCandidate(t, ctx.Foreground, app, Win.Text((nint)ctx.Foreground), r.text, r.id, context.Options.TemporaryValues?.Invoke() == true));
    }

    /// <summary>Checks the due prompt candidates (300 ms – 1.2 s after the Enter / click): sent when the composer is now
    /// empty (only its emptiness is used; the value read is dropped at once). A confirmed candidate becomes the
    /// <c>ai_prompt</c> (and only then counts as a turn and takes the pasted images); an unconfirmed one (an IME commit,
    /// a line break, a refused send) gives nothing.</summary>
    private IEnumerable<RawEvent> ConfirmPrompts(UiaWorker worker)
    {
        var now = context.Clock();
        foreach (var c in _prompts.Due(now))
        {
            bool? empty = null;
            // a slow or hung app is not asked (the check is unknown; the second one may still confirm)
            if (!context.IsPaused && !context.Ping.IsSlow(c.App.Pid, now) && Win.Ping((nint)c.Hwnd, 200)
                && worker.TryRun(w => ComposerEmpty(w, c.App.Pid, Path.GetFileName(c.App.Exe.Replace('\\', '/')), c.ComposerId), out var e, out _)) empty = e;
            if (!_prompts.Resolve(c, empty, now)) continue;
            var (subject, payload) = context.AiApps.Prompt(c.App.Exe, c.Hwnd, c.Title, c.Text, c.KeepText);
            yield return new RawEvent(SourceNames.Input, c.Time, "ai_prompt", subject with { TopLevelRef = context.Refs.TopLevel(c.Hwnd, Win.ClassName((nint)c.Hwnd)) })
            {
                App = c.App,
                AlsoFrom = [SourceNames.Uia],
                Payload = payload,
            };
        }
    }

    /// <summary>The composer's text and runtime id, when the focused element is the app's composer (its adapter), an
    /// editable, non-password element of <paramref name="pid"/>; else null.</summary>
    private static (string? text, string? id)? ComposerRead(UiaWorker.Ctx c, int pid, string exe)
    {
        var e = c.Auto.GetFocusedElementBuildCache(c.Cache);
        if (e == null) return null;
        var info = Uia.Extract(e);
        if (info.Pid != pid || info.IsPassword || !info.HasValue) return null;
        if (!AiAppAdapters.IsComposer(exe, info.ControlTypeId != 0 ? UiaIds.ControlTypeName(info.ControlTypeId) : null, info.AutomationId, info.ClassName)) return null;
        return (e.GetCurrentPropertyValue(UiaIds.ValueValue) as string, info.RuntimeId);
    }

    /// <summary>Whether the composer (the same element, when its runtime id is known) is empty now; null = it is not
    /// the focused element (unknown). Only the emptiness leaves this method.</summary>
    private static bool? ComposerEmpty(UiaWorker.Ctx c, int pid, string exe, string? composerId)
    {
        var read = ComposerRead(c, pid, exe);
        if (read is not { } r || (composerId != null && r.id != null && r.id != composerId)) return null;
        return string.IsNullOrWhiteSpace(r.text);
    }
}
