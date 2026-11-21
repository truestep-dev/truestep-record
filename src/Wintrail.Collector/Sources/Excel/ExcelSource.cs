using System.Threading.Channels;
using Wintrail.Collector.Pipeline;
using Wintrail.Com;

namespace Wintrail.Collector.Sources.Excel;

public sealed class ExcelSourceOptions
{
    /// <summary>Read the value of a changed single cell (masked by the privacy filter unless allowlisted). Off by default.</summary>
    public bool ReadValues { get; init; }
    /// <summary>Record Workbook.FullName (the profile directory is rewritten to "~" by the privacy filter).</summary>
    public bool RecordPaths { get; init; } = true;
    /// <summary>Also subscribe to SheetSelectionChange (noisy).</summary>
    public bool Selection { get; init; }
    /// <summary>Subscribe to every known AppEvents member (diagnostics).</summary>
    public bool AllEvents { get; init; }
    /// <summary>How often to look for new Excel windows.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);
    public Action<string> Log { get; init; } = static _ => { };
}

/// <summary>
/// Excel workbook/sheet events through late-bound COM (no Office PIA): discovers visible Excel main windows, attaches
/// one STA thread per instance (ROT, GetActiveObject or OBJID_NATIVEOM), verifies the AppEvents DISPIDs against
/// Excel's own type library, and subscribes with a hand-made IDispatch sink. Event handlers only enqueue; Excel is
/// queried after the event call has returned, so Excel never waits for wintrail.
/// </summary>
public sealed class ExcelSource(ExcelSourceOptions options) : ISource
{
    internal static int AttachedNow;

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
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Discover(e => output.TryWrite(e), ct); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "wintrail-excel-discovery" };
        thread.Start();
        return done.Task;
    }

    private void Discover(Action<RawEvent> emit, CancellationToken ct)
    {
        using var stop = new ManualResetEvent(false);
        using var reg = ct.Register(() => stop.Set());
        ExcelEventSink.OnSinkError = msg => Health.RecordError("sink: " + msg);
        var attachments = new Dictionary<IntPtr, ExcelAttachment>();
        var blocked = new HashSet<IntPtr>(); // fatal attach errors (DISPID contract): never retried
        var lastError = new Dictionary<IntPtr, string>();

        while (!stop.WaitOne(0))
        {
            // drop finished attachments (Excel exited / hidden) so a restarted Excel is re-attached
            foreach (var kv in attachments.Where(kv => kv.Value.Finished).ToList())
            {
                attachments.Remove(kv.Key);
                Interlocked.Decrement(ref AttachedNow);
                if (kv.Value.AttachError != null && lastError.GetValueOrDefault(kv.Key) != kv.Value.AttachError)
                {
                    lastError[kv.Key] = kv.Value.AttachError;
                    Health.RecordError($"attach failed pid={kv.Value.Pid}: {kv.Value.AttachError}");
                    options.Log($"excel: attach failed pid={kv.Value.Pid}: {kv.Value.AttachError} ({(kv.Value.Fatal ? "not retrying this window" : "will retry")})");
                }
                if (kv.Value.Fatal) blocked.Add(kv.Key);
            }

            foreach (var h in Win32.FindTopLevel("XLMAIN", visibleOnly: true))
            {
                if (attachments.ContainsKey(h) || blocked.Contains(h)) continue;
                var a = new ExcelAttachment(h, options, emit, Health, stop);
                attachments[h] = a;
                Interlocked.Increment(ref AttachedNow);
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
