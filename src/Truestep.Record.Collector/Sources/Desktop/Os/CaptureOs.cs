using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Truestep.Record.Collector.Sources.Lineage;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>Windows calls for lineage: the clipboard sequence number and the top-level windows in z-order. Reads only.</summary>
internal static class CaptureOs
{
    /// <summary>The window station's clipboard sequence number (does not open the clipboard; cheap enough for a hook).</summary>
    public static long ClipSeq() => PInvoke.GetClipboardSequenceNumber();

    /// <summary>Visible, not minimized, not cloaked top-level windows in z-order (topmost first), except those of
    /// <paramref name="skipPids"/> (the capture overlay, truestep-record itself). Window titles are read with GetWindowText
    /// (no message to the window). At most 256 windows.</summary>
    public static List<TopWindow> ZOrder(IReadOnlySet<int> skipPids)
    {
        var list = new List<TopWindow>();
        PInvoke.EnumWindows((h, _) =>
        {
            nint hwnd = h;
            if (!PInvoke.IsWindowVisible(h) || PInvoke.IsIconic(h) || IsCloaked(hwnd)) return true;
            int pid = Win.Pid(hwnd);
            if (pid == 0 || skipPids.Contains(pid)) return true;
            if (!PInvoke.GetWindowRect(h, out var r) || r.right <= r.left || r.bottom <= r.top) return true;
            list.Add(new TopWindow(hwnd, pid, Processes.Exe(pid), Win.Text(hwnd), new CaptureRect(r.left, r.top, r.right, r.bottom)));
            return list.Count < 256;
        }, 0);
        return list;
    }

    private static unsafe bool IsCloaked(nint hwnd)
    {
        int cloaked = 0;
        var hr = PInvoke.DwmGetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_CLOAKED, &cloaked, sizeof(int));
        return hr.Succeeded && cloaked != 0;
    }

    /// <summary>The primary monitor (0, 0, width, height).</summary>
    public static CaptureRect PrimaryScreen() =>
        new(0, 0, Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_CXSCREEN), Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_CYSCREEN));

    /// <summary>The virtual screen (all monitors).</summary>
    public static CaptureRect VirtualScreen()
    {
        int x = Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int y = Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        return new(x, y, x + Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN),
            y + Win.Metric(Windows.Win32.UI.WindowsAndMessaging.SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN));
    }

    /// <summary>The monitor a window is on (its whole rectangle), or null.</summary>
    public static unsafe CaptureRect? MonitorOf(nint hwnd)
    {
        var mon = PInvoke.MonitorFromWindow((HWND)hwnd, Windows.Win32.Graphics.Gdi.MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONULL);
        if (mon.IsNull) return null;
        var info = new Windows.Win32.Graphics.Gdi.MONITORINFO { cbSize = (uint)sizeof(Windows.Win32.Graphics.Gdi.MONITORINFO) };
        if (!PInvoke.GetMonitorInfo(mon, ref info)) return null;
        var r = info.rcMonitor;
        return new CaptureRect(r.left, r.top, r.right, r.bottom);
    }

    /// <summary>The bounds of a window (for a window / full-screen capture).</summary>
    public static CaptureRect? Bounds(nint hwnd) =>
        hwnd != 0 && PInvoke.GetWindowRect((HWND)hwnd, out var r) ? new CaptureRect(r.left, r.top, r.right, r.bottom) : null;
}
