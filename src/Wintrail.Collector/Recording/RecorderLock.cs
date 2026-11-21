namespace Wintrail.Collector.Recording;

/// <summary>
/// One recorder per data directory: <c>recorder.lock</c> is held open without sharing for as long as a recorder runs
/// (the OS releases it when the process ends, so a crash never leaves a stale lock). The file itself stays.
/// </summary>
public sealed class RecorderLock : IDisposable
{
    public const string FileName = "recorder.lock";
    private readonly FileStream _file;

    private RecorderLock(FileStream file) => _file = file;

    public static string PathFor(string root) => Path.Combine(root, FileName);

    /// <summary>Takes the lock, or returns null when another recorder holds it.</summary>
    public static RecorderLock? TryAcquire(string root)
    {
        Directory.CreateDirectory(root);
        try
        {
            var fs = new FileStream(PathFor(root), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new RecorderLock(fs);
        }
        catch (IOException) { return null; }
    }

    /// <summary>True while a recorder holds the lock (probes by taking it briefly).</summary>
    public static bool IsHeld(string root)
    {
        if (!File.Exists(PathFor(root))) return false;
        using var probe = TryAcquire(root);
        return probe == null;
    }

    public void Dispose() => _file.Dispose();
}
