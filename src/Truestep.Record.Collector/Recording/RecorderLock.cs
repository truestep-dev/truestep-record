namespace Truestep.Record.Collector.Recording;

/// <summary>
/// One recorder per data directory: <c>recorder.lock</c> is held open without sharing for as long as a recorder runs
/// (the OS releases it when the process ends, so a crash never leaves a stale lock). The file itself stays.
/// <para>A second file, <c>recorder.lock.held</c>, is also held open without sharing by the recorder, and only by
/// it: <see cref="IsHeld"/> probes that one, so a probe never takes (and never blocks) <c>recorder.lock</c> itself —
/// a recorder starting at the same moment is never told the directory is busy because of a probe.</para>
/// </summary>
public sealed class RecorderLock : IDisposable
{
    public const string FileName = "recorder.lock";
    public const string MarkerFileName = "recorder.lock.held";
    private readonly FileStream _file;
    private readonly FileStream? _marker;

    private RecorderLock(FileStream file, FileStream? marker) { _file = file; _marker = marker; }

    public static string PathFor(string root) => Path.Combine(root, FileName);
    public static string MarkerPathFor(string root) => Path.Combine(root, MarkerFileName);

    /// <summary>How long <see cref="TryAcquire"/> waits for a probe that has the marker open (microseconds, normally).</summary>
    internal static TimeSpan MarkerWait { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Takes the lock, or returns null when another recorder holds it.</summary>
    public static RecorderLock? TryAcquire(string root)
    {
        Directory.CreateDirectory(root);
        FileStream? fs = null;
        try
        {
            try { fs = new FileStream(PathFor(root), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return null; }
            var held = new RecorderLock(fs, OpenMarker(root));
            fs = null;
            return held;
        }
        finally
        {
            fs?.Dispose();
        }
    }

    /// <summary>The lock is ours, so the marker can only be open by a probe of <see cref="IsHeld"/>, which closes it at
    /// once: retry briefly. Null if it still cannot be opened (still the one recorder; IsHeld just cannot see it).</summary>
    private static FileStream? OpenMarker(string root)
    {
        var until = DateTime.UtcNow + MarkerWait;
        while (true)
        {
            try { return new FileStream(MarkerPathFor(root), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(1); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>True while a recorder holds the lock. Never touches <c>recorder.lock</c>: it opens the marker file
    /// shared, which fails only while a recorder holds it exclusively.</summary>
    public static bool IsHeld(string root)
    {
        try
        {
            using var probe = new FileStream(MarkerPathFor(root), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return true; } // sharing violation: a recorder has it open exclusively
    }

    public void Dispose()
    {
        _marker?.Dispose();
        _file.Dispose();
    }
}
