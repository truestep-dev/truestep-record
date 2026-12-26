namespace Truestep.Record.Collector.Sources.Lineage;

/// <summary>Which clipboard changes are lineage facts (pure; the clipboard source applies it).</summary>
public static class ClipboardLineage
{
    /// <summary>Capture / OCR tools and the clipboard history: their clipboard changes are recorded (formats and clipboard
    /// number only) even when they are not in the allow list — they carry no document content of their own.</summary>
    public static bool IsLineageTool(string? exe) =>
        ToolCatalog.IsCaptureOverlay(exe) || ToolCatalog.Of(exe)?.Role == "ocr" && !ToolCatalog.Of(exe)!.Exe.Equals("ONENOTE.EXE", StringComparison.OrdinalIgnoreCase)
        || ToolCatalog.IsHistoryOwner(exe) || exe == PrintScreenOwner;

    /// <summary>The pseudo owner of an ownerless image after a PrintScreen key (never the foreground application).</summary>
    public const string PrintScreenOwner = "PrintScreen";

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
            // the capture tool's own image; or, without an owner, the image of a pending PrintScreen
            if (ownerIsCapture) return ToolCatalog.Of(ownerExe)!.Exe;
            return ownerExe == null && pending?.Tool == PrintScreenOwner ? PrintScreenOwner : null;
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

    /// <summary>
    /// The clipboard user service owns what a packaged app puts on the clipboard through the WinRT clipboard API — the
    /// snipping overlay (ScreenClippingHost.exe) does, so does the clipboard history: the owner window is the service's
    /// OLE clipboard window (class <c>CLIPBRDWNDCLASS</c> in a <c>svchost.exe</c>). Such an owner says nothing about
    /// where the content came from (verified on Windows Server 2022, 2026-11-22). The same window class in any other
    /// process is that application's own OLE clipboard (Excel, Word) and is a real owner.
    /// </summary>
    public static bool IsDelegatedOwner(string? ownerExe, string? ownerClass) =>
        ownerExe != null && ownerClass == "CLIPBRDWNDCLASS"
        && Path.GetFileName(ownerExe.Replace('\\', '/')).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The tool a delegated clipboard change stands for: the capture tool whose capture is pending (its overlay
    /// just closed), never PrintScreen (that one is ownerless, not delegated). Null: treat the change as ownerless.</summary>
    public static string? DelegatedTool(PendingCapture? pending) =>
        pending != null && pending.Tool != PrintScreenOwner && ToolCatalog.IsCaptureOverlay(pending.Tool) ? pending.Tool : null;

    /// <summary>
    /// A clipboard change that holds no format at all (read completely): Excel empties and re-renders its delayed
    /// formats after a paste or a selection change, under a new number (2026-11-22, VM). It carries nothing a paste
    /// could use, so it is not recorded; its number is an alias of the content before it, so links never break.
    /// </summary>
    public static bool IsEmptyRender(IReadOnlyCollection<string> formats, string? partial) => partial == null && formats.Count == 0;

    /// <summary>The pending capture is this tool's and knows where it was taken (not the placeholder a Win+Shift+S key
    /// leaves until the overlay's release is handled).</summary>
    public static bool HasRegion(PendingCapture? pending, string tool) =>
        pending != null && pending.Tool.Equals(tool, StringComparison.OrdinalIgnoreCase) && pending.Mode != "unknown";

    /// <summary>A delegated change stands for the pending capture's tool only with what that tool produces: an image, or
    /// recognised text when the tool reads text (an OCR overlay, a capture tool's text action).</summary>
    public static bool DelegatedFits(string tool, bool bitmap, bool text) =>
        bitmap || text && (tool.Equals("PowerToys.TextExtractor.exe", StringComparison.OrdinalIgnoreCase) || ToolCatalog.Of(tool)?.AlsoOcr == true);

    /// <summary>How close an empty change must follow the content it is an alias of.</summary>
    public static readonly TimeSpan EmptyAliasWithin = TimeSpan.FromSeconds(2);

    /// <summary>An empty change is an alias of the content before it only when the same process owns both and it
    /// follows within <see cref="EmptyAliasWithin"/> (Excel re-rendering its own copy); otherwise it is dropped without
    /// an alias (a paste of an emptied clipboard links to nothing).</summary>
    public static bool AliasEmpty(int previousPid, DateTimeOffset? previousAt, int pid, DateTimeOffset t) =>
        pid != 0 && pid == previousPid && previousAt is { } at && t >= at && t - at <= EmptyAliasWithin;

    /// <summary>How long after a capture tool's delegated image the clipboard service's further changes are its
    /// re-renders (VM 2026-11-22: Win+Shift+S gave 670, the paste read 675 two seconds later).</summary>
    public static readonly TimeSpan DelegatedRenderWithin = TimeSpan.FromSeconds(5);

    /// <summary>A delegated change without a pending capture: an alias of the tool's image recorded just before (its
    /// re-render), or nothing.</summary>
    public static bool AliasDelegated(DateTimeOffset? lastDelegatedAt, DateTimeOffset t) =>
        lastDelegatedAt is { } at && t >= at && t - at <= DelegatedRenderWithin;
}
