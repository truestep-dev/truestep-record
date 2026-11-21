using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop.Os;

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
/// </summary>
public sealed class InputSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.Input;
    public SourceHealth Health { get; } = new();

    private const uint WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105,
        WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;

    /// <summary>What a hook callback captures: the message, the key code or pointer position, and the OS time. Nothing
    /// else happens in the callback; the key code is classified (and dropped for typing) on the consumer thread.</summary>
    /// <remarks><c>Stamp</c> is a Stopwatch timestamp taken in the callback: the OS times in the hook structs come from
    /// GetTickCount (15.6 ms steps), too coarse to order a key before the dialog_close it caused a few ms later.</remarks>
    internal readonly record struct RawInput(bool Mouse, uint Message, int Vk, int X, int Y, long Stamp, nint Foreground = 0, bool Extended = false, Modifiers Mods = Modifiers.None);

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
        var consumer = new Thread(() => Consume(output, worker, stop.Token)) { IsBackground = true, Name = "wintrail-input-consumer" };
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
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN) // movement, wheel, button-up: untouched
            {
                long t0 = Stopwatch.GetTimestamp();
                var s = (MSLLHOOKSTRUCT*)(nint)lParam;
                Enqueue(new RawInput(true, msg, 0, s->pt.X, s->pt.Y, t0));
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
            Enqueue(new RawInput(false, (uint)(nuint)wParam, (int)s->vkCode, 0, 0, t0, PInvoke.GetForegroundWindow(),
                ((uint)s->flags & 0x01) != 0 /* LLKHF_EXTENDED */, ModifiersNow()));
            Delivery(s->time);
            Measure(t0);
        }
        return PInvoke.CallNextHookEx(_keyHook, code, wParam, lParam);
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
        var deferred = new Queue<(DateTimeOffset t, KeyFact fact, KeyContext ctx)>();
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
                Write(KeyEvent(d.fact.Verb!, d.t, d.ctx, d.fact.Keys, 1));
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
                        if (clicks.Classify(button, t, r.X, r.Y) is { } verb) Write(Click(verb, t, r.X, r.Y, worker));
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
                        deferred.Enqueue((t, fact, ctx));
                    }
                }
                catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
            }
            Flush(stopping);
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
    private RawEvent? KeyEvent(string verb, DateTimeOffset t, KeyContext ctx, string? keys, int count)
    {
        if (Attribute(ctx, context.Refs.FocusAt(t)) is not var (app, subject)) return null;
        if (!context.Allowed(app.Exe)) return null;
        return new RawEvent(SourceNames.Input, t, verb, subject) { App = app, Payload = DesktopEvents.InputPayload(keys), Count = count };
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

    private RawEvent? Click(string verb, DateTimeOffset t, int x, int y, UiaWorker worker)
    {
        if (context.IsPaused) return null; // paused: no element lookup (the event would be discarded anyway)
        nint top = Win.Root(Win.FromPoint(x, y));
        if (top == 0) return null;
        int pid = Win.Pid(top);
        var exe = Processes.Exe(pid);
        if (!context.Allowed(exe)) return null;
        var app = Processes.App(pid, top);
        string? partial = null;
        Resolved? res = null;
        if (context.Ping.IsSlow(pid, context.Clock())) partial = "target_slow";
        else if (!worker.TryRun(c => Resolve.FromPoint(c, x, y, top, context), out res, out var err)) partial = err;
        var topClass = Win.ClassName(top);
        var topRef = context.Refs.TopLevel(top, topClass);
        RawSubject subject;
        if (res != null && res.Info.Pid == pid)
        {
            subject = DesktopEvents.ElementSubject(res.Info, context.Refs, topRef, exe, topClass, app?.Title) with { AncestorRefs = [.. res.Inner, .. res.Ancestors] };
            context.Refs.NoteTopLevel(subject.Ref!, top);
        }
        else subject = WindowSubject(top);
        return new RawEvent(SourceNames.Input, t, verb, subject)
        {
            App = app == null ? null : app with { Tech = AppTechMap.Classify(topClass, res?.Info.FrameworkId) },
            AlsoFrom = res != null ? [SourceNames.Uia] : [],
            PartialReason = partial,
            Payload = DesktopEvents.InputPayload(null),
        };
    }
}
