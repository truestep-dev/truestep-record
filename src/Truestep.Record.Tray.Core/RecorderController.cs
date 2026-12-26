using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Recording;

namespace Truestep.Record.Tray;

/// <summary>A running recording as the tray app sees it (<see cref="Recorder"/>, or a fake in tests).</summary>
public interface IRecordingSession : IDisposable
{
    string Id { get; }
    Task RunAsync(CancellationToken ct);
    void Mark(string label);
    IReadOnlyList<(string Source, HealthState State, string? Detail)> Health();
}

/// <summary>Adapts the shared <see cref="Recorder"/> composition.</summary>
public sealed class RecorderSession(Recorder recorder) : IRecordingSession
{
    public string Id => recorder.Id;
    public Task RunAsync(CancellationToken ct) => recorder.RunAsync(ct);
    public void Mark(string label) => recorder.Mark(label);
    public IReadOnlyList<(string Source, HealthState State, string? Detail)> Health() => recorder.Health();
    public void Dispose() => recorder.Dispose();
}

public enum RecorderPhase
{
    /// <summary>Not started (no consent yet, or stopped by the user).</summary>
    Stopped,
    Running,
    /// <summary>Another recorder holds the data directory.</summary>
    Busy,
    /// <summary>Opening or running the recording failed (<see cref="RecorderController.Error"/>).</summary>
    Failed,
}

/// <summary>
/// Runs at most one recording on a background task and lets the UI start, stop and restart it (settings applied,
/// purge). Thread-safe; the UI polls <see cref="Phase"/> and <see cref="Problems"/>.
/// </summary>
public sealed class RecorderController(Func<IRecordingSession?> open, Action<string> log) : IDisposable
{
    private readonly Lock _gate = new();
    private IRecordingSession? _session;
    private CancellationTokenSource? _cts;
    private Task? _run;

    public RecorderPhase Phase { get; private set; } = RecorderPhase.Stopped;
    public string? Error { get; private set; }
    public string? RecordingId { get { lock (_gate) return _session?.Id; } }

    /// <summary>Starts a recording unless one runs. Returns the resulting phase (Running, Busy or Failed).</summary>
    public RecorderPhase Start()
    {
        lock (_gate)
        {
            if (_session != null) return Phase;
            IRecordingSession? session;
            try { session = open(); }
            catch (Exception ex)
            {
                log($"could not start recording: {ex}");
                Error = ex.Message;
                return Phase = RecorderPhase.Failed;
            }
            if (session == null) { Error = null; return Phase = RecorderPhase.Busy; }
            _session = session;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Error = null;
            Phase = RecorderPhase.Running;
            log($"recording {session.Id} started");
            _run = Task.Run(async () =>
            {
                try { await session.RunAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log($"recording {session.Id} failed: {ex}");
                    lock (_gate) { Error = ex.Message; Phase = RecorderPhase.Failed; }
                }
            }, CancellationToken.None);
            return Phase;
        }
    }

    /// <summary>Stops the recording (writes its final events) and releases the data directory.</summary>
    public async Task StopAsync()
    {
        IRecordingSession? session;
        CancellationTokenSource? cts;
        Task? run;
        lock (_gate)
        {
            (session, cts, run) = (_session, _cts, _run);
            (_session, _cts, _run) = (null, null, null);
        }
        if (session == null) return;
        try
        {
            await cts!.CancelAsync().ConfigureAwait(false);
            try { await run!.ConfigureAwait(false); }
            catch (Exception ex) { log($"recording {session.Id} stopped with: {ex.Message}"); }
        }
        finally
        {
            session.Dispose();
            cts!.Dispose();
            lock (_gate) if (_session == null && Phase != RecorderPhase.Failed) Phase = RecorderPhase.Stopped;
            log($"recording {session.Id} stopped");
        }
    }

    /// <summary>Stops and starts again (a new recording id), e.g. to apply new settings.</summary>
    public async Task<RecorderPhase> RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_gate) Phase = RecorderPhase.Stopped;
        return Start();
    }

    /// <summary>Places a mark; false when nothing is recording.</summary>
    public bool Mark(string label)
    {
        lock (_gate)
        {
            if (_session == null || Phase != RecorderPhase.Running) return false;
            _session.Mark(label);
            return true;
        }
    }

    /// <summary>Sources that cannot see anything (Unavailable) or stopped, and a store that cannot be written
    /// (Degraded) — the error state of the icon. Sources turned off by the settings (Disabled) are not problems.</summary>
    public IReadOnlyList<string> Problems()
    {
        IRecordingSession? s;
        lock (_gate) s = _session;
        if (s == null) return [];
        return s.Health().Where(h => h.State is HealthState.Unavailable or HealthState.Stopped
                || (h.Source == Recorder.StoreHealthName && h.State == HealthState.Degraded))
            .Select(h => h.Detail is { Length: > 0 } d ? $"{h.Source} ({d})" : h.Source).ToList();
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();
}
