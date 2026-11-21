namespace Wintrail.Tray;

/// <summary>
/// The timeline text files the tray app writes for "Open timeline" (they contain window titles and element names).
/// Deleted on exit, on sign-out / shutdown, after a purge, and at start (left over after a crash).
/// </summary>
public sealed class TrayTempFiles(string directory)
{
    public string Directory { get; } = directory;

    public static TrayTempFiles Default() => new(Path.Combine(Path.GetTempPath(), "wintrail"));

    public string TimelineFile(DateTimeOffset now)
    {
        System.IO.Directory.CreateDirectory(Directory);
        return Path.Combine(Directory, $"wintrail-{now:yyyy-MM-dd}.txt");
    }

    /// <summary>Deletes the directory; returns the error message when it could not (a file still open in an editor).</summary>
    public string? Clean()
    {
        try
        {
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }
}
