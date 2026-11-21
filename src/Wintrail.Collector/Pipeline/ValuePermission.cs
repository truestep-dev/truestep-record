using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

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

/// <summary>A period during which typed values may be recorded as text.</summary>
public sealed record ValueWindow(DateTimeOffset StartedAt, DateTimeOffset Until)
{
    public bool Contains(DateTimeOffset t) => t >= StartedAt && t < Until;
    public TimeSpan Remaining(DateTimeOffset now) => Until > now ? Until - now : TimeSpan.Zero;
}

/// <summary>
/// <see cref="IValuePermission"/>: one window at a time, thread-safe. Created with a data directory
/// (<see cref="ValuePermission(string)"/>, as <c>RecordingStore.Values</c> does) it is also kept in <c>values.json</c>
/// there, so <c>wintrail values --for</c> / <c>--stop</c> in another process reach the running recorder: the recorder
/// polls the file (<see cref="Read"/>) and mirrors it (<see cref="Sync"/>). A missing, damaged or expired file means
/// off. The recorder writes <c>values_on</c> / <c>values_off</c> at the edges and ends the window on pause, session
/// lock / sign-out / sleep / disconnect, and when it starts or stops — it never survives any of them.
/// </summary>
public sealed class ValuePermission : IValuePermission
{
    /// <summary>Durations offered by the tray menu.</summary>
    public static IReadOnlyList<int> MinuteChoices { get; } = [5, 15, 30];

    /// <summary>Longest window that can be asked for.</summary>
    public const int MaxMinutes = 60;

    private readonly Lock _lock = new();
    private DateTimeOffset _from = DateTimeOffset.MaxValue, _until = DateTimeOffset.MinValue;

    /// <summary>In memory only (tests, a host that owns the window itself).</summary>
    public ValuePermission() { }

    /// <summary>Also kept in <c>values.json</c> under <paramref name="root"/>.</summary>
    public ValuePermission(string root) => FilePath = Path.Combine(root, "values.json");

    /// <summary><c>values.json</c>, or null for an in-memory permission.</summary>
    public string? FilePath { get; }

    public event EventHandler? Changed;

    /// <summary>Opens a window of <paramref name="duration"/> from <paramref name="now"/>.</summary>
    public void Grant(TimeSpan duration, DateTimeOffset now)
    {
        lock (_lock) { _from = now; _until = now + duration; }
        Write(new ValueWindow(now, now + duration));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Ends the window at <paramref name="now"/> (pause, lock, the user's choice).</summary>
    public void End(DateTimeOffset now)
    {
        lock (_lock) { if (_until > now) _until = now; }
        DeleteFile();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool IsActive(DateTimeOffset at) { lock (_lock) return at >= _from && at < _until; }

    public DateTimeOffset? ExpiresAt { get { lock (_lock) return _until == DateTimeOffset.MinValue ? null : _until; } }

    /// <summary>Start of the current (or last) window; null when none was opened.</summary>
    public DateTimeOffset? StartedAt { get { lock (_lock) return _from == DateTimeOffset.MaxValue ? null : _from; } }

    /// <summary>The window open at <paramref name="now"/>, or null.</summary>
    public ValueWindow? Current(DateTimeOffset now)
    {
        lock (_lock) return now >= _from && now < _until ? new ValueWindow(_from, _until) : null;
    }

    /// <summary>Opens a window of <paramref name="minutes"/> (1 .. <see cref="MaxMinutes"/>).</summary>
    public ValueWindow Start(int minutes, DateTimeOffset now)
    {
        if (minutes < 1 || minutes > MaxMinutes) throw new ArgumentOutOfRangeException(nameof(minutes), minutes, $"1..{MaxMinutes} minutes");
        Grant(TimeSpan.FromMinutes(minutes), now);
        return new ValueWindow(now, now.AddMinutes(minutes));
    }

    /// <summary>Ends the window now (<see cref="End"/> with the current time).</summary>
    public void Stop() => End(DateTimeOffset.Now);

    /// <summary>The window as written in <c>values.json</c> (possibly by another process): null when there is none,
    /// it is unreadable, it has expired at <paramref name="now"/>, or it is longer than <see cref="MaxMinutes"/> or
    /// starts in the future (damaged). Always null for an in-memory permission.</summary>
    public ValueWindow? Read(DateTimeOffset now)
    {
        if (FilePath == null) return null;
        try
        {
            if (!File.Exists(FilePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!Time(r, "startedAt", out var start) || !Time(r, "until", out var until)) return null;
            if (until <= now || start > now.AddMinutes(1) || until - start > TimeSpan.FromMinutes(MaxMinutes) || until <= start) return null;
            return new ValueWindow(start, until);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The recorder's poll: makes the window in memory follow <c>values.json</c> (started or stopped by another
    /// process). No-op for an in-memory permission.</summary>
    public void Sync(DateTimeOffset now)
    {
        if (FilePath == null) return;
        var file = Read(now);
        var cur = Current(now);
        if (file != null && file != cur)
        {
            lock (_lock) { _from = file.StartedAt; _until = file.Until; }
            Changed?.Invoke(this, EventArgs.Empty);
        }
        else if (file == null && cur != null)
        {
            lock (_lock) { if (_until > now) _until = now; }
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Write(ValueWindow w)
    {
        if (FilePath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var text = $"{{\"startedAt\":\"{w.StartedAt.ToString("o", CultureInfo.InvariantCulture)}\",\"until\":\"{w.Until.ToString("o", CultureInfo.InvariantCulture)}\"}}\n";
        var tmp = FilePath + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, FilePath, overwrite: true);
            tmp = null;
        }
        finally
        {
            if (tmp != null) try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void DeleteFile()
    {
        if (FilePath == null) return;
        try { if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool Time(JsonElement r, string name, out DateTimeOffset t)
    {
        t = default;
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }
}
