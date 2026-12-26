using System.Threading.Channels;

namespace Truestep.Record.Collector.Pipeline;

/// <summary>Health of one source, reported as <c>source_health</c> events ("nothing happened" vs "could not see"). <see cref="Disabled"/>: turned off by the user's settings (not a problem);
/// <see cref="Unavailable"/>: it cannot see (unsupported platform, an API failed).</summary>
public enum HealthState { Healthy, Degraded, Stopped, Unavailable, Disabled }

public sealed class SourceHealth
{
    private long _errors;
    public HealthState State { get; set; } = HealthState.Healthy;
    public string? Detail { get; set; }
    public long Errors => Interlocked.Read(ref _errors);
    public DateTimeOffset? LastEventAt { get; set; }
    private volatile Func<DateTimeOffset?>? _oldestPending;

    /// <summary>The time of the oldest event the source has stamped but not written to the pipeline yet (null: none):
    /// the pipeline's watermark waits for it. Needed only by a source that stamps an event before it queues or
    /// processes it (the WinEvent source: the hook stamps, UI Automation enriches later); a source that stamps right
    /// before it writes (UI Automation events) or sends what was committed (the browser extension) needs none — its
    /// lag is measured on arrival.</summary>
    public Func<DateTimeOffset?>? OldestPending { get => _oldestPending; set => _oldestPending = value; }
    public void RecordError(string detail) { Interlocked.Increment(ref _errors); Detail = detail; if (State == HealthState.Healthy) State = HealthState.Degraded; }

    private long _busy;
    /// <summary>Times the observed application was busy and refused a call (expected, e.g. Excel with a modal dialog):
    /// counted, but the source still sees — the state is not degraded.</summary>
    public long Busy => Interlocked.Read(ref _busy);
    public long RecordBusy() => Interlocked.Increment(ref _busy);
}

/// <summary>
/// A producer of raw events. Every source writes to the same <see cref="ChannelWriter{T}"/>; normalization happens
/// once, downstream. Callbacks from the OS (hooks, COM events) must only enqueue and return immediately: the observed
/// application must never wait for truestep-record.
/// </summary>
public interface ISource
{
    /// <summary>Schema Source case name (e.g. "Com").</summary>
    string Name { get; }

    SourceHealth Health { get; }

    /// <summary>Runs until <paramref name="ct"/> is cancelled. Must not throw for expected failures (report them in Health).</summary>
    Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct);
}
