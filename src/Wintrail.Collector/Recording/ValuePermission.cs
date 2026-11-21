using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wintrail.Collector.Recording;

/// <summary>A period during which the user allowed typed values to be recorded as text.</summary>
public sealed record ValueWindow(DateTimeOffset StartedAt, DateTimeOffset Until)
{
    public bool Contains(DateTimeOffset t) => t >= StartedAt && t < Until;
    public TimeSpan Remaining(DateTimeOffset now) => Until > now ? Until - now : TimeSpan.Zero;
}

/// <summary>
/// The user's time-boxed permission to record typed values ("record values for 5 / 15 / 30 minutes"). Shared by the
/// tray app, <c>wintrail values</c>, <c>wintrail record --values-for</c> and the recorder through <c>values.json</c> in
/// the data directory (like the pause flag). It is never on by default and fails closed: a missing, unreadable or
/// expired file means "off".
/// <para>The running recorder polls it once a second (<see cref="Read"/>), writes <c>values_on</c> / <c>values_off</c>
/// events at its edges and then publishes the state it acts on with <see cref="Apply"/>: <see cref="Active"/> and
/// <see cref="Changed"/> are that state, which sources (and other readers such as the browser source) use. The
/// recorder ends the permission when it starts or stops, on pause, and on session lock, sign-out, sleep or disconnect
/// — so it never survives any of them.</para>
/// </summary>
public sealed class ValuePermission(string root)
{
    /// <summary>Durations offered by the tray menu.</summary>
    public static IReadOnlyList<int> MinuteChoices { get; } = [5, 15, 30];

    /// <summary>Longest permission that can be asked for.</summary>
    public const int MaxMinutes = 60;

    public string FilePath { get; } = Path.Combine(root, "values.json");

    private volatile ValueWindow? _active;

    /// <summary>The window the recorder currently acts on (published with <see cref="Apply"/>), or null.</summary>
    public ValueWindow? Active => _active;

    /// <summary>True while the recorder records values as text (the state published by <see cref="Apply"/>).</summary>
    public bool IsActive => _active is { } w && w.Until > DateTimeOffset.Now;

    /// <summary>Raised (on the recorder's thread) when the published state changes: the new window, or null.</summary>
    public event EventHandler<ValueWindow?>? Changed;

    /// <summary>Starts (or restarts) the permission for <paramref name="minutes"/> (1 .. <see cref="MaxMinutes"/>).
    /// Atomic file write, like the pause flag.</summary>
    public ValueWindow Start(int minutes, DateTimeOffset now)
    {
        if (minutes < 1 || minutes > MaxMinutes) throw new ArgumentOutOfRangeException(nameof(minutes), minutes, $"1..{MaxMinutes} minutes");
        var w = new ValueWindow(now, now.AddMinutes(minutes));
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
        return w;
    }

    /// <summary>Ends the permission now (deletes the file). Never throws for a missing file.</summary>
    public void Stop()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The permission as written in the file: null when there is none, it is unreadable, or it has expired
    /// at <paramref name="now"/> (fails closed). A window longer than <see cref="MaxMinutes"/> or starting in the
    /// future is treated as damaged (off).</summary>
    public ValueWindow? Read(DateTimeOffset now)
    {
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

    private static bool Time(JsonElement r, string name, out DateTimeOffset t)
    {
        t = default;
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }

    /// <summary>Publishes the state the recorder acts on (called by the recorder only, after writing the edge event).</summary>
    public void Apply(ValueWindow? window)
    {
        var old = _active;
        _active = window;
        if (old != window) Changed?.Invoke(this, window);
    }

    /// <summary>Whether a value observed at <paramref name="t"/> may be recorded as text (inside the published window).</summary>
    public bool AllowsAt(DateTimeOffset t) => _active is { } w && w.Contains(t);
}
