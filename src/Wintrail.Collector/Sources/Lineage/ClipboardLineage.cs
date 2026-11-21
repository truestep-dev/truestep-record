namespace Wintrail.Collector.Sources.Lineage;

/// <summary>Which clipboard changes are lineage facts (pure; the clipboard source applies it).</summary>
public static class ClipboardLineage
{
    /// <summary>Capture / OCR tools and the clipboard history: their clipboard changes are recorded (formats and clipboard
    /// number only) even when they are not in the allow list — they carry no document content of their own.</summary>
    public static bool IsLineageTool(string? exe) =>
        ToolCatalog.IsCaptureOverlay(exe) || ToolCatalog.Of(exe)?.Role == "ocr" && !ToolCatalog.Of(exe)!.Exe.Equals("ONENOTE.EXE", StringComparison.OrdinalIgnoreCase)
        || ToolCatalog.IsHistoryOwner(exe);

    /// <summary>
    /// The tool of the screen capture that this clipboard change completes, or null: an image owned by a capture tool,
    /// or any image while a capture is pending (PrintScreen puts it there without a tool); recognised text owned by an
    /// OCR overlay (PowerToys Text Extractor, a capture tool's text action) — the capture of the region it read.
    /// </summary>
    public static string? CaptureFor(PendingCapture? pending, string? ownerExe, bool bitmap, bool text)
    {
        bool ownerIsCapture = ToolCatalog.IsCaptureOverlay(ownerExe);
        if (bitmap)
        {
            if (ownerIsCapture) return ToolCatalog.Of(ownerExe)!.Exe;
            return pending?.Tool;
        }
        if (text && ownerIsCapture)
        {
            var tool = ToolCatalog.Of(ownerExe)!;
            bool ocr = tool.Exe.Equals("PowerToys.TextExtractor.exe", StringComparison.OrdinalIgnoreCase)
                       || tool.AlsoOcr && pending != null && pending.Tool.Equals(tool.Exe, StringComparison.OrdinalIgnoreCase);
            return ocr ? tool.Exe : null;
        }
        return null;
    }
}
