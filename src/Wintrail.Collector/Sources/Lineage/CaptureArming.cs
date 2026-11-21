namespace Wintrail.Collector.Sources.Lineage;

/// <summary>
/// When the mouse hook may keep a position: only while the foreground window is a capture tool's <b>region overlay</b>
/// (not any window of the tool — its editor, settings or history stay unobserved). Decided from the foreground window
/// (cached per foreground change by the input consumer); the hook itself only compares the foreground handle with
/// <see cref="OverlayHwnd"/>. Pure state machine (single-threaded; the hook reads <see cref="OverlayHwnd"/> only).
/// </summary>
public sealed class CaptureArming
{
    /// <summary>How long an overlay stays armed; afterwards it is disarmed even if it is still in front.</summary>
    public static readonly TimeSpan MaxArmed = TimeSpan.FromMinutes(2);

    /// <summary>After the overlay closes without its image on the clipboard, the pending capture is cancelled.</summary>
    public static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(3);

    private (int x, int y, DateTimeOffset t)? _down;
    private DateTimeOffset _since;
    private DateTimeOffset? _closedAt;

    /// <summary>The overlay window in front (0 = none): the hook queues button releases only while it is the foreground.</summary>
    public long OverlayHwnd { get; private set; }
    public string? OverlayExe { get; private set; }

    /// <summary>
    /// A capture tool's region overlay: a window of a capture overlay tool (shared/tool-catalog.json) that covers the
    /// whole screen and is topmost (the snipping overlay is accepted without the topmost style). An editor or a
    /// maximized tool window does not cover the screen including the taskbar, and is not topmost.
    /// </summary>
    /// <param name="monitor">the monitor the window is on (an overlay per monitor, e.g. on a secondary one).</param>
    public static bool IsOverlay(string? exe, bool topmost, CaptureRect window, CaptureRect primaryScreen, CaptureRect virtualScreen, CaptureRect? monitor = null)
    {
        if (!ToolCatalog.IsCaptureOverlay(exe)) return false;
        bool covers = Covers(window, primaryScreen) || Covers(window, virtualScreen) || monitor is { } m && Covers(window, m);
        bool snipping = Path.GetFileName(exe!.Replace('\\', '/')).Equals("ScreenClippingHost.exe", StringComparison.OrdinalIgnoreCase);
        return covers && (topmost || snipping);
    }

    private static bool Covers(CaptureRect w, CaptureRect s) =>
        !s.IsEmpty && w.Left <= s.Left && w.Top <= s.Top && w.Right >= s.Right && w.Bottom >= s.Bottom;

    /// <summary>The foreground window changed (or is checked again).</summary>
    public void Foreground(long hwnd, bool isOverlay, string? exe, DateTimeOffset t)
    {
        if (isOverlay && hwnd != 0)
        {
            if (OverlayHwnd != hwnd) { _since = t; _down = null; }
            OverlayHwnd = hwnd;
            OverlayExe = exe;
            _closedAt = null;
            return;
        }
        if (OverlayHwnd != 0) _closedAt = t;
        Disarm();
    }

    /// <summary>Periodic check: disarms an overlay that has been armed too long.</summary>
    public void Tick(DateTimeOffset now)
    {
        if (OverlayHwnd != 0 && now - _since > MaxArmed) Disarm();
    }

    private void Disarm()
    {
        OverlayHwnd = 0;
        OverlayExe = null;
        _down = null;
    }

    /// <summary>A left press; <paramref name="inOverlay"/> = the hook saw the overlay as the foreground. True when it
    /// starts a region.</summary>
    public bool Down(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        _down = inOverlay && OverlayHwnd != 0 ? (x, y, t) : null;
        return _down != null;
    }

    /// <summary>The release of a press that started in the overlay: the region (null for anything else — a release
    /// outside the overlay, a missed press, a press too long ago).</summary>
    public CaptureRect? Up(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        var d = _down;
        _down = null;
        if (d is not { } down || !inOverlay || OverlayHwnd == 0 || t < down.t || t - down.t > MaxArmed) return null;
        return CaptureRect.FromCorners(down.x, down.y, x, y);
    }

    /// <summary>True once when the overlay closed more than <see cref="CloseGrace"/> ago (cancel what is pending).</summary>
    public bool OverlayClosedLongAgo(DateTimeOffset now)
    {
        if (_closedAt is { } c && now - c > CloseGrace) { _closedAt = null; return true; }
        return false;
    }
}
