using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// State shared by the desktop sources of one recording: refs and element descriptors, the value policy, the
/// responsiveness of applications (to back off from slow ones), and which windows have UIA event subscriptions.
/// </summary>
public sealed class DesktopContext
{
    public DesktopContext(DesktopOptions options)
    {
        Options = options;
        Values = new ValuePolicy(options.ReadValues, options.ValueDenyApps, options.TemporaryValues);
        Ping = new ResponsivenessTracker(options.SlowThreshold, options.SlowBackoff);
        AiApps = new AiAppTurns(Refs, options.AiHashKey);
    }

    /// <summary>Lineage facts shared by the input and clipboard sources (capture in progress, Win+V, image clipboards).</summary>
    public Lineage.LineageState Lineage { get; } = new();

    /// <summary>AI chat turns of desktop AI apps (docs/lineage.md#desktop-ai-apps).</summary>
    public AiAppTurns AiApps { get; }

    public DesktopOptions Options { get; }
    public RefRegistry Refs { get; } = new();
    public ValuePolicy Values { get; }
    public ResponsivenessTracker Ping { get; }
    public PropertyChangeTracker Properties { get; } = new();
    public Func<DateTimeOffset> Clock { get; init; } = static () => DateTimeOffset.Now;

    /// <summary>Health of the MSAA fallback (it has no thread of its own: the WinEvent enrichment uses it).</summary>
    public SourceHealth MsaaHealth { get; } = new() { Detail = "fallback, not used yet" };
    private long _msaaUses;
    public long MsaaUses => Interlocked.Read(ref _msaaUses);
    internal void MsaaUsed()
    {
        var n = Interlocked.Increment(ref _msaaUses);
        MsaaHealth.LastEventAt = Clock();
        MsaaHealth.Detail = $"used for {n} element(s)";
    }

    /// <summary>Windows (root hwnds) whose element events come from UIA subscriptions; the WinEvent source leaves
    /// focus / value / name changes of WPF and XAML windows to them (their WinEvents cannot be resolved to elements).</summary>
    internal Func<long, bool> IsUiaSubscribed { get; set; } = static _ => false;
    /// <summary>Asks the UIA source to subscribe to a top-level window (hwnd, pid, tech, exe). Set by the UIA source.</summary>
    internal Action<long, int, string, string>? Subscribe { get; set; }
    internal Action<long>? Unsubscribe { get; set; }

    private long _lastInputTicks;
    /// <summary>When the user last pressed a key or a mouse button (any application), or null.</summary>
    public DateTimeOffset? LastInput => Interlocked.Read(ref _lastInputTicks) is var t && t != 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;
    internal void InputSeen(DateTimeOffset t) => Interlocked.Exchange(ref _lastInputTicks, t.UtcTicks);

    private long _inputResets;
    /// <summary>Incremented on session lock / unlock / connect and desktop switches: the input source resets its
    /// modifier state (key-ups on another desktop are not seen by the hook).</summary>
    public long InputResets => Interlocked.Read(ref _inputResets);
    public void RequestInputReset() => Interlocked.Increment(ref _inputResets);

    private long _copyInputs;
    /// <summary>Copy / cut inputs seen so far (the clipboard source uses it to tell a re-copy from a delayed render).</summary>
    public long CopyInputs => Interlocked.Read(ref _copyInputs);
    internal void CopyInputSeen() => Interlocked.Increment(ref _copyInputs);

    private long _pausedCheckedAt = long.MinValue;
    private volatile bool _paused;

    /// <summary>The recording is paused (cached for 1 s: the pause flag lives in a file). Sources skip their reads.</summary>
    public bool IsPaused
    {
        get
        {
            if (Options.IsPaused == null) return false;
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _pausedCheckedAt);
            if (last == long.MinValue || now - last >= 1000)
            {
                Interlocked.Exchange(ref _pausedCheckedAt, now);
                try { _paused = Options.IsPaused(); } catch (IOException) { }
            }
            return _paused;
        }
    }

    /// <summary>W1 counting backs off from applications where it timed out (per process, until the time stored).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTimeOffset> _noCountUntil = new();
    internal bool MayCount(int pid, DateTimeOffset now) => !_noCountUntil.TryGetValue(pid, out var until) || now >= until;
    internal void CountTimedOut(int pid, DateTimeOffset now)
    {
        if (_noCountUntil.Count > 1024) _noCountUntil.Clear();
        _noCountUntil[pid] = now + Options.UniquenessBackoff;
    }

    /// <summary>Whether truestep-record may look into this application at all (the privacy allowlist).</summary>
    public bool Allowed(string? exe) =>
        exe != null && (Options.IsAppAllowed?.Invoke(Path.GetFileName(exe.Replace('\\', '/'))) ?? true);

    /// <summary>This process (the recorder; in the tray app also the tray's own menus and dialogs).</summary>
    public int OwnPid { get; init; } = Environment.ProcessId;

    /// <summary>
    /// Whether truestep-record may look into a window of process <paramref name="pid"/>: the allowlist, and never this process.
    /// The tray app runs the recorder in-process; a UI Automation call from the recorder into the tray's own windows would
    /// be a UIA client calling its own process's providers, which UI Automation serves through the UI thread, so it is
    /// never made (even with <c>--allow *</c>). The WinEvent and UIA event sources skip this process too.
    /// </summary>
    public bool Observes(int pid, string? exe) => pid != OwnPid && Allowed(exe);
}
