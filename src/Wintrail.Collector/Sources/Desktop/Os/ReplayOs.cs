using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;
using Wintrail.Collector.Pipeline;

namespace Wintrail.Collector.Sources.Desktop.Os;

/// <summary>
/// Windows reads behind the replay facts (docs/event-schema.md#replay-facts). All are queries: the cursor shape
/// (GetCursorInfo, own process), shared system icons and cursors (LoadIcon / LoadCursor with no module: handles of
/// shared resources, nothing is created), a standard dialog's icon (<c>STM_GETICON</c>) and default button
/// (<c>DM_GETDEFID</c>) through SendMessageTimeout with SMTO_ABORTIFHUNG (neither changes the dialog), version
/// resources of an executable, the screens. Windows only.
/// </summary>
internal static class ReplayOs
{
    private const int IDC_WAIT = 32514, IDC_APPSTARTING = 32650;

    private static readonly Lazy<(nint wait, nint appStarting)> Cursors = new(() =>
    {
        unsafe
        {
            return ((nint)PInvoke.LoadCursor(default, (PCWSTR)(char*)IDC_WAIT), (nint)PInvoke.LoadCursor(default, (PCWSTR)(char*)IDC_APPSTARTING));
        }
    });

    private static readonly Lazy<Dictionary<nint, string>> Icons = new(() =>
    {
        var d = new Dictionary<nint, string>();
        unsafe
        {
            foreach (var (id, name) in DialogFacts.SystemIcons)
            {
                nint h = PInvoke.LoadIcon(default, (PCWSTR)(char*)id);
                if (h != 0) d.TryAdd(h, name);
            }
        }
        return d;
    });

    /// <summary>The system icons as pictures (<see cref="DialogFacts.NearestIcon"/>).</summary>
    private static readonly Lazy<List<(string name, uint[] pixels)>> IconPictures = new(() =>
        [.. Icons.Value.Select(kv => (kv.Value, Picture(kv.Key))).Where(p => p.Item2.Length > 0)]);

    /// <summary>An icon drawn at <see cref="DialogFacts.IconSize"/> on white into a bitmap of this process (no window is
    /// drawn on, the icon is not changed): its pixels as 0x00RRGGBB, or empty when it cannot be drawn.</summary>
    private static uint[] Picture(nint icon)
    {
        const int size = DialogFacts.IconSize;
        unsafe
        {
            var dc = PInvoke.CreateCompatibleDC(default);
            if (dc.IsNull) return [];
            try
            {
                var bmi = new BITMAPINFO();
                bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
                bmi.bmiHeader.biWidth = size;
                bmi.bmiHeader.biHeight = -size; // top-down
                bmi.bmiHeader.biPlanes = 1;
                bmi.bmiHeader.biBitCount = 32;
                bmi.bmiHeader.biCompression = 0; // BI_RGB
                void* bits;
                var dib = PInvoke.CreateDIBSection(dc, &bmi, DIB_USAGE.DIB_RGB_COLORS, &bits, default, 0);
                if (dib.IsNull || bits == null) return [];
                try
                {
                    var old = PInvoke.SelectObject(dc, (HGDIOBJ)(nint)dib);
                    try
                    {
                        PInvoke.PatBlt(dc, 0, 0, size, size, ROP_CODE.WHITENESS);
                        if (!PInvoke.DrawIconEx(dc, 0, 0, (HICON)icon, size, size, 0, default, DI_FLAGS.DI_NORMAL)) return [];
                        PInvoke.GdiFlush();
                        var pixels = new uint[size * size];
                        new ReadOnlySpan<uint>(bits, pixels.Length).CopyTo(pixels);
                        for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0x00FFFFFF;
                        return pixels;
                    }
                    finally { PInvoke.SelectObject(dc, old); }
                }
                finally { PInvoke.DeleteObject((HGDIOBJ)(nint)dib); }
            }
            finally { PInvoke.DeleteDC(dc); }
        }
    }

    /// <summary>The cursor shape now as a busy cursor name ("wait" / "appstarting"), or null; and the root window under
    /// it (the busy cursor belongs to the application whose window the pointer is over).</summary>
    public static (string? cursor, nint rootUnder) BusyCursor()
    {
        var ci = new CURSORINFO();
        unsafe { ci.cbSize = (uint)sizeof(CURSORINFO); }
        if (!PInvoke.GetCursorInfo(ref ci) || (ci.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) == 0) return (null, 0);
        var (wait, appStarting) = Cursors.Value;
        nint h = ci.hCursor;
        string? name = h == 0 ? null : h == wait ? "wait" : h == appStarting ? "appstarting" : null;
        return (name, name == null ? 0 : Win.Root(Win.FromPoint(ci.ptScreenPos.X, ci.ptScreenPos.Y)));
    }

    /// <summary>W5: a standard dialog's (<c>#32770</c>) icon and default button name. Queries with a 100 ms timeout
    /// each; null where they did not answer or there is none. The icon is the system icon with the static's icon handle,
    /// else the one its picture shows (a message box can show its own copy of a system icon).</summary>
    public static (string? icon, string? defaultButton) DialogFactsOf(nint dialog)
    {
        string? icon = null, dflt = null;
        nint iconStatic = PInvoke.GetDlgItem((HWND)dialog, DialogFacts.MessageBoxIconId);
        if (iconStatic != 0)
        {
            nint h = 0;
            if (PInvoke.SendMessageTimeout((HWND)iconStatic, DialogFacts.STM_GETICON, default, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var hIcon) != 0)
                h = (nint)hIcon;
            if (h == 0 && PInvoke.SendMessageTimeout((HWND)iconStatic, DialogFacts.STM_GETIMAGE, (WPARAM)(nuint)DialogFacts.IMAGE_ICON, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var hImage) != 0)
                h = (nint)hImage;
            if (h != 0) icon = DialogFacts.IconName(h, Icons.Value) ?? DialogFacts.NearestIcon(Picture(h), IconPictures.Value);
        }
        if (PInvoke.SendMessageTimeout((HWND)dialog, DialogFacts.DM_GETDEFID, default, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var r) != 0
            && DialogFacts.DefaultId((long)r) is { } id)
        {
            nint button = PInvoke.GetDlgItem((HWND)dialog, id);
            if (button != 0) dflt = DialogFacts.ButtonName(Win.Text(button));
        }
        return (icon, dflt);
    }

    /// <summary>W6 app_seen: file / product version from the executable's version resource and the process bitness.</summary>
    public static AppVersionInfo? AppVersion(int pid, string exe)
    {
        var path = Path.IsPathRooted(exe) ? exe : Processes.Exe(pid);
        string? file = null, product = null;
        if (path != null && Path.IsPathRooted(path) && File.Exists(path))
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            file = v.FileVersion;
            product = v.ProductVersion;
        }
        int? bitness = null;
        if (pid > 0)
        {
            using var h = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (!h.IsInvalid && PInvoke.IsWow64Process(h, out var wow))
                bitness = wow ? 32 : System.Environment.Is64BitOperatingSystem ? 64 : 32;
        }
        return file == null && product == null && bitness == null ? null : new AppVersionInfo(file, product, bitness);
    }

    /// <summary>W6 env: OS version string, system DPI, screens, UI language.</summary>
    public static JsonObject Environment()
    {
        var screens = new List<(int, int)>();
        unsafe
        {
            PInvoke.EnumDisplayMonitors(default, (RECT?)null, (monitor, _, _, _) =>
            {
                var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
                if (PInvoke.GetMonitorInfo(monitor, ref mi))
                    screens.Add((mi.rcMonitor.right - mi.rcMonitor.left, mi.rcMonitor.bottom - mi.rcMonitor.top));
                return true;
            }, default);
        }
        int dpi = (int)PInvoke.GetDpiForSystem();
        return EnvironmentFacts.Json(RuntimeInformation.OSDescription.Trim(), dpi, screens, CultureInfo.CurrentUICulture.Name);
    }
}
