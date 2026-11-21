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

/// <summary>A period during which typed values may be recorded as text. <see cref="Id"/> identifies one grant (its
/// <c>values_on</c> / <c>values_off</c> markers carry it as <c>subject.ref</c> <c>"v-&lt;id&gt;"</c>).</summary>
public sealed record ValueWindow(DateTimeOffset StartedAt, DateTimeOffset Until, string Id = "")
{
    public bool Contains(DateTimeOffset t) => t >= StartedAt && t < Until;
    public TimeSpan Remaining(DateTimeOffset now) => Until > now ? Until - now : TimeSpan.Zero;
    /// <summary>The markers' <c>subject.ref</c>.</summary>
    public string Ref => "v-" + (Id.Length > 0 ? Id : "0");

    /// <summary>How <c>values_off</c> writes the window's start ("…; from 2026/12/01 09:00:00.500 +09:00"): no run of
    /// 7 digits, so the privacy filter's number rule leaves it alone.</summary>
    public const string StartFormat = "yyyy/MM/dd HH:mm:ss.fff zzz";

    /// <summary>The start written in a <c>values_off</c> reason, or null.</summary>
    public static DateTimeOffset? StartFromReason(string? reason)
    {
        int i = reason?.IndexOf("from ", StringComparison.Ordinal) ?? -1;
        return i >= 0 && DateTimeOffset.TryParseExact(reason![(i + 5)..].Trim(), StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }
}

/// <summary>What <c>values.json</c> says: a window (open), or a tombstone of the window that was ended (and when).</summary>
public sealed record ValueFileState(string Id, DateTimeOffset StartedAt, DateTimeOffset Until, bool Ended, DateTimeOffset? EndedAt);

/// <summary>
/// <see cref="IValuePermission"/>: one window at a time, thread-safe. Created with a data directory
/// (<see cref="ValuePermission(string)"/>, as <c>RecordingStore.Values</c> does) it is also kept in <c>values.json</c>
/// there, so <c>wintrail values --for</c> / <c>--stop</c> in another process reach the running recorder, which follows
/// the file with <see cref="Sync"/>.
/// <para>The file is never deleted: every grant gets a unique id, and ending a window atomically overwrites it with a
/// tombstone (<c>"state": "ended"</c>, the end time). A window this process has ended — or one that started before the
/// last end (pause, lock, stop) this process saw — is never adopted again, so a failed write, a stale reader or a race
/// with a lock cannot bring a window back. Windows are trusted for at most <see cref="MaxMinutes"/> from their start.</para>
/// </summary>
public sealed class ValuePermission : IValuePermission
{
    /// <summary>Durations offered by the tray menu.</summary>
    public static IReadOnlyList<int> MinuteChoices { get; } = [5, 15, 30];

    /// <summary>Longest window that can be asked for (and that a window read from the file is trusted for).</summary>
    public const int MaxMinutes = 60;

    private static readonly TimeSpan Max = TimeSpan.FromMinutes(MaxMinutes);
    private readonly Lock _lock = new();
    private readonly Lock _ops = new(); // Grant and End one at a time: an End after a Grant wins
    private ValueFileState? _pendingTombstone; // an End whose tombstone could not be written yet
    private DateTimeOffset _from = DateTimeOffset.MaxValue, _until = DateTimeOffset.MinValue;
    private string _id = "";
    private bool _grantedHere;
    private readonly HashSet<string> _ended = [];
    private DateTimeOffset _lastEnd = DateTimeOffset.MinValue;

    /// <summary>In memory only (tests, a host that owns the window itself).</summary>
    public ValuePermission() { }

    /// <summary>Also kept in <c>values.json</c> under <paramref name="root"/>.</summary>
    public ValuePermission(string root) => FilePath = Path.Combine(root, "values.json");

    /// <summary><c>values.json</c>, or null for an in-memory permission.</summary>
    public string? FilePath { get; }

    public event EventHandler? Changed;

    /// <summary>Opens a window of <paramref name="duration"/> (at most <see cref="MaxMinutes"/>) from <paramref name="now"/>.
    /// Throws <see cref="IOException"/> / <see cref="UnauthorizedAccessException"/> — with nothing opened — when
    /// <c>values.json</c> cannot be written.</summary>
    public void Grant(TimeSpan duration, DateTimeOffset now)
    {
        if (duration > Max) duration = Max;
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        lock (_ops)
        {
            WriteState(new ValueFileState(id, now, now + duration, false, null));
            lock (_lock) { _from = now; _until = now + duration; _id = id; _grantedHere = true; _pendingTombstone = null; }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Ends the window at <paramref name="now"/> (pause, lock, the user's choice), and any window
    /// <c>values.json</c> holds that this process has not adopted yet. Never throws. False when the tombstone could
    /// not be written: the window is still ended in this process (never adopted again here), and
    /// <see cref="Sync"/> retries the tombstone until it is written.</summary>
    public bool End(DateTimeOffset now)
    {
        bool written = true;
        lock (_ops)
        {
            lock (_lock)
            {
                if (_until > now) _until = now;
                if (now > _lastEnd) _lastEnd = now;
                if (_id.Length > 0) _ended.Add(_id);
            }
            if (FilePath != null)
            {
                ValueFileState? f = null;
                try
                {
                    f = ReadState();
                    if (f is { Ended: false })
                    {
                        lock (_lock) _ended.Add(f.Id);
                        f = f with { Ended = true, EndedAt = now < f.StartedAt ? f.StartedAt : now };
                        WriteState(f);
                    }
                    lock (_lock) _pendingTombstone = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    written = false;
                    if (f != null) lock (_lock) _pendingTombstone = f with { Ended = true, EndedAt = now < f.StartedAt ? f.StartedAt : now };
                }
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return written;
    }

    /// <summary>Whether this process has ended the window with id <paramref name="id"/>.</summary>
    public bool EndedHere(string id) { lock (_lock) return _ended.Contains(id); }

    public bool IsActive(DateTimeOffset at) { lock (_lock) return at >= _from && at < _until; }

    public DateTimeOffset? ExpiresAt { get { lock (_lock) return _until == DateTimeOffset.MinValue ? null : _until; } }

    /// <summary>Start of the current (or last) window; null when none was opened.</summary>
    public DateTimeOffset? StartedAt { get { lock (_lock) return _from == DateTimeOffset.MaxValue ? null : _from; } }

    /// <summary>The window open at <paramref name="now"/>, or null.</summary>
    public ValueWindow? Current(DateTimeOffset now)
    {
        lock (_lock) return now >= _from && now < _until ? new ValueWindow(_from, _until, _id) : null;
    }

    /// <summary>Whether the open window was granted by this process (not adopted from <c>values.json</c>).</summary>
    public bool GrantedHere(DateTimeOffset now) { lock (_lock) return _grantedHere && now >= _from && now < _until; }

    /// <summary>Opens a window of <paramref name="minutes"/> (1 .. <see cref="MaxMinutes"/>).</summary>
    public ValueWindow Start(int minutes, DateTimeOffset now)
    {
        if (minutes < 1 || minutes > MaxMinutes) throw new ArgumentOutOfRangeException(nameof(minutes), minutes, $"1..{MaxMinutes} minutes");
        Grant(TimeSpan.FromMinutes(minutes), now);
        return Current(now)!;
    }

    /// <summary>Ends the window now (<see cref="End"/> with the current time); false when the tombstone could not be written.</summary>
    public bool Stop() => End(DateTimeOffset.Now);

    /// <summary>The open window <c>values.json</c> holds (possibly written by another process), or null: none, a
    /// tombstone, unreadable, expired at <paramref name="now"/>, started more than <see cref="MaxMinutes"/> ago or in the
    /// future. Its end is capped at <see cref="MaxMinutes"/> after its start. Always null for an in-memory permission.</summary>
    public ValueWindow? Read(DateTimeOffset now)
    {
        ValueFileState? f;
        try { f = ReadState(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return Trusted(f, now);
    }

    private static ValueWindow? Trusted(ValueFileState? f, DateTimeOffset now)
    {
        if (f == null || f.Ended) return null;
        if (f.StartedAt > now.AddMinutes(1) || f.StartedAt < now - Max) return null;
        var until = f.Until - f.StartedAt > Max ? f.StartedAt + Max : f.Until;
        return until > now && until > f.StartedAt ? new ValueWindow(f.StartedAt, until, f.Id) : null;
    }

    /// <summary>The recorder's poll: follows <c>values.json</c>. Adopts a window granted by another process only when
    /// this process has not ended it and it started after the last end this process saw (pause, lock, stop); ends the
    /// current window when the file holds its tombstone (at the tombstone's end time), another window, or nothing
    /// readable. A read that fails for a moment (sharing) changes nothing. No-op for an in-memory permission.</summary>
    public void Sync(DateTimeOffset now)
    {
        if (FilePath == null) return;
        ValueFileState? pending;
        lock (_lock) pending = _pendingTombstone;
        if (pending != null)
        {
            // an earlier End could not write its tombstone: retry until it is written
            try
            {
                lock (_ops) WriteState(pending);
                lock (_lock) if (ReferenceEquals(_pendingTombstone, pending)) _pendingTombstone = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        ValueFileState? f;
        try { f = ReadState(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var cur = Current(now);
        var open = Trusted(f, now);
        bool changed = false;
        lock (_lock)
        {
            if (cur != null && (open == null || open.Id != cur.Id))
            {
                // stopped elsewhere: at its stop time; replaced by a renewal: where the new window starts; else now
                var end = f is { Ended: true, EndedAt: { } at } && f.Id == cur.Id ? at
                    : open != null && open.StartedAt < now ? open.StartedAt : now;
                if (end < _from) end = _from;
                if (_until > end) _until = end;
                if (open == null && end > _lastEnd) _lastEnd = end; // a renewal is not an end that bars the new window
                _ended.Add(cur.Id);
                changed = true;
            }
            if (open != null && open.Id != _id && !_ended.Contains(open.Id) && open.StartedAt > _lastEnd)
            {
                _from = open.StartedAt; _until = open.Until; _id = open.Id; _grantedHere = false;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Reads <c>values.json</c> with full sharing (a writer can replace it meanwhile). Null when it does not
    /// exist or does not parse.</summary>
    public ValueFileState? ReadState()
    {
        if (FilePath == null || !File.Exists(FilePath)) return null;
        string text;
        try
        {
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            text = sr.ReadToEnd();
        }
        catch (FileNotFoundException) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (!Time(r, "startedAt", out var start) || !Time(r, "until", out var until)) return null;
            var id = r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
            bool ended = r.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "ended";
            DateTimeOffset? endedAt = Time(r, "endedAt", out var e) ? e : null;
            return new ValueFileState(id, start, until, ended, endedAt);
        }
        catch (JsonException) { return null; }
    }

    private void WriteState(ValueFileState s)
    {
        if (FilePath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string T(DateTimeOffset t) => t.ToString("o", CultureInfo.InvariantCulture);
        var text = $"{{\"id\":\"{s.Id}\",\"state\":\"{(s.Ended ? "ended" : "open")}\",\"startedAt\":\"{T(s.StartedAt)}\",\"until\":\"{T(s.Until)}\""
                   + (s.EndedAt is { } e ? $",\"endedAt\":\"{T(e)}\"" : "") + "}\n";
        var tmp = FilePath + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)) + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, FilePath, overwrite: true); // atomic replace: a reader sees the old or the new state
            tmp = null;
        }
        finally
        {
            if (tmp != null) try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool Time(JsonElement r, string name, out DateTimeOffset t)
    {
        t = default;
        return r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
    }
}
