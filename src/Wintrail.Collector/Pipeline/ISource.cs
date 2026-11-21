using System.Threading.Channels;

namespace Wintrail.Collector.Pipeline;

/// <summary>Health of one source, reported as <c>source_health</c> events ("nothing happened" vs "could not see").</summary>
/// <summary>Health of a source. <see cref="Disabled"/>: turned off by the user's settings (not a problem);
/// <see cref="Unavailable"/>: it cannot see (unsupported platform, an API failed).</summary>
public enum HealthState { Healthy, Degraded, Stopped, Unavailable, Disabled }

public sealed class SourceHealth
{
    private long _errors;
    public HealthState State { get; set; } = HealthState.Healthy;
    public string? Detail { get; set; }
    public long Errors => Interlocked.Read(ref _errors);
    public DateTimeOffset? LastEventAt { get; set; }
    public void RecordError(string detail) { Interlocked.Increment(ref _errors); Detail = detail; if (State == HealthState.Healthy) State = HealthState.Degraded; }
}

/// <summary>
/// A producer of raw events. Every source writes to the same <see cref="ChannelWriter{T}"/>; normalization happens
/// once, downstream. Callbacks from the OS (hooks, COM events) must only enqueue and return immediately: the observed
/// application must never wait for wintrail.
/// </summary>
public interface ISource
{
    /// <summary>Schema Source case name (e.g. "Com").</summary>
    string Name { get; }

    SourceHealth Health { get; }

    /// <summary>Runs until <paramref name="ct"/> is cancelled. Must not throw for expected failures (report them in Health).</summary>
    Task RunAsync(ChannelWriter<RawEvent> output, CancellationToken ct);
}
