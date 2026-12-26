namespace Truestep.Record.Tray;

/// <summary>
/// The text files the tray app writes for "Open timeline" and the observation quality report (they contain window titles and element names).
/// Deleted on exit, on sign-out / shutdown, after a purge, and at start (left over after a crash).
/// </summary>
public sealed class TrayTempFiles(string directory)
{
    public string Directory { get; } = directory;

    public static TrayTempFiles Default() => new(Path.Combine(Path.GetTempPath(), "truestep-record"));

    public string TimelineFile(DateTimeOffset now)
    {
        System.IO.Directory.CreateDirectory(Directory);
        return Path.Combine(Directory, $"truestep-record-{now:yyyy-MM-dd}.txt");
    }

    /// <summary>The observation quality report of a recording (docs/quality.md), next to the timeline files.</summary>
    public string QualityFile(string recordingId)
    {
        if (recordingId.Length == 0 || !recordingId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ArgumentException($"not a recording id: {recordingId}", nameof(recordingId));
        System.IO.Directory.CreateDirectory(Directory);
        return Path.Combine(Directory, $"truestep-record-quality-{recordingId}.txt");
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
