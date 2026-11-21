using System.Runtime.InteropServices;
using System.Threading.Channels;
using Windows.Win32;
using Windows.Win32.Foundation;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop.Os;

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
    private readonly Channel<(nint owner, DateTimeOffset t)> _updates = Channel.CreateBounded<(nint, DateTimeOffset)>(
        new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private long _timeouts, _repeats, _optedOut;
    private ClipboardReports.Content? _previous;
    private long _copiesAtPrevious;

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
                _updates.Writer.TryWrite((PInvoke.GetClipboardOwner(), context.Clock()));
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
        await foreach (var (owner, t) in _updates.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                nint top = owner != 0 ? Win.Root(owner) : Win.Foreground();
                int pid = top != 0 ? Win.Pid(top) : 0;
                var exe = Processes.Exe(pid);
                if (!context.Allowed(exe)) continue;
                var app = Processes.App(pid, top);
                if (context.IsPaused) continue; // nothing is recorded while paused: do not even read the clipboard
                var (formats, len, hash, partial, optedOut) = ReadWithTimeout(context.Options.ClipboardText, exe);
                if (optedOut) { Interlocked.Increment(ref _optedOut); continue; } // the owner asked monitors to ignore it
                var content = new ClipboardReports.Content(pid, formats, len, hash);
                long copies = context.CopyInputs;
                bool repeat = partial == null && ClipboardReports.IsRepeat(_previous, content, copies != _copiesAtPrevious);
                if (partial == null) { _previous = content; _copiesAtPrevious = copies; }
                if (repeat) { Interlocked.Increment(ref _repeats); continue; } // a delayed render, not a new copy
                Health.LastEventAt = t;
                output.TryWrite(new RawEvent(SourceNames.Clipboard, t, "clipboard_update", new RawSubject("Clipboard"))
                {
                    App = app,
                    PartialReason = partial,
                    Payload = DesktopEvents.ClipboardPayload(formats, len, hash, exe),
                });
            }
            catch (Exception ex) { Health.RecordError($"{ex.GetType().Name}: {ex.Message}"); }
        }
        Health.Detail = $"timeouts={Interlocked.Read(ref _timeouts)} repeats={Interlocked.Read(ref _repeats)} optedOut={Interlocked.Read(ref _optedOut)}";
    }

    private (List<string> formats, int? len, string? hash, string? partial, bool optedOut) ReadWithTimeout(bool readText, string? ownerExe)
    {
        var formats = new List<string>();
        int? len = null;
        string? hash = null;
        string? error = null;
        bool optedOut = false;
        var t = new Thread(() =>
        {
            try { (len, hash, optedOut) = ReadCore(formats, readText, ownerExe); }
            catch (Exception ex) { error = ex.GetType().Name; }
        }) { IsBackground = true, Name = "wintrail-clipboard-read" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        // The reader closes the clipboard itself (CloseClipboard must come from the thread that opened it). Only
        // format enumeration and small flag reads run unless text hashing was enabled for a non-Office owner, so a
        // timeout here means the system was slow, not that an owner is rendering for us.
        if (!t.Join(500)) { Interlocked.Increment(ref _timeouts); return ([], null, null, "clipboard_timeout", false); }
        lock (formats) return (formats.ToList(), len, hash, error == null ? null : "clipboard_" + error, optedOut);
    }

    private unsafe (int? len, string? hash, bool optedOut) ReadCore(List<string> formats, bool readText, string? ownerExe)
    {
        bool opened = false;
        for (int i = 0; i < 10 && !(opened = PInvoke.OpenClipboard(default)); i++) Thread.Sleep(15);
        if (!opened) throw new IOException("OpenClipboard failed");
        try
        {
            uint f = 0, canHistory = 0, canCloud = 0;
            Span<char> name = stackalloc char[256];
            // all formats (bounded) are looked at for the opt-out markers, which can come after the 64 that are recorded
            var all = new List<string>();
            while ((f = PInvoke.EnumClipboardFormats(f)) != 0 && all.Count < ClipboardPolicy.MaxFormatsScanned)
            {
                int n = f >= 0xC000 ? PInvoke.GetClipboardFormatName(f, name) : 0;
                var registered = n > 0 ? new string(name[..n]) : null;
                if (registered == ClipboardPolicy.CanIncludeInClipboardHistory) canHistory = f;
                if (registered == ClipboardPolicy.CanUploadToCloudClipboard) canCloud = f;
                all.Add(DesktopEvents.ClipboardFormatName(f, registered));
            }
            lock (formats) formats.AddRange(all.Take(ClipboardPolicy.MaxFormatsRecorded));
            var decision = ClipboardPolicy.Decide(all, ReadDword(canHistory), ReadDword(canCloud), readText, ownerExe);
            if (decision == ClipboardPolicy.Decision.Skip) return (null, null, true);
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
        if (_opt.PingInterval <= TimeSpan.Zero) { Health.State = HealthState.Disabled; Health.Detail = "ping disabled"; return; }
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

    private string Stats() => $"pings={_pings} avgMs={(_pings == 0 ? 0 : _totalUs / 1000.0 / _pings):F1} maxMs={_maxUs / 1000.0:F1} timeouts={_timeouts} uiaSkippedSlow={context.Ping.Skipped}";
}
