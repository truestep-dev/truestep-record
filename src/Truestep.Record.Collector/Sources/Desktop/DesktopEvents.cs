using System.Globalization;
using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Facts about a top-level window, captured cheaply (class, title, process) when the event arrived.</summary>
public sealed record WindowFact(long Hwnd, string? ClassName, string? Title, RawApp? App, long OwnerHwnd = 0, bool? OwnerDisabled = null);

/// <summary>A child of a dialog as UIA reported it (control type id + name). Only direct children are queried.</summary>
public readonly record struct DialogChild(int ControlTypeId, string? Name);

/// <summary>Where a dialog's buttons and texts are.</summary>
public static class DialogContent
{
    /// <summary>Deep search limits: levels below the dialog and container nodes visited.</summary>
    public const int DeepMaxDepth = 4, DeepMaxNodes = 50;

    /// <summary>Containers the deep search steps into. Lists, trees, grids and documents are never entered (Explorer's
    /// file list can hold thousands of items).</summary>
    public static bool IsSearchContainer(int controlTypeId) =>
        controlTypeId is UiaIds.PaneType or UiaIds.WindowType or 50026 /*Group*/ or 50025 /*Custom*/ or 50021 /*ToolBar*/;

    /// <summary>
    /// Buttons of a dialog whose direct children have none (TaskDialog, Explorer's Save As): breadth-first over container
    /// children, at most <see cref="DeepMaxDepth"/> levels and <see cref="DeepMaxNodes"/> containers, one children-only
    /// query per container. Off the event path (dialog enrichment worker, with a timeout).
    /// </summary>
    public static List<string> DeepButtons<TNode>(TNode root, Func<TNode, IReadOnlyList<(TNode node, DialogChild info)>> children)
    {
        var buttons = new List<string>();
        var level = new List<TNode> { root };
        int visited = 0;
        for (int depth = 0; depth < DeepMaxDepth && level.Count > 0; depth++)
        {
            var next = new List<TNode>();
            foreach (var n in level)
            {
                if (++visited > DeepMaxNodes) return buttons;
                foreach (var (child, info) in children(n))
                {
                    if (info.ControlTypeId == UiaIds.ButtonType)
                    {
                        if (!string.IsNullOrWhiteSpace(info.Name) && buttons.Count < DesktopEvents.MaxDialogItems) buttons.Add(info.Name);
                    }
                    else if (IsSearchContainer(info.ControlTypeId)) next.Add(child);
                }
            }
            level = next;
        }
        return buttons;
    }

    /// <summary>How many lone containers to step into (Office dialogs: Pane → Window → Pane → buttons).</summary>
    public const int MaxDescent = 3;

    /// <summary>
    /// A #32770 dialog has its buttons and texts as direct children. Office's NUIDialog and WPF windows wrap them in a
    /// single container pane: when the children have no button or text and exactly one container (Pane / Window /
    /// Group / Custom), return its index to query its children next (one more children-only query, not a tree walk);
    /// otherwise -1.
    /// </summary>
    public static int LoneContainer(IReadOnlyList<DialogChild> children)
    {
        if (children.Any(c => c.ControlTypeId is UiaIds.ButtonType or UiaIds.TextType)) return -1;
        int found = -1;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i].ControlTypeId is UiaIds.PaneType or UiaIds.WindowType or 50026 /*Group*/ or 50025 /*Custom*/)
            {
                if (found >= 0) return -1;
                found = i;
            }
        }
        return found;
    }
}

/// <summary>
/// Builders from captured facts to <see cref="RawEvent"/>s and schema payloads. Pure (no Windows calls), so the mapping
/// from what the OS reported to what is written is unit-tested on any platform.
/// </summary>
public static class DesktopEvents
{
    public const int MaxDialogItems = 30;

    public static string Hex(long hwnd) => "0x" + hwnd.ToString("X", CultureInfo.InvariantCulture);

    public static JsonObject WindowPayload(long hwnd, string? ownerRef = null, bool? modal = null)
    {
        var o = new JsonObject { ["kind"] = "Window", ["hwnd"] = Hex(hwnd) };
        if (ownerRef != null) o["ownerRef"] = ownerRef;
        if (modal != null) o["modal"] = modal.Value;
        return o;
    }

    /// <summary>Dialog payload: buttons = Button children, text = Text children (non-blank names, at most
    /// <see cref="MaxDialogItems"/> in total), owner = the owning application, modal = the owner is disabled; icon and
    /// defaultButton (replay facts) when they could be read — a message box with a single button has that button as its
    /// default (<see cref="DialogFacts.DefaultButton"/>).</summary>
    public static JsonObject DialogPayload(string? title, string? className, IEnumerable<DialogChild> children, RawApp? owner, bool? modal,
        DialogQuery facts = default)
    {
        children = children as IReadOnlyCollection<DialogChild> ?? children.ToList();
        string? icon = facts.Icon;
        string? defaultButton = className == "#32770" ? DialogFacts.DefaultButton(facts, (IReadOnlyCollection<DialogChild>)children) : facts.DefaultButton;
        var buttons = new JsonArray();
        var text = new JsonArray();
        foreach (var c in children.Take(MaxDialogItems))
        {
            if (string.IsNullOrWhiteSpace(c.Name)) continue;
            if (c.ControlTypeId == UiaIds.ButtonType) buttons.Add(c.Name);
            else if (c.ControlTypeId == UiaIds.TextType) text.Add(c.Name);
        }
        var o = new JsonObject { ["kind"] = "Dialog" };
        if (!string.IsNullOrEmpty(title)) o["title"] = title;
        if (!string.IsNullOrEmpty(className)) o["className"] = className;
        o["buttons"] = buttons;
        o["text"] = text;
        if (owner != null)
        {
            var ow = new JsonObject { ["pid"] = owner.Pid, ["exe"] = owner.Exe };
            if (!string.IsNullOrEmpty(owner.Title)) ow["title"] = owner.Title;
            o["owner"] = ow;
        }
        if (modal != null) o["modal"] = modal.Value;
        if (icon != null) o["icon"] = icon;
        if (!string.IsNullOrWhiteSpace(defaultButton)) o["defaultButton"] = defaultButton;
        return o;
    }

    /// <summary>A window / dialog event. <c>window_show</c> of a <c>#32770</c> window becomes <c>dialog_open</c>; dialog
    /// subjects get <c>d</c> refs. Window and dialog subjects have no topLevelRef (they are the top level).</summary>
    public static RawEvent Window(string source, DateTimeOffset t, string verb, WindowFact w, RefRegistry refs,
        IEnumerable<DialogChild>? dialogChildren = null, RawApp? owner = null, DialogQuery dialogFacts = default)
    {
        bool dialog = verb is "dialog_open" or "dialog_close" || refs.IsDialog(w.Hwnd) || WinEventMap.IsDialogClass(w.ClassName);
        if (dialog && verb == "window_show") verb = "dialog_open";
        var r = refs.TopLevel(w.Hwnd, dialog);
        var subject = new RawSubject(dialog ? "Dialog" : "Window")
        {
            Ref = r, Name = string.IsNullOrEmpty(w.Title) ? null : w.Title, ClassName = string.IsNullOrEmpty(w.ClassName) ? null : w.ClassName,
        };
        string? ownerRef = w.OwnerHwnd != 0 ? refs.TopLevel(w.OwnerHwnd) : null;
        JsonObject payload = verb is "dialog_open" or "dialog_close"
            ? DialogPayload(w.Title, w.ClassName, dialogChildren ?? [], owner, w.OwnerDisabled, dialogFacts)
            : WindowPayload(w.Hwnd, ownerRef, w.OwnerHwnd != 0 ? w.OwnerDisabled : null);
        return new RawEvent(source, t, verb, subject)
        {
            App = w.App,
            Payload = payload,
            After = verb == "title_change" && !string.IsNullOrEmpty(w.Title) ? new RawValue.Label(w.Title) : null,
        };
    }

    /// <summary>The subject of an element event; also records the element's descriptor in <paramref name="refs"/>.</summary>
    public static RawSubject ElementSubject(ElementInfo info, RefRegistry refs, string? topLevelRef, string? topLevelExe,
        string? topLevelClass = null, string? topLevelTitle = null)
    {
        var controlType = info.ControlTypeId != 0 ? info.ControlType ?? UiaIds.ControlTypeName(info.ControlTypeId) : null;
        var name = ValuePolicy.LabelName(info); // the name of an edit / document / value element may be its content
        var description = topLevelExe == null ? null
            : new ElementDescription(info.AutomationId, name, controlType, info.ClassName, info.FrameworkId, null, topLevelExe, topLevelClass, topLevelTitle, TopLevelPid: info.Pid);
        var r = refs.Element(info, description);
        return new RawSubject("Element")
        {
            Ref = r, TopLevelRef = topLevelRef, Name = name, ControlType = controlType,
            AutomationId = string.IsNullOrEmpty(info.AutomationId) ? null : info.AutomationId,
            ClassName = string.IsNullOrEmpty(info.ClassName) ? null : info.ClassName,
            Path = refs.PathOf(r),
            WebContent = refs.IsWebContent(r),
            IsSelected = controlType == "TabItem" ? info.IsSelected : null,
        };
    }

    public static JsonObject ElementPayload(string? property, string? frameworkId)
    {
        var o = new JsonObject { ["kind"] = "Element" };
        if (property != null) o["property"] = property;
        if (!string.IsNullOrEmpty(frameworkId)) o["frameworkId"] = frameworkId;
        return o;
    }

    public static JsonObject InputPayload(string? keys) =>
        keys == null ? new JsonObject { ["kind"] = "Input" } : new JsonObject { ["kind"] = "Input", ["keys"] = keys };

    /// <summary>An <c>Input</c> payload with the lineage fields of a copy / cut / paste (in the schema's field order:
    /// keys, aiTurn, clipSeq, via, range).</summary>
    public static JsonObject InputPayload(string? keys, long? clipSeq, string? via, string? aiTurn, Lineage.ExcelRange? range)
    {
        var o = InputPayload(keys);
        if (aiTurn != null) o["aiTurn"] = aiTurn;
        if (clipSeq != null) o["clipSeq"] = clipSeq.Value;
        if (via != null) o["via"] = via;
        if (range != null) o["range"] = range.ToJson();
        return o;
    }

    public static JsonObject SessionPayload(int? sessionId) =>
        sessionId == null ? new JsonObject { ["kind"] = "Session" } : new JsonObject { ["kind"] = "Session", ["sessionId"] = sessionId.Value };

    public static JsonObject ResponsivenessPayload(string state, int pingMs) =>
        new() { ["kind"] = "Responsiveness", ["state"] = state, ["pingMs"] = pingMs };

    public static JsonObject FilePayload(string? oldPath, long? size)
    {
        var o = new JsonObject { ["kind"] = "File" };
        if (oldPath != null) o["oldPath"] = oldPath;
        if (size != null) o["size"] = size.Value;
        return o;
    }

    /// <summary>IME payload: keyboard layout as "0x0411" (language id of the HKL), open state, conversion mode as hex.</summary>
    public static JsonObject ImePayload(long hkl, bool open, long? conversionMode)
    {
        var o = new JsonObject
        {
            ["kind"] = "Ime",
            ["keyboardLayout"] = "0x" + (hkl & 0xFFFF).ToString("X4", CultureInfo.InvariantCulture),
            ["imeOpen"] = open,
        };
        if (conversionMode != null) o["conversionMode"] = "0x" + conversionMode.Value.ToString("X", CultureInfo.InvariantCulture);
        return o;
    }

    private static readonly Dictionary<uint, string> StandardFormats = new()
    {
        [1] = "CF_TEXT", [2] = "CF_BITMAP", [3] = "CF_METAFILEPICT", [4] = "CF_SYLK", [5] = "CF_DIF", [6] = "CF_TIFF",
        [7] = "CF_OEMTEXT", [8] = "CF_DIB", [9] = "CF_PALETTE", [10] = "CF_PENDATA", [11] = "CF_RIFF", [12] = "CF_WAVE",
        [13] = "CF_UNICODETEXT", [14] = "CF_ENHMETAFILE", [15] = "CF_HDROP", [16] = "CF_LOCALE", [17] = "CF_DIBV5",
    };

    /// <summary>Name of a clipboard format: the standard CF_ name, the registered name, or its number.</summary>
    public static string ClipboardFormatName(uint format, string? registeredName) =>
        StandardFormats.TryGetValue(format, out var n) ? n
        : !string.IsNullOrEmpty(registeredName) ? registeredName
        : "0x" + format.ToString("X", CultureInfo.InvariantCulture);

    public static JsonObject ClipboardPayload(IEnumerable<string> formats, int? textLen, string? textHash, string? ownerExe)
    {
        var o = new JsonObject { ["kind"] = "Clipboard", ["formats"] = new JsonArray(formats.Take(64).Select(f => (JsonNode)JsonValue.Create(f)).ToArray()) };
        if (textLen != null) o["textLen"] = textLen.Value;
        if (textHash != null) o["textHash"] = textHash;
        if (ownerExe != null) o["ownerExe"] = Path.GetFileName(ownerExe.Replace('\\', '/'));
        return o;
    }

    /// <summary>The clipboard payload with the lineage fields: the clipboard number, put back from the history, the
    /// Excel range copied.</summary>
    public static JsonObject ClipboardPayload(IEnumerable<string> formats, int? textLen, string? textHash, string? ownerExe, long? clipSeq, bool history, Lineage.ExcelRange? range)
    {
        var o = ClipboardPayload(formats, textLen, textHash, ownerExe);
        if (clipSeq != null) o["clipSeq"] = clipSeq.Value;
        if (history) o["history"] = true;
        if (range != null) o["range"] = range.ToJson();
        return o;
    }
}

/// <summary>
/// One dialog_open per dialog. Several WinEvents report the same dialog (window show, EVENT_SYSTEM_DIALOGSTART,
/// foreground), sometimes more than the fusion window (300 ms) apart, e.g. when the first UIA read timed out.
/// </summary>
public static class DialogReports
{
    public enum Action { Emit, FillIn, Skip }

    /// <summary>
    /// <see cref="Action.Emit"/> the first report. A later report is a <see cref="Action.FillIn"/> — written with the
    /// first report's time, so the fusion stage merges it into the event it still holds — only when the first one had no
    /// content, this one has, and the first is recent enough to still be held (<paramref name="fillInWindow"/>, below
    /// the pipeline's reorder hold). Everything else is skipped.
    /// </summary>
    public static Action Decide(bool alreadyOpen, bool firstComplete, bool thisComplete, TimeSpan sinceFirst, TimeSpan fillInWindow) =>
        !alreadyOpen ? Action.Emit
        : !firstComplete && thisComplete && sinceFirst < fillInWindow ? Action.FillIn
        : Action.Skip;
}

/// <summary>
/// Clipboard repeats. Rendering a delay-rendered format (Excel pasting text that Notepad copied) updates the clipboard
/// again with the same content: the same owner, formats, length and hash as the previous update, with no copy / cut
/// input in between. Such a repeat is not reported.
/// </summary>
public static class ClipboardReports
{
    public sealed record Content(int OwnerPid, IReadOnlyList<string> Formats, int? TextLen, string? TextHash);

    public static bool IsRepeat(Content? previous, Content current, bool copyInputSincePrevious) =>
        previous != null && !copyInputSincePrevious
        && previous.OwnerPid == current.OwnerPid && previous.TextLen == current.TextLen && previous.TextHash == current.TextHash
        && previous.Formats.OrderBy(f => f, StringComparer.Ordinal).SequenceEqual(current.Formats.OrderBy(f => f, StringComparer.Ordinal));
}

/// <summary>Events a dialog raises while it builds itself, right after it opens.</summary>
public static class DialogNoise
{
    /// <summary>Up to 1.5 s after dialog_open (Explorer's Save As fills its "Save Fields" ~0.7 s after opening), unless
    /// the user acted in between.</summary>
    public static readonly TimeSpan BuildTime = TimeSpan.FromMilliseconds(1500);

    /// <summary>A title_change of a dialog to the title its dialog_open already reported.</summary>
    public static bool IsOwnTitle(string? openTitle, string? title) => !string.IsNullOrEmpty(title) && title == openTitle;

    /// <summary>A name change of an element in a dialog within <see cref="BuildTime"/> of its dialog_open (buttons and
    /// icons getting their names).</summary>
    public static bool IsBuilding(DateTimeOffset? openedAt, DateTimeOffset t, DateTimeOffset? lastInput = null) =>
        openedAt is { } o && t >= o - TimeSpan.FromMilliseconds(100) && t - o <= BuildTime
        && !(lastInput is { } i && i > o && i <= t);
}

/// <summary>What the clipboard source may read of one clipboard update.</summary>
public static class ClipboardPolicy
{
    public const string ExcludeFromMonitor = "ExcludeClipboardContentFromMonitorProcessing",
        CanIncludeInClipboardHistory = "CanIncludeInClipboardHistory", CanUploadToCloudClipboard = "CanUploadToCloudClipboard",
        ViewerIgnore = "Clipboard Viewer Ignore";

    /// <summary>Formats recorded per update, and formats looked at for the opt-out markers.</summary>
    public const int MaxFormatsRecorded = 64, MaxFormatsScanned = 512;

    /// <summary>Text larger than this is not hashed (only the formats are recorded).</summary>
    public const long MaxTextBytes = 1024 * 1024;

    /// <summary>Owners whose text is never read: Office renders clipboard formats on demand (delayed rendering), so
    /// reading CF_UNICODETEXT makes Excel / Word render synchronously for us.</summary>
    public static readonly HashSet<string> RenderOnDemandOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "EXCEL.EXE", "WINWORD.EXE", "POWERPNT.EXE", "OUTLOOK.EXE", "ONENOTE.EXE", "MSACCESS.EXE", "VISIO.EXE", "MSPUB.EXE",
    };

    public enum Decision { Skip, FormatsOnly, FormatsAndText }

    /// <summary>The formats on the clipboard, as far as they were enumerated.</summary>
    public sealed record ScanResult(List<string> Formats, bool Truncated, uint CanIncludeInHistoryFormat, uint CanUploadToCloudFormat);

    /// <summary>
    /// Enumerates the clipboard's formats (<paramref name="next"/> = EnumClipboardFormats, 0 = end) up to
    /// <see cref="MaxFormatsScanned"/>. <see cref="ScanResult.Truncated"/> = there were more: the caller must then treat
    /// the content as opted out (fail closed), since a marker may be among the formats not seen.
    /// </summary>
    public static ScanResult Scan(Func<uint, uint> next, Func<uint, string?> registeredName)
    {
        var all = new List<string>();
        uint f = 0, canHistory = 0, canCloud = 0;
        while ((f = next(f)) != 0)
        {
            if (all.Count >= MaxFormatsScanned) return new ScanResult(all, true, canHistory, canCloud);
            var registered = registeredName(f);
            if (registered == CanIncludeInClipboardHistory) canHistory = f;
            if (registered == CanUploadToCloudClipboard) canCloud = f;
            all.Add(DesktopEvents.ClipboardFormatName(f, registered));
        }
        return new ScanResult(all, false, canHistory, canCloud);
    }

    /// <param name="formats">format names on the clipboard.</param>
    /// <param name="canIncludeInHistory">the DWORD of CanIncludeInClipboardHistory, if present.</param>
    /// <param name="canUploadToCloud">the DWORD of CanUploadToCloudClipboard, if present.</param>
    /// <param name="textEnabled">clipboard text hashing was enabled (<c>--clipboard-text</c>; off by default).</param>
    /// <param name="ownerExe">the clipboard owner's executable.</param>
    public static Decision Decide(IReadOnlyCollection<string> formats, uint? canIncludeInHistory, uint? canUploadToCloud, bool textEnabled, string? ownerExe)
    {
        // password managers and clipboard tools ask monitors to ignore the content altogether
        if (formats.Contains(ExcludeFromMonitor) || formats.Contains(ViewerIgnore)) return Decision.Skip;
        if (canIncludeInHistory == 0 || canUploadToCloud == 0) return Decision.FormatsOnly; // "keep this private"
        if (!textEnabled || !formats.Contains("CF_UNICODETEXT")) return Decision.FormatsOnly;
        var exe = ownerExe == null ? "" : Path.GetFileName(ownerExe.Replace('\\', '/'));
        return RenderOnDemandOwners.Contains(exe) ? Decision.FormatsOnly : Decision.FormatsAndText;
    }
}
