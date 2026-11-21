namespace Wintrail.Collector.Pipeline;

/// <summary>
/// The time-boxed value permission ("入力値を n 分間記録する"): while it is active, the browser probe may record page text
/// (alerts, validation messages, JS dialog messages) and field values on allowed domains. It ends by itself; pause and
/// screen lock end it early (the owner calls <see cref="ValuePermission.End"/>).
/// <para>Minimal interface for the browser source and the privacy filter. The tray's value-window state object
/// implements it (or is adapted to it) when the branches meet.</para>
/// </summary>
public interface IValuePermission
{
    /// <summary>True when values may be recorded for an event that happened at <paramref name="at"/>.</summary>
    bool IsActive(DateTimeOffset at);

    /// <summary>End of the current window; null when no window is open.</summary>
    DateTimeOffset? ExpiresAt { get; }

    /// <summary>Raised when a window opens or is ended early (not on natural expiry: readers compare with the clock).</summary>
    event EventHandler? Changed;
}

/// <summary>A simple <see cref="IValuePermission"/>: one window at a time. Thread-safe.</summary>
public sealed class ValuePermission : IValuePermission
{
    private readonly Lock _lock = new();
    private DateTimeOffset _from = DateTimeOffset.MaxValue, _until = DateTimeOffset.MinValue;

    public event EventHandler? Changed;

    /// <summary>Opens a window of <paramref name="duration"/> from <paramref name="now"/>.</summary>
    public void Grant(TimeSpan duration, DateTimeOffset now)
    {
        lock (_lock) { _from = now; _until = now + duration; }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Ends the window at <paramref name="now"/> (pause, lock, the user's choice).</summary>
    public void End(DateTimeOffset now)
    {
        lock (_lock) { if (_until > now) _until = now; }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsActive(DateTimeOffset at) { lock (_lock) return at >= _from && at < _until; }

    public DateTimeOffset? ExpiresAt { get { lock (_lock) return _until == DateTimeOffset.MinValue ? null : _until; } }
}
