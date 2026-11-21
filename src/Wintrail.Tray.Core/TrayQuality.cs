using System.Text;
using Wintrail.Render;
using Wintrail.Store;

namespace Wintrail.Tray;

/// <summary>The observation quality report of a recording that just stopped (docs/quality.md): what the tray app shows
/// as a balloon ("観測品質: n 件の要確認") and opens as a text file.</summary>
public sealed record QualityNotice(string RecordingId, int Count, string Text);

public static class TrayQuality
{
    /// <summary>The report of <paramref name="recordingId"/> in <paramref name="lang"/> ("ja" / "en"), or null when the
    /// recording is unknown or has nothing to check.</summary>
    public static QualityNotice? Check(IRecordingReader reader, string recordingId, string lang)
    {
        if (!reader.Exists(recordingId)) return null;
        var events = reader.ReadEvents(recordingId);
        var r = Quality.QualityReport.Build(recordingId, events.Lines, reader.ReadElementsJson(recordingId), lang, events.Unreadable);
        return r.Count == 0 ? null : new QualityNotice(recordingId, r.Count, r.Text);
    }

    /// <summary>Writes the report as a text file in the tray app's temporary directory (deleted on exit, sign-out and
    /// purge, like the timeline files: it holds element names) and returns its path.</summary>
    public static string Write(TrayTempFiles temp, QualityNotice notice)
    {
        var path = temp.QualityFile(notice.RecordingId);
        File.WriteAllText(path, notice.Text.Replace("\n", "\r\n") + "\r\n", new UTF8Encoding(true));
        return path;
    }
}
