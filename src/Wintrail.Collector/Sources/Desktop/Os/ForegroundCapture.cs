using System.Diagnostics;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop.Os;

/// <summary>The window a context pack is about. <see cref="Title"/> is redacted like every recorded label.</summary>
public sealed record CaptureTarget(long Hwnd, int Pid, string Exe, string? Title);

/// <summary>One element of a captured window. <see cref="Value"/> (redacted) only while values are permitted;
/// <see cref="Withheld"/> says why a value-bearing element's value was not read.</summary>
public sealed record CapturedNode(int Depth, string ControlType, string? Name, string? AutomationId, string? Value, string? Withheld);

/// <summary>A capture, or why there is none (<see cref="Failure"/>: not-windows, no-window, not-allowed, denied-app,
/// not-responding, timeout, uia-unavailable).</summary>
public sealed record CaptureResult(CaptureTarget? Target, IReadOnlyList<CapturedNode> Nodes, bool Truncated, bool ValuesIncluded, string? Failure)
{
    public static CaptureResult Failed(string reason, CaptureTarget? target = null) => new(target, [], false, false, reason);
}

public sealed class CaptureOptions
{
    /// <summary>Allowed and never-recorded applications (the same rules as recording).</summary>
    public required PrivacyOptions Privacy { get; init; }
    /// <summary>Applications whose values are never read (OUTLOOK.EXE always).</summary>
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

/// <summary>
/// On-demand read of one window's UI structure for a context pack (docs/context.md). Read-only, like the recorder: no
/// focus change, no activation, no control patterns — children-only UIA queries with element-scope cache requests,
/// bounded in depth, count and time, after a responsiveness ping. Values only with <see cref="CaptureOptions.Values"/>
/// and the value policy (never password fields, deny-listed applications, combo boxes or open dropdowns). Nothing is
/// written to the store: the result lives only in the produced pack.
/// </summary>
public static class ForegroundCapture
{
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Progman", "WorkerW", "Windows.UI.Core.CoreWindow", "ForegroundStaging", "XamlExplorerHostIslandWindow",
    };

    /// <summary>Why a window of <paramref name="exe"/> must not be read (null = it may be).</summary>
    public static string? Refusal(string exe, PrivacyOptions privacy)
    {
        var file = Path.GetFileName(exe.Replace('\\', '/'));
        if (privacy.DeniedApps.Contains(file)) return "denied-app";
        return privacy.AllowsApp(file) ? null : "not-allowed";
    }

    /// <summary>A name that is content rather than a label: of an edit or document (or any element with a value),
    /// of a cell, or of anything inside a document (web page or document text). Shown only with values.</summary>
    public static bool NameIsContent(int controlTypeId, bool hasValue, bool insideDocument) =>
        ValuePolicy.NameIsValue(controlTypeId, hasValue) || insideDocument || controlTypeId == 50029; // DataItem

    /// <summary>
    /// The window the user was working in: the first visible, titled top-level window in z-order that does not
    /// belong to <paramref name="excludePid"/> (the asking app itself) and is not <paramref name="excludeHwnd"/> (the
    /// terminal running the CLI), the shell's taskbar and desktop, a tool window or a cloaked (hidden) window.
    /// </summary>
    public static CaptureTarget? FindTarget(int excludePid, long excludeHwnd = 0)
    {
        if (!OperatingSystem.IsWindows()) return null;
        nint found = 0;
        PInvoke.EnumWindows((h, _) =>
        {
            nint hwnd = h;
            if (hwnd == (nint)excludeHwnd || !PInvoke.IsWindowVisible(h)) return true;
            if (Win.Pid(hwnd) == excludePid) return true;
            if (ShellClasses.Contains(Win.ClassName(hwnd))) return true;
            if ((Win.ExStyle(hwnd) & 0x80) != 0) return true; // WS_EX_TOOLWINDOW
            if (Win.Text(hwnd).Length == 0 || IsCloaked(hwnd)) return true;
            found = hwnd;
            return false;
        }, 0);
        return found == 0 ? null : FromHandle(found, null);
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
        return new CaptureTarget(hwnd, pid, file, title.Length == 0 ? null : filter.Text(title));
    }

    private static unsafe bool IsCloaked(nint hwnd)
    {
        int cloaked = 0;
        var hr = PInvoke.DwmGetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int));
        return hr.Succeeded && cloaked != 0;
    }

    /// <summary>Reads the target window (Windows). Never throws for a refused, hung or vanished window.</summary>
    public static CaptureResult Capture(CaptureTarget target, CaptureOptions o)
    {
        if (!OperatingSystem.IsWindows()) return CaptureResult.Failed("not-windows", target);
        if (Refusal(target.Exe, o.Privacy) is { } refusal) return CaptureResult.Failed(refusal, target);
        if (!Win.IsWindow((nint)target.Hwnd)) return CaptureResult.Failed("no-window", target);
        if (!Win.Ping((nint)target.Hwnd, 300)) return CaptureResult.Failed("not-responding", target);
        var filter = new PrivacyFilter(o.Privacy);
        var policy = new ValuePolicy(o.Values, ["OUTLOOK.EXE", .. o.ValueDenyApps]);
        using var worker = new UiaWorker("capture", o.Timeout);
        if (!worker.TryRun(c => Walk(c, target, o, policy, filter), out var result, out var error, o.Timeout))
            return CaptureResult.Failed(error == "uia_timeout" ? "timeout" : "uia-unavailable", target);
        return result ?? CaptureResult.Failed("no-window", target);
    }

    private static CaptureResult Walk(UiaWorker.Ctx c, CaptureTarget target, CaptureOptions o, ValuePolicy policy, PrivacyFilter filter)
    {
        var clock = Stopwatch.StartNew();
        var nodes = new List<CapturedNode>();
        bool truncated = false;
        var root = c.Auto.ElementFromHandleBuildCache((nint)target.Hwnd, c.Cache);
        if (root == null) return CaptureResult.Failed("no-window", target);
        var all = c.Auto.CreateTrueCondition();

        void Visit(IUIAutomationElement el, int depth, bool insideDocument)
        {
            if (nodes.Count >= o.MaxNodes || clock.Elapsed > o.Budget) { truncated = true; return; }
            var info = Uia.Extract(el);
            bool content = NameIsContent(info.ControlTypeId, info.HasValue, insideDocument);
            // a content name (shown only with values) is a value: the value rule, not the label rule
            string? name = !content ? filter.Text(info.Name) : o.Values && !info.IsPassword ? filter.ValueText(info.Name) : null;
            string? value = null, withheld = null;
            if (info.HasValue || info.IsPassword)
            {
                var (v, deny) = info.IsPassword ? (null, "password") : Uia.ReadValue(el, info, policy, target.Exe);
                if (deny is "no-value") deny = null;
                value = v != null ? filter.ValueText(v) : null;
                withheld = value == null ? deny : null;
            }
            nodes.Add(new CapturedNode(depth, info.ControlType ?? "Custom", name, filter.Text(info.AutomationId), value, withheld));
            if (depth >= o.MaxDepth) return; // deeper elements are left out (the pack says how deep it goes)
            IUIAutomationElementArray? children;
            try { children = el.FindAllBuildCache(TreeScope.TreeScope_Children, all, c.Cache); }
            catch (COMException) { truncated = true; return; }
            int n = children?.Length ?? 0;
            if (n > o.MaxChildren) truncated = true;
            bool inside = insideDocument || info.ControlTypeId == UiaIds.DocumentType;
            for (int i = 0; i < Math.Min(n, o.MaxChildren); i++)
            {
                if (nodes.Count >= o.MaxNodes || clock.Elapsed > o.Budget) { truncated = true; return; }
                Visit(children!.GetElement(i), depth + 1, inside);
            }
        }

        Visit(root, 0, false);
        return new CaptureResult(target, nodes, truncated, o.Values, null);
    }
}
