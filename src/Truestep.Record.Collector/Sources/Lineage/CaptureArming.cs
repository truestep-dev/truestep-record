namespace Truestep.Record.Collector.Sources.Lineage;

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

    private (int x, int y, DateTimeOffset t, string? tool)? _down;

    /// <summary>The last left press outside any overlay, kept in memory for <see cref="AdoptWithin"/> only: the classic
    /// Snipping Tool shows its overlay in front only once the press has started the region (VM 2026-11-22).</summary>
    private (int x, int y, DateTimeOffset t)? _lastPress;

    /// <summary>A press this recent, with the button still down, starts the region of an overlay that came to the front
    /// after it.</summary>
    public static readonly TimeSpan AdoptWithin = TimeSpan.FromSeconds(1);
    private DateTimeOffset _since;
    private DateTimeOffset? _closedAt;

    /// <summary>The overlay window in front (0 = none): the hook queues button releases only while it is the foreground.</summary>
    public long OverlayHwnd { get; private set; }
    public string? OverlayExe { get; private set; }

    /// <summary>A press in the overlay waits for its release: the windows sampled at the press are kept until then, even
    /// when the overlay has closed in the meantime (the tool closes it on the release, which the consumer may see after
    /// the foreground change).</summary>
    public bool PressPending => _down != null;

    /// <summary>The tool of the pending press (the overlay it was in).</summary>
    public string? PressTool => _down?.tool;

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

    /// <summary>The foreground window changed (or is checked again). True when an overlay that just came to the front
    /// took over the press that opened it (<paramref name="buttonDown"/>: the left button is still held): the region
    /// starts at that press.</summary>
    public bool Foreground(long hwnd, bool isOverlay, string? exe, DateTimeOffset t, bool buttonDown = false)
    {
        if (isOverlay && hwnd != 0)
        {
            bool adopted = false;
            if (OverlayHwnd != hwnd)
            {
                _since = t;
                _down = null; // another overlay: a new capture
                if (buttonDown && _lastPress is { } p && t >= p.t && t - p.t <= AdoptWithin) { _down = (p.x, p.y, p.t, exe); adopted = true; }
                _lastPress = null;
            }
            OverlayHwnd = hwnd;
            OverlayExe = exe;
            _closedAt = null;
            return adopted;
        }
        if (OverlayHwnd != 0) _closedAt = t;
        Disarm();
        return false;
    }

    /// <summary>Every tick while the overlay is in front: a press that landed just outside it (the foreground flickered
    /// back to the tool's toolbar for a moment, VM 2026-11-22) is taken over while the button is still held. True when
    /// it was.</summary>
    public bool AdoptHeldPress(long foreground, DateTimeOffset now, bool buttonDown)
    {
        if (OverlayHwnd == 0 || foreground != OverlayHwnd || _down != null || !buttonDown) return false;
        if (_lastPress is not { } p || now < p.t || now - p.t > AdoptWithin) return false;
        _down = (p.x, p.y, p.t, OverlayExe);
        _lastPress = null;
        return true;
    }

    /// <summary>Periodic check: disarms an overlay that has been armed too long.</summary>
    public void Tick(DateTimeOffset now)
    {
        if (OverlayHwnd != 0 && now - _since > MaxArmed) Disarm();
        if (_lastPress is { } p && now - p.t > AdoptWithin) _lastPress = null;
    }

    /// <summary>The overlay is no longer in front. A press in it is kept: its release was queued by the hook while the
    /// overlay was still in front (<c>inOverlay</c> is decided at hook time), the closing foreground change can be
    /// processed first.</summary>
    private void Disarm()
    {
        OverlayHwnd = 0;
        OverlayExe = null;
    }

    /// <summary>A left press; <paramref name="inOverlay"/> = the hook saw the overlay as the foreground. True when it
    /// starts a region.</summary>
    public bool Down(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        _down = inOverlay && OverlayHwnd != 0 ? (x, y, t, OverlayExe) : null;
        _lastPress = _down == null ? (x, y, t) : null;
        return _down != null;
    }

    /// <summary>The release of a press that started in the overlay: the region (null for anything else — a release
    /// outside the overlay as the hook saw it, a missed press, a press too long ago). The overlay may already be
    /// disarmed: what counts is that the hook saw both the press and the release in it.</summary>
    public CaptureRect? Up(bool inOverlay, int x, int y, DateTimeOffset t)
    {
        var d = _down;
        _down = null;
        if (d is not { } down || !inOverlay || t < down.t || t - down.t > MaxArmed) return null;
        return CaptureRect.FromCorners(down.x, down.y, x, y);
    }

    /// <summary>True once when the overlay closed more than <see cref="CloseGrace"/> ago (cancel what is pending).</summary>
    public bool OverlayClosedLongAgo(DateTimeOffset now)
    {
        if (_closedAt is { } c && now - c > CloseGrace) { _closedAt = null; return true; }
        return false;
    }
}
