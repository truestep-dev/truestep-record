using System.Collections.Concurrent;
using System.Diagnostics;

namespace Truestep.Record.Com;

/// <summary>
/// Live-count registry for <see cref="ComRef{T}"/> and <see cref="ComScope"/>. Counting is always on (cheap);
/// creation stack traces are recorded only in DEBUG builds of Truestep.Record.Com. At process exit (see <see cref="ReportLeaks"/>)
/// and in unit tests, the live count must be zero; offenders are printed with where they were created.
/// </summary>
public static class ComLeakTracker
{
    public sealed record Entry(long Id, string Kind, string Origin, int ThreadId, DateTime CreatedUtc, string? Stack);

    private static readonly ConcurrentDictionary<long, Entry> Live = new();
    private static long _nextId;
    private static long _created;
    private static long _releaseErrors;
    private static string? _lastReleaseError;

#if DEBUG
    public const bool StacksEnabled = true;
#else
    public const bool StacksEnabled = false;
#endif

    public static int LiveCount => Live.Count;
    public static long Created => Interlocked.Read(ref _created);

    /// <summary>Releases that hit an already-separated RCW (= someone FinalReleased a shared RCW). Must stay 0.</summary>
    public static long ReleaseErrors => Interlocked.Read(ref _releaseErrors);
    public static string? LastReleaseError => _lastReleaseError;

    internal static long Register(string kind, string origin)
    {
        long id = Interlocked.Increment(ref _nextId);
        Interlocked.Increment(ref _created);
        string? stack = null;
#if DEBUG
        stack = new StackTrace(2, true).ToString();
#endif
        Live[id] = new Entry(id, kind, origin, Environment.CurrentManagedThreadId, DateTime.UtcNow, stack);
        return id;
    }

    internal static void Unregister(long id) => Live.TryRemove(id, out _);

    internal static void RecordReleaseError(Exception ex)
    {
        Interlocked.Increment(ref _releaseErrors);
        _lastReleaseError = ex.Message;
    }

    /// <summary>Entries still alive, optionally only those registered after <paramref name="sinceId"/> (see <see cref="Mark"/>).</summary>
    public static IReadOnlyList<Entry> Snapshot(long sinceId = 0) =>
        Live.Values.Where(e => e.Id > sinceId).OrderBy(e => e.Id).ToList();

    /// <summary>Current high-water id; pass to <see cref="Snapshot"/> to look only at objects created afterwards.</summary>
    public static long Mark() => Interlocked.Read(ref _nextId);

    /// <summary>Writes one block per live entry (kind, origin, thread, creation stack in DEBUG). Returns the leak count.</summary>
    public static int ReportLeaks(TextWriter w, long sinceId = 0)
    {
        var leaks = Snapshot(sinceId);
        foreach (var e in leaks)
        {
            w.WriteLine($"[com-leak] #{e.Id} {e.Kind} origin={e.Origin} thread={e.ThreadId} created={e.CreatedUtc:O}");
            if (e.Stack != null)
                foreach (var line in e.Stack.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(12))
                    w.WriteLine("[com-leak]     " + line.TrimEnd());
        }
        w.WriteLine($"[com-leak] summary live={leaks.Count} created={Created} releaseErrors={ReleaseErrors} stacks={StacksEnabled}");
        return leaks.Count;
    }

    /// <summary>Throws if anything created after <paramref name="sinceId"/> is still alive (unit tests).</summary>
    public static void AssertNoLeaks(long sinceId = 0)
    {
        var leaks = Snapshot(sinceId);
        if (leaks.Count == 0) return;
        var sw = new StringWriter();
        ReportLeaks(sw, sinceId);
        throw new InvalidOperationException($"{leaks.Count} COM reference(s) leaked:\n{sw}");
    }
}
