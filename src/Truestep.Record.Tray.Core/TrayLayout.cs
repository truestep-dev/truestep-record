using System.Drawing;

namespace Truestep.Record.Tray;

/// <summary>Placement of the tray's own windows (no WinForms here, so it is tested anywhere).</summary>
public static class TrayLayout
{
    /// <summary>
    /// A window's bounds and minimum size so that it lies inside <paramref name="workingArea"/> (the screen minus the
    /// taskbar): at most the working area's size, the minimum size lowered to fit, centred, and never above or left of
    /// the working area. At 640×480 a 660×500 dialog otherwise puts its bottom buttons under the taskbar.
    /// </summary>
    public static (Rectangle Bounds, Size MinimumSize) Fit(Rectangle bounds, Size minimumSize, Rectangle workingArea)
    {
        var min = new Size(Math.Min(minimumSize.Width, workingArea.Width), Math.Min(minimumSize.Height, workingArea.Height));
        int w = Math.Min(bounds.Width, workingArea.Width), h = Math.Min(bounds.Height, workingArea.Height);
        bool fits = workingArea.Contains(new Rectangle(bounds.Location, new Size(w, h)));
        var location = fits
            ? bounds.Location
            : new Point(workingArea.Left + (workingArea.Width - w) / 2, workingArea.Top + (workingArea.Height - h) / 2);
        return (new Rectangle(location, new Size(w, h)), min);
    }
}
