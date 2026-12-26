using System.Text;
using Truestep.Record.Render;
using Truestep.Record.Store;

namespace Truestep.Record.Tray;

/// <summary>The observation quality report of a recording that just stopped (docs/quality.md): what the tray app shows
/// as a balloon ("観測品質: n 件の要確認") and opens as a text file.</summary>
public sealed record QualityNotice(string RecordingId, int Count, string Text);

public static class TrayQuality
{
    /// <summary>Rows per kind in the tray's report; the rest is counted ("… n more").</summary>
    public const int MaxRowsPerKind = 20;

    /// <summary>The report of <paramref name="recordingId"/> in <paramref name="lang"/> ("ja" / "en") — only the part
    /// since its last start — or null when the recording is unknown or has nothing to check.</summary>
    public static QualityNotice? Check(IRecordingReader reader, string recordingId, string lang)
    {
        if (!reader.Exists(recordingId)) return null;
        var events = reader.ReadEvents(recordingId);
        var r = Quality.QualityReport.Build(recordingId, events.Lines, reader.ReadElementsJson(recordingId), lang, events.Unreadable,
            lastSegmentOnly: true, maxRowsPerKind: MaxRowsPerKind);
        return r.Count == 0 ? null : new QualityNotice(recordingId, r.Count, r.Text);
    }

    /// <summary>Writes the report as a text file in the tray app's temporary directory (deleted on exit, sign-out and
    /// purge, like the timeline files: it holds element names) and returns its path. Reports of earlier recordings are
    /// deleted first, so at most one is left behind.</summary>
    public static string Write(TrayTempFiles temp, QualityNotice notice)
    {
        var path = temp.QualityFile(notice.RecordingId);
        DeleteOthers(temp, path);
        File.WriteAllText(path, notice.Text.Replace("\n", "\r\n") + "\r\n", new UTF8Encoding(true));
        return path;
    }

    /// <summary>Deletes the quality reports in the temp directory except <paramref name="keep"/> (null = all).</summary>
    public static void DeleteOthers(TrayTempFiles temp, string? keep = null)
    {
        if (!Directory.Exists(temp.Directory)) return;
        foreach (var f in Directory.EnumerateFiles(temp.Directory, "truestep-record-quality-*.txt"))
        {
            if (keep != null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // open in an editor: deleted on exit
        }
    }
}
