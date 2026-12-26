using System.Collections.Concurrent;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// Results of the foreground responsiveness ping (WM_NULL with SMTO_ABORTIFHUNG). Two uses:
/// <list type="bullet">
/// <item><see cref="IsSlow"/>: UI Automation queries to a process are skipped while its last ping was slow (observing a
/// struggling UI thread can make it worse — screenpipe #4350);</item>
/// <item><see cref="Observe"/> returns a state (<c>Responsive</c> / <c>Slow</c> / <c>NotResponding</c>) only when it
/// changed for that process, so <c>app_responsiveness</c> events mark transitions, not every second.</item>
/// </list>
/// Thread-safe.
/// </summary>
public sealed class ResponsivenessTracker(TimeSpan slowThreshold, TimeSpan backoff)
{
    private readonly ConcurrentDictionary<int, DateTimeOffset> _slowUntil = new();
    private readonly ConcurrentDictionary<int, string> _state = new();
    private long _skipped;
    public long Skipped => Interlocked.Read(ref _skipped);

    /// <summary>One ping result. Returns the new state when it changed (the first observation of a responsive process is not a change).</summary>
    public string? Observe(int pid, bool answered, TimeSpan elapsed, DateTimeOffset now)
    {
        string state = !answered ? "NotResponding" : elapsed >= slowThreshold ? "Slow" : "Responsive";
        if (state != "Responsive") _slowUntil[pid] = now + backoff;
        var previous = _state.GetValueOrDefault(pid, "Responsive");
        if (_state.Count > 4096) _state.Clear();
        _state[pid] = state;
        return state == previous ? null : state;
    }

    /// <summary>True while UIA queries to <paramref name="pid"/> should be skipped (counts the skip).</summary>
    public bool IsSlow(int pid, DateTimeOffset now)
    {
        if (pid == 0 || !_slowUntil.TryGetValue(pid, out var until) || now >= until) return false;
        Interlocked.Increment(ref _skipped);
        return true;
    }

    public void Forget(int pid) { _state.TryRemove(pid, out _); _slowUntil.TryRemove(pid, out _); }
}
