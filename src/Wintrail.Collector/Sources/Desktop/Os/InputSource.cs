using System.Diagnostics;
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
/// The hook callbacks only classify (table lookups) and enqueue; resolution happens on a consumer thread.
/// </summary>
public sealed class InputSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.Input;
    public SourceHealth Health { get; } = new();

    private const uint WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105,
        WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204, WM_MBUTTONDOWN = 0x0207;

    private readonly record struct Fact(bool Mouse, ClickClassifier.Button Button, int X, int Y, KeyFact Key, DateTimeOffset T);

    private readonly Channel<Fact> _facts = Channel.CreateBounded<Fact>(new BoundedChannelOptions(10_000)
        { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly KeyClassifier _keys = new(); // hook thread only
    private HOOKPROC? _mouseProc, _keyProc;
    private HHOOK _mouseHook, _keyHook;
    private long _hookCalls, _hookTotalUs, _hookMaxUs, _dropped, _emitted;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        using var worker = new UiaWorker("click", _opt.ClickUiaTimeout);
        var consumer = new Thread(() => Consume(output, worker)) { IsBackground = true, Name = "wintrail-input-consumer" };
        consumer.Start();
        var loop = new MessageLoop("input-hooks", ThreadPriority.AboveNormal);
        try
        {
            await loop.RunAsync(_ =>
            {
                _mouseProc = MouseProc;
                _keyProc = KeyProc;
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
            _facts.Writer.TryComplete();
            consumer.Join(TimeSpan.FromSeconds(3));
            Health.Detail = Stats(worker);
        }
    }

    private string Stats(UiaWorker w)
    {
        long n = Interlocked.Read(ref _hookCalls);
        return $"events={Interlocked.Read(ref _emitted)} dropped={Interlocked.Read(ref _dropped)} " +
               $"hook{{avgUs={(n == 0 ? 0 : Interlocked.Read(ref _hookTotalUs) / n)} maxUs={Interlocked.Read(ref _hookMaxUs)}}} uia{{{w.Stats()}}}";
    }

    // ------------------------------------------------------------------ hook callbacks: classify, enqueue, return

    private DateTimeOffset HookTime(uint msTime) =>
        context.Clock().AddMilliseconds(-Math.Max(0, unchecked((int)(Win.TickCount() - msTime))));

    private unsafe LRESULT MouseProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0)
        {
            uint msg = (uint)(nuint)wParam;
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                long t0 = Stopwatch.GetTimestamp();
                var s = (MSLLHOOKSTRUCT*)(nint)lParam;
                var button = msg == WM_LBUTTONDOWN ? ClickClassifier.Button.Left : msg == WM_RBUTTONDOWN ? ClickClassifier.Button.Right : ClickClassifier.Button.Middle;
                if (!_facts.Writer.TryWrite(new Fact(true, button, s->pt.X, s->pt.Y, default, HookTime(s->time)))) Interlocked.Increment(ref _dropped);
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
            uint msg = (uint)(nuint)wParam;
            var s = (KBDLLHOOKSTRUCT*)(nint)lParam;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (down || msg is WM_KEYUP or WM_SYSKEYUP)
            {
                // the virtual-key code goes no further than this classification: a character key leaves only as "typing"
                var fact = _keys.OnKey((int)s->vkCode, down);
                if (fact.Kind != KeyKind.None && !_facts.Writer.TryWrite(new Fact(false, default, 0, 0, fact, HookTime(s->time))))
                    Interlocked.Increment(ref _dropped);
            }
            Measure(t0);
        }
        return PInvoke.CallNextHookEx(_keyHook, code, wParam, lParam);
    }

    private void Measure(long t0)
    {
        long us = (long)Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
        Interlocked.Increment(ref _hookCalls);
        Interlocked.Add(ref _hookTotalUs, us);
        if (us > Interlocked.Read(ref _hookMaxUs)) Interlocked.Exchange(ref _hookMaxUs, us);
    }

    // ------------------------------------------------------------------ consumer thread

    private void Consume(ChannelWriter<RawEvent> output, UiaWorker worker)
    {
        var slicer = new KeySlicer<long>();
        var clicks = new ClickClassifier(Win.DoubleClickTime(), Win.Metric(SYSTEM_METRICS_INDEX.SM_CXDOUBLECLK), Win.Metric(SYSTEM_METRICS_INDEX.SM_CYDOUBLECLK));
        var reader = _facts.Reader;
        long lastStats = Environment.TickCount64;
        void Write(RawEvent? e)
        {
            if (e == null) return;
            Interlocked.Increment(ref _emitted);
            Health.LastEventAt = e.Time;
            output.TryWrite(e);
        }
        while (true)
        {
            bool more;
            using (var tick = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
            {
                try { more = reader.WaitToReadAsync(tick.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { more = true; } // idle tick: close a due typing slice
            }
            if (!more) break;
            while (reader.TryRead(out var f))
            {
                try
                {
                    if (f.Mouse)
                    {
                        Write(Slice(slicer.Interrupt()));
                        if (clicks.Classify(f.Button, f.T, f.X, f.Y) is { } verb) Write(Click(verb, f, worker));
                    }
                    else if (f.Key.Kind == KeyKind.Typing)
                    {
                        long fg = Win.Foreground();
                        Write(Slice(slicer.Key(f.T, fg)));
                    }
                    else
                    {
                        Write(Slice(slicer.Interrupt()));
                        Write(KeyEvent(f.Key.Verb!, f.T, Win.Foreground(), f.Key.Keys, 1));
                    }
                }
                catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
            }
            Write(Slice(slicer.Tick(context.Clock())));
            if (Environment.TickCount64 - lastStats > 10_000) { lastStats = Environment.TickCount64; Health.Detail = Stats(worker); }
        }
        Write(Slice(slicer.Interrupt()));
    }

    private RawEvent? Slice(KeySlicer<long>.Slice? s) => s == null ? null : KeyEvent("key", s.Start, (nint)s.Target, null, s.Count);

    /// <summary>A keyboard fact, attributed to the focused element of the foreground application when known.</summary>
    private RawEvent? KeyEvent(string verb, DateTimeOffset t, nint fg, string? keys, int count)
    {
        if (fg == 0) return null;
        int pid = Win.Pid(fg);
        var exe = Processes.Exe(pid);
        if (!context.Allowed(exe)) return null;
        var app = Processes.App(pid, fg);
        var focus = context.Refs.Focus;
        var subject = focus != null && focus.Pid == pid ? focus.Subject : WindowSubject(fg);
        return new RawEvent(SourceNames.Input, t, verb, subject) { App = app, Payload = DesktopEvents.InputPayload(keys), Count = count };
    }

    private RawSubject WindowSubject(nint top)
    {
        bool dialog = context.Refs.IsDialog(top) || WinEventMap.IsDialogClass(Win.ClassName(top));
        var title = Win.Text(top);
        return new RawSubject(dialog ? "Dialog" : "Window") { Ref = context.Refs.TopLevel(top, dialog), Name = title.Length > 0 ? title : null, ClassName = Win.ClassName(top) };
    }

    private RawEvent? Click(string verb, Fact f, UiaWorker worker)
    {
        nint top = Win.Root(Win.FromPoint(f.X, f.Y));
        if (top == 0) return null;
        int pid = Win.Pid(top);
        var exe = Processes.Exe(pid);
        if (!context.Allowed(exe)) return null;
        var app = Processes.App(pid, top);
        string? partial = null;
        Resolved? res = null;
        if (context.Ping.IsSlow(pid, context.Clock())) partial = "target_slow";
        else if (!worker.TryRun(c => Resolve.FromPoint(c, f.X, f.Y, top, context), out res, out var err)) partial = err;
        var topClass = Win.ClassName(top);
        var topRef = context.Refs.TopLevel(top, context.Refs.IsDialog(top) || WinEventMap.IsDialogClass(topClass));
        var subject = res != null && res.Info.Pid == pid
            ? DesktopEvents.ElementSubject(res.Info, context.Refs, topRef, exe, topClass, app?.Title)
            : WindowSubject(top);
        return new RawEvent(SourceNames.Input, f.T, verb, subject)
        {
            App = app == null ? null : app with { Tech = AppTechMap.Classify(topClass, res?.Info.FrameworkId) },
            AlsoFrom = res != null ? [SourceNames.Uia] : [],
            PartialReason = partial,
            Payload = DesktopEvents.InputPayload(null),
        };
    }
}
