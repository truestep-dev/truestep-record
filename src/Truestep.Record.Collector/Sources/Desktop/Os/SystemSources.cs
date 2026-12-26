using System.Runtime.InteropServices;
using System.Threading.Channels;
using Windows.Win32;
using Windows.Win32.Foundation;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Lineage;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// Clipboard updates (AddClipboardFormatListener on a hidden window): the owning application, the formats, and — unless
/// disabled — the text length and a keyed hash (the privacy filter's HMAC; never the text). The content is read on a
/// throw-away thread with a 500 ms timeout, because reading a delay-rendered format (Excel) makes the owner render it.
/// Clipboards owned by applications the user did not allow are not read.
/// </summary>
public sealed class ClipboardSource(DesktopContext context) : ISource
{
    private const int CF_UNICODETEXT = 13;
    public string Name => SourceNames.Clipboard;
    public SourceHealth Health { get; } = new();
    private readonly Channel<(nint owner, DateTimeOffset t, long clipSeq)> _updates = Channel.CreateBounded<(nint, DateTimeOffset, long)>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private long _timeouts, _repeats, _optedOut;
    private ClipboardReports.Content? _previous;
    private long _copiesAtPrevious, _previousClipSeq;
    private DateTimeOffset? _previousAt, _lastDelegatedAt;
    private long _lastDelegatedSeq;

    /// <summary>How long a capture tool's image waits for its pending capture (the overlay's release still in the input
    /// consumer's queue): 6 × 50 ms.</summary>
    private const int CaptureWaitSteps = 6;
    private static readonly TimeSpan CaptureWaitStep = TimeSpan.FromMilliseconds(50);

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        var consumer = Task.Run(() => ConsumeAsync(output), CancellationToken.None);
        var loop = new MessageLoop("clipboard");
        try
        {
            await loop.RunAsync(l =>
            {
                if (!PInvoke.AddClipboardFormatListener((HWND)l.Window)) throw new InvalidOperationException($"AddClipboardFormatListener failed: {Marshal.GetLastPInvokeError()}");
                return () => PInvoke.RemoveClipboardFormatListener((HWND)l.Window);
            }, (msg, _, _) =>
            {
                if (msg != Win.WM_CLIPBOARDUPDATE) return null;
                _updates.Writer.TryWrite((PInvoke.GetClipboardOwner(), context.Clock(), CaptureOs.ClipSeq()));
                return 0;
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _updates.Writer.TryComplete();
            await consumer.ConfigureAwait(false);
        }
    }

    private async Task ConsumeAsync(ChannelWriter<RawEvent> output)
    {
        await foreach (var (owner, t, clipSeq) in _updates.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                // capture / OCR tools and the clipboard history: recorded as formats and number only (docs/lineage.md),
                // also when they are not in the allow list; so is an ownerless image after a PrintScreen key
                var pending = context.Options.ObserveCaptures ? context.Lineage.Capture : null;
                // an ownerless change while a PrintScreen is pending may be its image (decided by the formats below);
                // anything else ownerless is attributed to the window in front, as always
                nint own = owner;
                string? delegatedTool = null;
                if (own != 0 && ClipboardLineage.IsDelegatedOwner(Processes.Exe(Win.Pid(own)), Win.ClassName(own)))
                {
                    // the clipboard service holds a packaged app's content (the snipping overlay): the pending capture's
                    // tool when there is one; otherwise not recorded (never attributed to the window in front)
                    delegatedTool = context.Options.ObserveCaptures ? ClipboardLineage.DelegatedTool(pending) : null;
                    if (delegatedTool == null)
                    {
                        // the service re-renders the tool's image under new numbers: a paste reading one links to the image
                        if (clipSeq != 0 && _lastDelegatedSeq != 0 && ClipboardLineage.AliasDelegated(_lastDelegatedAt, t))
                            context.Lineage.Alias(clipSeq, _lastDelegatedSeq);
                        continue;
                    }
                    own = 0;
                }
                bool maybePrintScreen = own == 0 && delegatedTool == null && pending?.Tool == ClipboardLineage.PrintScreenOwner;
                nint top = delegatedTool != null ? 0 : own != 0 ? Win.Root(own) : Win.Foreground();
                int pid = top != 0 ? Win.Pid(top) : 0;
                var exe = delegatedTool ?? (top != 0 ? Processes.Exe(pid) : null);
                bool tool = context.Options.ObserveCaptures && ClipboardLineage.IsLineageTool(exe);
                bool allowedOwner = context.Observes(pid, exe); // never the tray's own copies (the context pack)
                if (!allowedOwner && !tool && !maybePrintScreen) continue;
                if (context.IsPaused) continue; // nothing is recorded while paused: do not even read the clipboard
                var (formats, len, hash, partial, optedOut, image) = ReadWithTimeout(allowedOwner && context.Options.ClipboardText, exe, readImageSize: tool || maybePrintScreen);
                if (optedOut) { Interlocked.Increment(ref _optedOut); continue; } // the owner asked monitors to ignore it
                if (ClipboardLineage.IsEmptyRender(formats, partial))
                {
                    // nothing on it (Excel re-rendering its own copy): not a content; a paste reading this number links to
                    // the one before — only for the same owner shortly after it
                    if (clipSeq != 0 && _previousClipSeq != 0 && ClipboardLineage.AliasEmpty(_previous?.OwnerPid ?? 0, _previousAt, pid, t))
                        context.Lineage.Alias(clipSeq, _previousClipSeq);
                    Interlocked.Increment(ref _repeats);
                    continue;
                }
                bool bitmap = LineageState.IsBitmapFormats(formats);
                if (delegatedTool != null && !ClipboardLineage.DelegatedFits(delegatedTool, bitmap, formats.Any(LineageState.IsTextFormat))) continue;
                bool printScreen = maybePrintScreen && bitmap; // the PrintScreen's image: recorded with the pseudo owner
                if (printScreen) { len = null; hash = null; }
                bool allowed = allowedOwner && !printScreen;
                if (!allowed && !tool && !printScreen) continue;
                var app = allowed ? Processes.App(pid, top) : null;
                var content = new ClipboardReports.Content(pid, formats, len, hash);
                long copies = context.CopyInputs;
                bool repeat = partial == null && ClipboardReports.IsRepeat(_previous, content, copies != _copiesAtPrevious);
                if (partial == null) { _previous = content; _copiesAtPrevious = copies; _previousAt = t; }
                if (repeat)
                {
                    // a delayed render: the same content under a new number; a paste that reads the new number still
                    // links to the update that was recorded
                    if (clipSeq != 0 && _previousClipSeq != 0) context.Lineage.Alias(clipSeq, _previousClipSeq);
                    Interlocked.Increment(ref _repeats);
                    continue;
                }
                if (partial == null) _previousClipSeq = clipSeq;
                if (delegatedTool != null && clipSeq != 0) { _lastDelegatedSeq = clipSeq; _lastDelegatedAt = t; }
                Health.LastEventAt = t;
                if (clipSeq != 0) context.Lineage.NoteClipboard(clipSeq, bitmap);
                var exeName = printScreen ? ClipboardLineage.PrintScreenOwner : exe == null ? null : Path.GetFileName(exe.Replace('\\', '/'));
                if (printScreen) pid = 0;
                bool text = formats.Any(LineageState.IsTextFormat);
                if (context.Options.ObserveCaptures && ClipboardLineage.CaptureFor(pending, printScreen ? null : exeName, bitmap, text) is { } toolName)
                {
                    // the pending capture of this very tool (a capture of another tool stays pending)
                    // the input consumer may still be handling the overlay's release (the tool puts its image on the
                    // clipboard within milliseconds of it): wait briefly for that capture before writing it without a region
                    // (a Win+Shift+S key leaves a placeholder without a region until then)
                    for (int i = 0; i < CaptureWaitSteps && !ClipboardLineage.HasRegion(context.Lineage.Capture, toolName); i++)
                        await Task.Delay(CaptureWaitStep).ConfigureAwait(false);
                    var p = context.Lineage.TakeCapture(t, toolName) ?? new PendingCapture(t, toolName, "unknown", null, []);
                    output.TryWrite(new RawEvent(SourceNames.Clipboard, t, "screen_capture", new RawSubject("Process") { Name = toolName })
                    {
                        AlsoFrom = [SourceNames.Input],
                        Payload = CaptureRegion.Payload(toolName, p.Mode, p.Rect, p.Captured, clipSeq != 0 ? clipSeq : null, image),
                    });
                }
                bool history = ToolCatalog.IsHistoryOwner(exe) || (own == 0 && delegatedTool == null && !printScreen && context.Lineage.HistoryOpenSince(t, TimeSpan.FromSeconds(15)));
                var range = exeName != null && exeName.Equals("EXCEL.EXE", StringComparison.OrdinalIgnoreCase) ? ExcelSelections.Of(pid) : null;
                output.TryWrite(new RawEvent(SourceNames.Clipboard, t, "clipboard_update", new RawSubject("Clipboard"))
                {
                    App = app,
                    PartialReason = partial,
                    Payload = DesktopEvents.ClipboardPayload(formats, len, hash, printScreen ? ClipboardLineage.PrintScreenOwner : exe, clipSeq != 0 ? clipSeq : null, history, range),
                });
            }
            catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
        }
        Health.Detail = $"timeouts={Interlocked.Read(ref _timeouts)} repeats={Interlocked.Read(ref _repeats)} optedOut={Interlocked.Read(ref _optedOut)}";
    }

    private (List<string> formats, int? len, string? hash, string? partial, bool optedOut, (int w, int h)? image) ReadWithTimeout(bool readText, string? ownerExe, bool readImageSize)
    {
        var formats = new List<string>();
        int? len = null;
        string? hash = null;
        string? error = null;
        bool optedOut = false;
        (int w, int h)? image = null;
        var t = new Thread(() =>
        {
            try { (len, hash, optedOut) = ReadCore(formats, readText, ownerExe, readImageSize, out image); }
            catch (Exception ex) { error = ex.GetType().Name; }
        }) { IsBackground = true, Name = "truestep-record-clipboard-read" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        // The reader closes the clipboard itself (CloseClipboard must come from the thread that opened it). Only
        // format enumeration and small flag reads run unless text hashing was enabled for a non-Office owner, so a
        // timeout here means the system was slow, not that an owner is rendering for us.
        if (!t.Join(500)) { Interlocked.Increment(ref _timeouts); return ([], null, null, "clipboard_timeout", false, null); }
        lock (formats) return (formats.ToList(), len, hash, error == null ? null : "clipboard_" + error, optedOut, image);
    }

    private const int CF_DIB = 8, CF_DIBV5 = 17;

    /// <summary>Width and height of a capture's bitmap: the first 12 bytes of its BITMAPINFOHEADER, never the pixels.</summary>
    private static unsafe (int w, int h)? DibSize(IReadOnlyCollection<string> formats)
    {
        uint format = formats.Contains("CF_DIB") ? CF_DIB : formats.Contains("CF_DIBV5") ? CF_DIBV5 : 0u;
        if (format == 0) return null;
        var h = PInvoke.GetClipboardData(format);
        if (h.IsNull || (long)(nuint)PInvoke.GlobalSize((HGLOBAL)(nint)h) < 12) return null;
        var p = PInvoke.GlobalLock((HGLOBAL)(nint)h);
        if (p == null) return null;
        try { return CaptureRegion.DibSize(new ReadOnlySpan<byte>(p, 12)); }
        finally { PInvoke.GlobalUnlock((HGLOBAL)(nint)h); }
    }

    private unsafe (int? len, string? hash, bool optedOut) ReadCore(List<string> formats, bool readText, string? ownerExe, bool readImageSize, out (int w, int h)? image)
    {
        image = null;
        bool opened = false;
        for (int i = 0; i < 10 && !(opened = PInvoke.OpenClipboard(default)); i++) Thread.Sleep(15);
        if (!opened) throw new IOException("OpenClipboard failed");
        try
        {
            var scan = ClipboardPolicy.Scan(f => PInvoke.EnumClipboardFormats(f), RegisteredName);
            lock (formats) formats.AddRange(scan.Formats.Take(ClipboardPolicy.MaxFormatsRecorded));
            var decision = scan.Truncated
                ? ClipboardPolicy.Decision.Skip // could not see every format: an opt-out marker may be among the rest
                : ClipboardPolicy.Decide(scan.Formats, ReadDword(scan.CanIncludeInHistoryFormat), ReadDword(scan.CanUploadToCloudFormat), readText, ownerExe);
            if (decision == ClipboardPolicy.Decision.Skip) return (null, null, true);
            if (readImageSize && LineageState.IsBitmapFormats(scan.Formats)) image = DibSize(scan.Formats);
            if (decision != ClipboardPolicy.Decision.FormatsAndText) return (null, null, false);
            var h = PInvoke.GetClipboardData(CF_UNICODETEXT);
            if (h.IsNull) return (null, null, false);
            if ((long)(nuint)PInvoke.GlobalSize((HGLOBAL)(nint)h) > ClipboardPolicy.MaxTextBytes) return (null, null, false);
            var p = PInvoke.GlobalLock((HGLOBAL)(nint)h);
            if (p == null) return (null, null, false);
            try
            {
                var s = Marshal.PtrToStringUni((nint)p) ?? "";
                return (s.Length, context.Options.Hash?.Invoke(s), false); // keyed HMAC; the text itself goes no further
            }
            finally { PInvoke.GlobalUnlock((HGLOBAL)(nint)h); }
        }
        finally { PInvoke.CloseClipboard(); }
    }

    private static string? RegisteredName(uint format)
    {
        if (format < 0xC000) return null;
        Span<char> name = stackalloc char[256];
        int n = PInvoke.GetClipboardFormatName(format, name);
        return n > 0 ? new string(name[..n]) : null;
    }

    /// <summary>The DWORD of a clipboard flag format (CanIncludeInClipboardHistory, ...), or null when absent.</summary>
    private static unsafe uint? ReadDword(uint format)
    {
        if (format == 0) return null;
        var h = PInvoke.GetClipboardData(format);
        if (h.IsNull || (long)(nuint)PInvoke.GlobalSize((HGLOBAL)(nint)h) < 4) return null;
        var p = PInvoke.GlobalLock((HGLOBAL)(nint)h);
        if (p == null) return null;
        try { return *(uint*)p; }
        finally { PInvoke.GlobalUnlock((HGLOBAL)(nint)h); }
    }
}

/// <summary>Session notifications (WTSRegisterSessionNotification: lock / unlock, console and remote connect /
/// disconnect, logoff) and power broadcasts (suspend / resume) on a hidden top-level window.</summary>
public sealed class SessionSource(DesktopContext context) : ISource
{
    public string Name => SourceNames.Session;
    public SourceHealth Health { get; } = new();

    public Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return Task.CompletedTask; }
        var loop = new MessageLoop("session");
        return loop.RunAsync(l =>
        {
            if (!PInvoke.WTSRegisterSessionNotification((HWND)l.Window, 0 /* NOTIFY_FOR_THIS_SESSION */))
                Health.RecordError($"WTSRegisterSessionNotification failed: {Marshal.GetLastPInvokeError()} (power events only)");
            return () => PInvoke.WTSUnRegisterSessionNotification((HWND)l.Window);
        }, (msg, wParam, lParam) =>
        {
            string? verb = msg switch
            {
                SessionMap.WM_WTSSESSION_CHANGE => SessionMap.Wts((int)wParam),
                SessionMap.WM_POWERBROADCAST => SessionMap.Power((int)wParam),
                _ => null,
            };
            if (verb != null)
            {
                if (msg == SessionMap.WM_WTSSESSION_CHANGE) context.RequestInputReset(); // lock, unlock, connect: key-ups were missed
                var t = context.Clock();
                Health.LastEventAt = t;
                int? sessionId = msg == SessionMap.WM_WTSSESSION_CHANGE ? (int)lParam : null;
                output.TryWrite(new RawEvent(SourceNames.Session, t, verb, new RawSubject("Session")) { Payload = DesktopEvents.SessionPayload(sessionId) });
            }
            return msg == SessionMap.WM_POWERBROADCAST ? 1 : null;
        }, ct);
    }
}

/// <summary>
/// Responsiveness ping of the foreground window: SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG) once a second. A slow
/// answer makes the UIA sources skip that application for a few seconds (observe less while it struggles); state
/// changes are recorded as <c>app_responsiveness</c> (Responsive / Slow / NotResponding with the ping time).
/// The same source polls the cursor shape (GetCursorInfo, every <see cref="DesktopOptions.BusyPoll"/>; no message to
/// any application) and records <c>busy_start</c> / <c>busy_end</c> while the foreground application shows the wait
/// or app-starting cursor for at least 300 ms (<see cref="BusyTracker"/>).
/// </summary>
public sealed class ResponsivenessSource(DesktopContext context) : ISource
{
    private readonly DesktopOptions _opt = context.Options;
    public string Name => SourceNames.Win32;
    public SourceHealth Health { get; } = new();
    private long _pings, _totalUs, _maxUs, _timeouts;

    public async Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) { Health.State = HealthState.Unavailable; Health.Detail = "Windows only"; return; }
        // the busy poll belongs to this source: turning the ping off turns it off too
        var busy = _opt.BusyPoll > TimeSpan.Zero && _opt.PingInterval > TimeSpan.Zero ? Task.Run(() => BusyLoop(output, ct), CancellationToken.None) : Task.CompletedTask;
        try
        {
            if (_opt.PingInterval <= TimeSpan.Zero) { Health.State = HealthState.Disabled; Health.Detail = "ping disabled"; return; }
            await PingLoop(output, ct).ConfigureAwait(false);
        }
        finally { await busy.ConfigureAwait(false); }
    }

    private long _busy;

    /// <summary>W7: busy periods of the foreground application from the cursor shape (docs/event-schema.md#replay-facts).</summary>
    private async Task BusyLoop(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        var tracker = new BusyTracker();
        int own = Environment.ProcessId;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_opt.BusyPoll, ct).ConfigureAwait(false);
                var now = context.Clock();
                nint fg = 0;
                int pid = 0;
                string? cursor = null;
                if (!context.IsPaused)
                {
                    fg = Win.Foreground();
                    pid = fg != 0 ? Win.Pid(fg) : 0;
                    var exe = pid != 0 && pid != own ? Processes.Exe(pid) : null;
                    if (exe != null && context.Allowed(exe) && BusyTracker.Watched(exe))
                    {
                        var (shape, under) = ReplayOs.BusyCursor();
                        // the cursor belongs to the application under the pointer: only the foreground one's counts
                        if (shape != null && under != 0 && Win.Pid(under) == pid) cursor = BusyTracker.Cursor(exe, shape);
                    }
                    else fg = 0;
                }
                foreach (var change in tracker.Observe(now, fg, pid, cursor))
                {
                    var app = Processes.App(change.Pid, (nint)change.Hwnd);
                    var cls = Win.ClassName((nint)change.Hwnd);
                    var title = Win.Text((nint)change.Hwnd);
                    var r = context.Refs.TopLevel(change.Hwnd, cls);
                    var subject = new RawSubject(r[0] == 'd' ? "Dialog" : "Window") { Ref = r, Name = title.Length > 0 ? title : null };
                    Interlocked.Increment(ref _busy);
                    output.TryWrite(new RawEvent(SourceNames.Win32, change.Time, change.Verb, subject) { App = app, Payload = BusyTracker.Payload(change) });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task PingLoop(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        int own = Environment.ProcessId;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_opt.PingInterval, ct).ConfigureAwait(false);
                if (context.IsPaused) continue; // paused: do not message the foreground application
                nint fg = Win.Foreground();
                if (fg == 0) continue;
                int pid = Win.Pid(fg);
                if (pid == own || pid == 0) continue;
                var exe = Processes.Exe(pid);
                if (!context.Allowed(exe)) continue;
                long t0 = Environment.TickCount64;
                bool ok = Win.Ping(fg, (uint)_opt.PingTimeout.TotalMilliseconds);
                var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - t0);
                _pings++;
                _totalUs += (long)elapsed.TotalMicroseconds;
                _maxUs = Math.Max(_maxUs, (long)elapsed.TotalMicroseconds);
                if (!ok) _timeouts++;
                var now = context.Clock();
                if (context.Ping.Observe(pid, ok, elapsed, now) is { } state && Win.IsWindow(fg))
                {
                    var app = Processes.App(pid, fg);
                    Health.LastEventAt = now;
                    output.TryWrite(new RawEvent(SourceNames.Win32, now, "app_responsiveness", new RawSubject("Process") { Name = app?.Exe is { } e ? Path.GetFileName(e) : null })
                    {
                        App = app,
                        Payload = DesktopEvents.ResponsivenessPayload(state, (int)elapsed.TotalMilliseconds),
                    });
                }
                if (_pings % 30 == 0) Health.Detail = Stats();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { Health.Detail = Stats(); }
    }

    private string Stats() => $"pings={_pings} avgMs={(_pings == 0 ? 0 : _totalUs / 1000.0 / _pings):F1} maxMs={_maxUs / 1000.0:F1} timeouts={_timeouts} uiaSkippedSlow={context.Ping.Skipped} busy={Interlocked.Read(ref _busy)}";
}
