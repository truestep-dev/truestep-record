using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>The window a context pack is about. <see cref="Title"/> is redacted like every recorded label.</summary>
public sealed record CaptureTarget(long Hwnd, int Pid, string Exe, string? Title);

/// <summary>One element of a captured window (or <see cref="Count"/> repeated siblings shown as one).
/// <see cref="Value"/> (redacted) only while values are permitted; <see cref="Withheld"/> says why a value-bearing
/// element's value was not read.</summary>
public sealed record CapturedNode(int Depth, string ControlType, string? Name, string? AutomationId, string? Value, string? Withheld, int Count = 1);

/// <summary>A capture, or why there is none (<see cref="Failure"/>: not-windows, no-window, not-allowed, denied-app,
/// not-responding, timeout, own-window, uia-unavailable).</summary>
public sealed record CaptureResult(CaptureTarget? Target, IReadOnlyList<CapturedNode> Nodes, bool Truncated, bool ValuesIncluded, string? Failure)
{
    public static CaptureResult Failed(string reason, CaptureTarget? target = null) => new(target, [], false, false, reason);
}

public sealed class CaptureOptions
{
    /// <summary>Allowed and never-recorded applications (the same rules as recording).</summary>
    public required PrivacyOptions Privacy { get; init; }
    /// <summary>Applications whose values — and content names — are never read (OUTLOOK.EXE always; see
    /// <see cref="Recording.RecorderPolicy.ValueDenyFor"/>).</summary>
    public IEnumerable<string> ValueDenyApps { get; init; } = [];
    /// <summary>Read values: only while the user's time-boxed value permission is on.</summary>
    public bool Values { get; init; }
    public int MaxDepth { get; init; } = 10;
    public int MaxNodes { get; init; } = 300;
    public int MaxChildren { get; init; } = 60;
    /// <summary>Time for the walk; what is not reached by then is left out (<see cref="CaptureResult.Truncated"/>).</summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Hard limit for the UIA worker (a hung provider is abandoned).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(6);
}

/// <summary>How an element's name may appear in a capture.</summary>
public enum NameShown
{
    /// <summary>Not shown: it may be content (a list row, a cell, text on the page, an edit's text).</summary>
    Hidden,
    /// <summary>A label (button, menu, tab, title, column header, the label of an input): the label rule.</summary>
    Label,
    /// <summary>Content shown during the value window: the value rule.</summary>
    Value,
}

/// <summary>
/// On-demand read of one window's UI structure for a context pack (docs/context.md). Read-only, like the recorder: no
/// focus change, no activation, no control patterns — children-only UIA queries with element-scope cache requests,
/// bounded in depth, count and time, after a responsiveness ping. Outside the value window only labels are shown
/// (<see cref="NameRule"/>); values and content only while it is on, never for value-denied applications, password
/// fields, combo boxes or open dropdowns. Nothing is written to the store: the result lives only in the produced pack.
/// </summary>
public static class ForegroundCapture
{
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Progman", "WorkerW", "Windows.UI.Core.CoreWindow", "ForegroundStaging", "XamlExplorerHostIslandWindow",
    };

    /// <summary>Controls whose names are labels: commands, menus, tabs, choices, containers and their titles, column
    /// headers.</summary>
    private static readonly HashSet<int> LabelTypes =
    [
        50000 /*Button*/, 50002 /*CheckBox*/, 50005 /*Hyperlink*/, 50009 /*Menu*/, 50010 /*MenuBar*/, 50011 /*MenuItem*/,
        50013 /*RadioButton*/, 50018 /*Tab*/, 50019 /*TabItem*/, 50021 /*ToolBar*/, 50026 /*Group*/, 50031 /*SplitButton*/,
        50032 /*Window*/, 50033 /*Pane*/, 50034 /*Header*/, 50035 /*HeaderItem*/, 50037 /*TitleBar*/,
    ];

    /// <summary>Rows and text: collapsed to "ListItem ×42" when their names are hidden.</summary>
    private static readonly HashSet<int> Collapsible = [50007 /*ListItem*/, 50024 /*TreeItem*/, 50029 /*DataItem*/, 50020 /*Text*/, 50025 /*Custom*/, 50006 /*Image*/];

    /// <summary>Longest text that is taken as the caption of an input (unless it ends with a colon).</summary>
    public const int MaxCaption = 20;

    /// <summary>A caption, not a value shown as text: no digits, and at most <see cref="MaxCaption"/> characters or
    /// ending with ':' / '：' ("Name", "住所:"; not "Yamada Taro, 03-1234-5678").</summary>
    public static bool IsCaptionLike(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsDigit)) return false;
        var t = name.Trim();
        return t.Length <= MaxCaption || ((t.EndsWith(':') || t.EndsWith('：')) && t.Length <= 2 * MaxCaption);
    }

    /// <summary>
    /// Which of a parent's children label an input. For each Edit / ComboBox: the element its UIA LabeledBy names
    /// (<paramref name="labeledBy"/>: the runtime id, or null), else the Text immediately before it — and in both cases
    /// only a Text that <see cref="IsCaptionLike"/>. Every other Text (a display label such as a name, an address or a
    /// phone number on a detail form) is not a label.
    /// </summary>
    public static HashSet<int> InputLabels(IReadOnlyList<(int ControlType, string? Name, string? RuntimeId)> children, IReadOnlyList<string?> labeledBy)
    {
        var labels = new HashSet<int>();
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i].ControlType is not (UiaIds.EditType or UiaIds.ComboBoxType)) continue;
            int at = -1;
            if (labeledBy[i] is { } rid) at = children.ToList().FindIndex(c => c.RuntimeId == rid);
            if (at < 0 && i > 0 && children[i - 1].ControlType == UiaIds.TextType) at = i - 1;
            if (at >= 0 && children[at].ControlType == UiaIds.TextType && IsCaptionLike(children[at].Name)) labels.Add(at);
        }
        return labels;
    }

    /// <summary>Why a window of <paramref name="exe"/> must not be read (null = it may be).</summary>
    public static string? Refusal(string exe, PrivacyOptions privacy)
    {
        var file = Path.GetFileName(exe.Replace('\\', '/'));
        if (privacy.DeniedApps.Contains(file)) return "denied-app";
        return privacy.AllowsApp(file) ? null : "not-allowed";
    }

    /// <summary>A name that is content rather than a label whatever its control: of an edit or document (or any element
    /// with a value), of a cell, or of anything inside a document (web page or document text).</summary>
    public static bool NameIsContent(int controlTypeId, bool hasValue, bool insideDocument) =>
        ValuePolicy.NameIsValue(controlTypeId, hasValue) || insideDocument || controlTypeId == 50029; // DataItem

    /// <summary>
    /// How a name appears. With values allowed (the value window, an application not value-denied): every name — labels
    /// by the label rule, everything else by the value rule. Otherwise only labels: names of <see cref="LabelTypes"/>
    /// (unless content), and the caption of an input (<paramref name="inputLabel"/>, see <see cref="InputLabels"/>).
    /// List and tree rows, cells, other text and anything inside a document stay hidden.
    /// </summary>
    public static NameShown NameRule(int controlTypeId, bool hasValue, bool insideDocument, bool inputLabel, string? name, bool valuesAllowed)
    {
        if (string.IsNullOrEmpty(name)) return NameShown.Hidden;
        bool content = NameIsContent(controlTypeId, hasValue, insideDocument);
        bool label = !content && (LabelTypes.Contains(controlTypeId) || (controlTypeId == UiaIds.TextType && inputLabel && IsCaptionLike(name)));
        if (label) return NameShown.Label;
        return valuesAllowed ? NameShown.Value : NameShown.Hidden;
    }

    /// <summary>
    /// The window the user was working in: the first visible, titled top-level window in z-order that does not belong
    /// to <paramref name="excludePid"/> (the asking app itself), is not <paramref name="excludeHwnd"/> (the terminal
    /// running the CLI), the shell's taskbar or desktop, a tool window, a cloaked (hidden) or tiny window. Always-on-top
    /// windows (overlays, notifications) are passed over while a normal window exists.
    /// </summary>
    public static CaptureTarget? FindTarget(int excludePid, long excludeHwnd = 0, PrivacyOptions? privacy = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        nint normal = 0, topmost = 0;
        PInvoke.EnumWindows((h, _) =>
        {
            nint hwnd = h;
            if (hwnd == (nint)excludeHwnd || !PInvoke.IsWindowVisible(h)) return true;
            if (Win.Pid(hwnd) == excludePid) return true;
            if (ShellClasses.Contains(Win.ClassName(hwnd))) return true;
            int ex = Win.ExStyle(hwnd);
            if ((ex & 0x80) != 0) return true; // WS_EX_TOOLWINDOW
            if (Win.Text(hwnd).Length == 0 || IsCloaked(hwnd) || IsTiny(hwnd)) return true;
            if ((ex & 0x8) != 0) // WS_EX_TOPMOST: only if nothing else is there
            {
                if (topmost == 0) topmost = hwnd;
                return true;
            }
            normal = hwnd;
            return false;
        }, 0);
        var found = normal != 0 ? normal : topmost;
        return found == 0 ? null : FromHandle(found, privacy);
    }

    /// <summary>The current foreground window (its root), 0 when none or not on Windows.</summary>
    public static long CurrentForeground() => OperatingSystem.IsWindows() ? Win.Root(Win.Foreground()) : 0;

    /// <summary>The target for a known window (e.g. the foreground window recorded when the tray menu opened).
    /// Null when it is gone or its process is unknown. The title is redacted like a recorded label, and left out for
    /// never-recorded applications (password managers).</summary>
    public static CaptureTarget? FromHandle(long hwnd, PrivacyOptions? privacy)
    {
        if (!OperatingSystem.IsWindows() || hwnd == 0 || !Win.IsWindow((nint)hwnd)) return null;
        int pid = Win.Pid((nint)hwnd);
        var exe = Processes.Exe(pid);
        if (exe == null) return null;
        var file = Path.GetFileName(exe.Replace('\\', '/'));
        var filter = new PrivacyFilter(privacy ?? new PrivacyOptions());
        var title = filter.Options.DeniedApps.Contains(file) ? "" : Win.Text((nint)hwnd);
        return new CaptureTarget(hwnd, pid, file, title.Length == 0 ? null : filter.CaptureTitle(file, title, pid));
    }

    private static unsafe bool IsCloaked(nint hwnd)
    {
        int cloaked = 0;
        var hr = PInvoke.DwmGetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int));
        return hr.Succeeded && cloaked != 0;
    }

    private static bool IsTiny(nint hwnd) =>
        PInvoke.GetWindowRect((HWND)hwnd, out var r) && (r.right - r.left < 120 || r.bottom - r.top < 60);

    /// <summary>Reads the target window (Windows). Never throws for a refused, hung or vanished window. A window of this
    /// process (the tray's own dialogs) is never read: UI Automation calls into the caller's own providers go through
    /// its UI thread (see <see cref="DesktopContext.Observes"/>).</summary>
    public static CaptureResult Capture(CaptureTarget target, CaptureOptions o)
    {
        var filter = new PrivacyFilter(o.Privacy);
        if (target.Title is { } title) target = target with { Title = filter.CaptureTitle(target.Exe, title, target.Pid) };
        if (target.Pid == Environment.ProcessId) return CaptureResult.Failed("own-window", target);
        if (!OperatingSystem.IsWindows()) return CaptureResult.Failed("not-windows", target);
        if (Refusal(target.Exe, o.Privacy) is { } refusal) return CaptureResult.Failed(refusal, target);
        if (!Win.IsWindow((nint)target.Hwnd)) return CaptureResult.Failed("no-window", target);
        if (!Win.Ping((nint)target.Hwnd, 300)) return CaptureResult.Failed("not-responding", target);
        var deny = new HashSet<string>(["OUTLOOK.EXE", .. o.ValueDenyApps], StringComparer.OrdinalIgnoreCase);
        // a value-denied application or a web browser: structure only, no values and no content names, even in the
        // value window (a page's content and values come from the browser probe)
        bool values = o.Values && !deny.Contains(target.Exe) && !ValuePolicy.IsBrowser(target.Exe);
        var policy = new ValuePolicy(values, deny);
        using var worker = new UiaWorker("capture", o.Timeout);
        if (!worker.TryRun(c => Walk(c, target, o, values, policy, filter), out var result, out var error, o.Timeout))
            return CaptureResult.Failed(error == "uia_timeout" ? "timeout" : "uia-unavailable", target);
        return result ?? CaptureResult.Failed("no-window", target);
    }

    private static CaptureResult Walk(UiaWorker.Ctx c, CaptureTarget target, CaptureOptions o, bool values, ValuePolicy policy, PrivacyFilter filter)
    {
        var clock = Stopwatch.StartNew();
        var nodes = new List<CapturedNode>();
        bool truncated = false;
        var root = c.Auto.ElementFromHandleBuildCache((nint)target.Hwnd, c.Cache);
        if (root == null) return CaptureResult.Failed("no-window", target);
        var all = c.Auto.CreateTrueCondition();
        bool Out() => nodes.Count >= o.MaxNodes || clock.Elapsed > o.Budget;

        // a browser: AI chat tab titles the recorder knows (tray: the running recording's) are the site's name
        var aiScrub = ValuePolicy.IsBrowser(target.Exe) ? target.Exe : null;
        string? Name(ElementInfo info, bool insideDocument, bool inputLabel) =>
            // the browser's address-bar dropdown: history, open tabs and suggestions (PrivacyFilter.IsOmniboxPopup)
            PrivacyFilter.IsOmniboxPopup(target.Exe, info.ClassName) ? null :
            NameRule(info.ControlTypeId, info.HasValue, insideDocument, inputLabel, info.Name, values && !info.IsPassword) switch
            {
                NameShown.Label => filter.Text(info.Name, aiScrub),
                NameShown.Value => filter.ValueText(info.Name),
                _ => null,
            };

        CapturedNode Node(IUIAutomationElement el, ElementInfo info, int depth, bool insideDocument, bool inputLabel)
        {
            string? value = null, withheld = null;
            if (info.HasValue || info.IsPassword)
            {
                var (v, why) = info.IsPassword ? (null, "password") : Uia.ReadValue(el, info, policy, target.Exe);
                if (why is "no-value") why = null;
                value = v != null ? filter.ValueText(v) : null;
                withheld = value == null ? why : null;
            }
            return new CapturedNode(depth, info.ControlType ?? "Custom", Name(info, insideDocument, inputLabel), filter.Text(info.AutomationId), value, withheld);
        }

        void Visit(IUIAutomationElement el, ElementInfo info, int depth, bool insideDocument, bool inputLabel)
        {
            if (Out()) { truncated = true; return; }
            nodes.Add(Node(el, info, depth, insideDocument, inputLabel));
            if (depth >= o.MaxDepth) return; // deeper elements are left out
            IUIAutomationElementArray? found;
            try { found = el.FindAllBuildCache(TreeScope.TreeScope_Children, all, c.Cache); }
            catch (COMException) { truncated = true; return; }
            int n = found?.Length ?? 0;
            if (n > o.MaxChildren) truncated = true;
            var children = new List<(IUIAutomationElement el, ElementInfo info)>();
            for (int i = 0; i < Math.Min(n, o.MaxChildren); i++)
            {
                var child = found!.GetElement(i);
                children.Add((child, Uia.Extract(child)));
            }
            var labels = InputLabels(children.Select(x => (x.info.ControlTypeId, x.info.Name, x.info.RuntimeId)).ToList(),
                children.Select(x => x.info.ControlTypeId is UiaIds.EditType or UiaIds.ComboBoxType ? LabeledBy(x.el) : null).ToList());
            bool inside = insideDocument || info.ControlTypeId == UiaIds.DocumentType;
            for (int i = 0; i < children.Count; i++)
            {
                if (Out()) { truncated = true; return; }
                var (cel, cinfo) = children[i];
                // rows and text whose names are hidden: one line per run ("ListItem ×42"), not walked into
                if (Collapsible.Contains(cinfo.ControlTypeId) && Name(cinfo, inside, labels.Contains(i)) == null && !cinfo.HasValue && !cinfo.IsPassword)
                {
                    int j = i;
                    while (j + 1 < children.Count && children[j + 1].info.ControlTypeId == cinfo.ControlTypeId
                           && Name(children[j + 1].info, inside, labels.Contains(j + 1)) == null && !children[j + 1].info.HasValue) j++;
                    nodes.Add(new CapturedNode(depth + 1, cinfo.ControlType ?? "Custom", null, null, null, null, j - i + 1));
                    i = j;
                    continue;
                }
                Visit(cel, cinfo, depth + 1, inside, labels.Contains(i));
            }
        }

        Visit(root, Uia.Extract(root), 0, false, false);

        // UIA LabeledBy of an input (a read of one property; the element's runtime id), null when none / unreadable
        static string? LabeledBy(IUIAutomationElement input)
        {
            try
            {
                return input.GetCurrentPropertyValue(UiaIds.LabeledBy) is IUIAutomationElement label && label.GetRuntimeId() is int[] rid
                    ? string.Join('.', rid) : null;
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException) { return null; }
        }
        return new CaptureResult(target, nodes, truncated, values, null);
    }
}
