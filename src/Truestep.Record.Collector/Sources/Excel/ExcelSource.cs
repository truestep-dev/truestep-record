using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Com;

namespace Truestep.Record.Collector.Sources.Excel;

public sealed class ExcelSourceOptions
{
    /// <summary>The recording is paused: events are not read from Excel (no COM calls, no cell values).</summary>
    public Func<bool> IsPaused { get; init; } = static () => false;

    /// <summary>Attach to Excel at all. False when EXCEL.EXE is not allowed (<see cref="ForPrivacy"/>).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Options that follow the user's choices: attach only when EXCEL.EXE is allowed; read cell values only
    /// when values are on and EXCEL.EXE is not on the value deny list.</summary>
    public static ExcelSourceOptions ForPrivacy(Func<string, bool> isAllowed, bool readValues, IEnumerable<string> valueDenyApps, Action<string> log, Func<bool>? isPaused = null, Func<bool>? temporaryValues = null)
    {
        bool denied = valueDenyApps.Contains("EXCEL.EXE", StringComparer.OrdinalIgnoreCase);
        return new()
        {
            IsPaused = isPaused ?? (static () => false),
            Enabled = isAllowed("EXCEL.EXE"),
            ReadValues = readValues && !denied,
            TemporaryValues = !denied && temporaryValues != null ? temporaryValues : static () => false,
            Log = log,
        };
    }

    /// <summary>The user's time-boxed value permission is on (<see cref="Recording.ValuePermission"/>): read values
    /// as if <see cref="ReadValues"/> were set. Never when EXCEL.EXE is on the value deny list.</summary>
    public Func<bool> TemporaryValues { get; init; } = static () => false;

    /// <summary>Read the value of a changed single cell (masked by the privacy filter unless allowlisted). Off by default.</summary>
    public bool ReadValues { get; init; }
    /// <summary>Record Workbook.FullName (the profile directory is rewritten to "~" by the privacy filter).</summary>
    public bool RecordPaths { get; init; } = true;
    /// <summary>Also subscribe to SheetSelectionChange (noisy).</summary>
    public bool Selection { get; init; }
    /// <summary>Subscribe to every known AppEvents member (diagnostics).</summary>
    public bool AllEvents { get; init; }
    /// <summary>How often to look for new Excel windows (and to retry an attach that failed with a workbook window open).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How long to wait before retrying an attach that failed because no workbook window existed yet (Excel's
    /// start screen), unless a workbook window appears earlier — then it is retried at the next poll.</summary>
    public TimeSpan NoWorkbookRetry { get; init; } = TimeSpan.FromSeconds(5);
    public Action<string> Log { get; init; } = static _ => { };
}

/// <summary>
/// Excel workbook/sheet events through late-bound COM (no Office PIA): discovers visible Excel main windows, attaches
/// one STA thread per instance (ROT, GetActiveObject or OBJID_NATIVEOM), verifies the AppEvents DISPIDs against
/// Excel's own type library, and subscribes with a hand-made IDispatch sink. Event handlers only enqueue; Excel is
/// queried after the event call has returned, so Excel never waits for truestep-record.
/// </summary>
public sealed class ExcelSource(ExcelSourceOptions options) : ISource
{
    private static bool HasWorkbookWindow(IntPtr xlMain)
    {
        var desk = Win32.FindWindowEx(xlMain, IntPtr.Zero, "XLDESK", null);
        return desk != IntPtr.Zero && Win32.FindWindowEx(desk, IntPtr.Zero, "EXCEL7", null) != IntPtr.Zero;
    }

    /// <summary>Attached Excel instances of THIS source (per recording: the tray app restarts recordings in-process).</summary>
    private int _attachedNow;
    internal int AttachedNow => Volatile.Read(ref _attachedNow);

    public string Name => SourceNames.Com;
    public SourceHealth Health { get; } = new() { Detail = "waiting for Excel" };

    public Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Health.State = HealthState.Unavailable;
            Health.Detail = "Windows only";
            return Task.CompletedTask;
        }
        if (!options.Enabled)
        {
            // EXCEL.EXE is not in the allowlist: never attach to it (its events would be dropped anyway)
            Health.State = HealthState.Disabled;
            Health.Detail = "EXCEL.EXE not allowed";
            return Task.CompletedTask;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Discover(e => output.TryWrite(e), ct); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "truestep-record-excel-discovery" };
        thread.Start();
        return done.Task;
    }

    private void Discover(Action<RawEvent> emit, CancellationToken ct)
    {
        using var stop = new ManualResetEvent(false);
        using var reg = ct.Register(() => stop.Set());
        var attachments = new Dictionary<IntPtr, ExcelAttachment>();
        var blocked = new HashSet<IntPtr>(); // fatal attach errors (DISPID contract): never retried
        var lastError = new Dictionary<IntPtr, string>();
        var lastAttempt = new Dictionary<IntPtr, (DateTime at, bool hadBook)>();

        while (!stop.WaitOne(0))
        {
            // drop finished attachments (Excel exited / hidden) so a restarted Excel is re-attached
            foreach (var kv in attachments.Where(kv => kv.Value.Finished).ToList())
            {
                attachments.Remove(kv.Key);
                Interlocked.Decrement(ref _attachedNow);
                if (kv.Value.AttachError != null && lastError.GetValueOrDefault(kv.Key) != kv.Value.AttachError)
                {
                    lastError[kv.Key] = kv.Value.AttachError;
                    Health.RecordError($"attach failed pid={kv.Value.Pid}: {kv.Value.AttachError}");
                    options.Log($"excel: attach failed pid={kv.Value.Pid}: {kv.Value.AttachError} ({(kv.Value.Fatal ? "not retrying this window" : "will retry")})");
                }
                if (kv.Value.Fatal) blocked.Add(kv.Key);
                if (kv.Value.AttachError == null) lastAttempt.Remove(kv.Key); // detached normally: re-attach right away
            }

            foreach (var h in Win32.FindTopLevel("XLMAIN", visibleOnly: true))
            {
                if (attachments.ContainsKey(h) || blocked.Contains(h)) continue;
                // attach as soon as a workbook window exists: events before the attach (typing into the first book
                // after Ctrl+N on the start screen) are lost. Cheap check: two FindWindowEx calls, no COM.
                bool hasBook = HasWorkbookWindow(h);
                var last = lastAttempt.GetValueOrDefault(h);
                if (!AttachRetry.ShouldAttempt(last.at != default, last.hadBook, hasBook, DateTime.UtcNow - last.at, TimeSpan.FromSeconds(1), options.NoWorkbookRetry))
                    continue;
                lastAttempt[h] = (DateTime.UtcNow, hasBook);
                var a = new ExcelAttachment(h, options, emit, Health, stop, () => AttachedNow);
                attachments[h] = a;
                Interlocked.Increment(ref _attachedNow);
                a.Start();
            }
            // TODO: ROT diff (workbook monikers appearing/disappearing) as an attach trigger, without recording full paths.
            stop.WaitOne(options.PollInterval);
        }

        foreach (var a in attachments.Values) a.Join(TimeSpan.FromSeconds(5));
        int leaks = ComLeakTracker.LiveCount;
        if (leaks > 0 || ComLeakTracker.ReleaseErrors > 0)
        {
            var sw = new StringWriter();
            ComLeakTracker.ReportLeaks(sw);
            options.Log("excel: COM references still alive at shutdown:\n" + sw);
        }
    }
}

/// <summary>When to try attaching to an Excel window again.</summary>
internal static class AttachRetry
{
    /// <param name="attemptedBefore">an attempt for this window already failed.</param>
    /// <param name="hadBookAtAttempt">a workbook window (EXCEL7) existed at that attempt.</param>
    /// <param name="hasBookNow">a workbook window exists now.</param>
    public static bool ShouldAttempt(bool attemptedBefore, bool hadBookAtAttempt, bool hasBookNow, TimeSpan sinceAttempt,
        TimeSpan retryWithBook, TimeSpan retryWithoutBook)
    {
        if (!attemptedBefore) return true;
        if (hasBookNow && !hadBookAtAttempt) return true;          // the workbook just appeared: attach now
        return sinceAttempt >= (hadBookAtAttempt ? retryWithBook : retryWithoutBook);
    }
}
