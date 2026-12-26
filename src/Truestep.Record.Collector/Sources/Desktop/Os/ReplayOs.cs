using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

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

    /// <summary>The system icons loaded at a size and drawn as pictures (<see cref="DialogFacts.NearestIcon"/>), per size:
    /// each icon from every place Windows keeps one, as "&lt;name&gt;@&lt;source&gt;" (a message box does not have to show
    /// the very icon <c>LoadIcon</c> returns: it may show the shell's stock icon, whose picture differs from the user32
    /// one, or a copy scaled from another size).</summary>
    private static readonly Dictionary<int, List<(string name, uint[] pixels)>> IconPictures = [];
    private static readonly Lock IconLock = new();

    private static List<(string name, uint[] pixels)> SystemPictures(int size)
    {
        lock (IconLock)
        {
            if (IconPictures.TryGetValue(size, out var list)) return list;
            list = [];
            void Add(string name, string source, nint icon, bool destroy)
            {
                if (icon == 0) return;
                try { list.Add(($"{name}@{source}", Picture(icon, size))); }
                finally { if (destroy) PInvoke.DestroyIcon((HICON)icon); }
            }
            unsafe
            {
                foreach (var (id, name) in DialogFacts.SystemIcons)
                {
                    // the shell's stock icon at this size, from its file, and its own large icon
                    if (DialogFacts.StockIconId(name) is { } siid)
                    {
                        Add(name, "stock", StockIcon(siid, size), destroy: true);
                        Add(name, "stocklarge", StockIconHandle(siid), destroy: true);
                    }
                    // the scaled-down system icon (comctl32 6; missing in older versions)
                    Add(name, "scaledown", ScaledDown(id, size), destroy: true);
                    // the OEM icon at this size (a copy of ours, destroyed after drawing)
                    var h = PInvoke.LoadImage(default, (PCWSTR)(char*)id, GDI_IMAGE_TYPE.IMAGE_ICON, size, size, IMAGE_FLAGS.LR_DEFAULTCOLOR);
                    if (!h.IsNull) Add(name, "oem", (nint)h.Value, destroy: true);
                    // the shared one, drawn scaled
                    if (Icons.Value.FirstOrDefault(kv => kv.Value == name).Key is var shared and not 0) Add(name, "shared", shared, destroy: false);
                }
            }
            list.RemoveAll(p => p.pixels.Length == 0);
            if (IconPictures.Count > 16) IconPictures.Clear();
            return IconPictures[size] = list;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHSTOCKICONINFO
    {
        public uint cbSize;
        public nint hIcon;
        public int iSysImageIndex;
        public int iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
    }

    private const uint SHGSI_ICONLOCATION = 0, SHGSI_ICON = 0x100, SHGSI_LARGEICON = 0;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetStockIconInfo(uint siid, uint flags, ref SHSTOCKICONINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHDefExtractIconW(string iconFile, int index, uint flags, out nint large, out nint small, uint iconSize);

    [DllImport("comctl32.dll", CharSet = CharSet.Unicode)]
    private static extern int LoadIconWithScaleDown(nint hinst, nint name, int cx, int cy, out nint icon);

    /// <summary>A stock icon (SHGetStockIconInfo) extracted from its file at <paramref name="size"/>; 0 when none. The
    /// caller destroys it.</summary>
    private static nint StockIcon(uint siid, int size)
    {
        try
        {
            var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
            if (SHGetStockIconInfo(siid, SHGSI_ICONLOCATION, ref info) != 0 || string.IsNullOrEmpty(info.szPath)) return 0;
            if (SHDefExtractIconW(info.szPath, info.iIcon, 0, out var large, out var small, (uint)(size | (size << 16))) != 0) return 0;
            if (small != 0) PInvoke.DestroyIcon((HICON)small);
            return large;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    /// <summary>The stock icon's own large icon handle (SHGSI_ICON); 0 when none. The caller destroys it.</summary>
    private static nint StockIconHandle(uint siid)
    {
        try
        {
            var info = new SHSTOCKICONINFO { cbSize = (uint)Marshal.SizeOf<SHSTOCKICONINFO>() };
            return SHGetStockIconInfo(siid, SHGSI_ICON | SHGSI_LARGEICON, ref info) == 0 ? info.hIcon : 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    /// <summary>LoadIconWithScaleDown of a system icon at <paramref name="size"/>; 0 when none. The caller destroys it.</summary>
    private static nint ScaledDown(int id, int size)
    {
        try { return LoadIconWithScaleDown(0, id, size, size, out var h) == 0 ? h : 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    /// <summary>The size (pixels per side) of an icon, from its bitmaps (GetIconInfo); 0 when it cannot be read.</summary>
    private static int IconSizeOf(nint icon)
    {
        unsafe
        {
            ICONINFO info;
            if (!PInvoke.GetIconInfo((HICON)icon, &info)) return 0;
            try
            {
                var bmp = !info.hbmColor.IsNull ? info.hbmColor : info.hbmMask;
                BITMAP bm;
                if (PInvoke.GetObject((HGDIOBJ)(nint)bmp, sizeof(BITMAP), &bm) == 0) return 0;
                return bm.bmWidth;
            }
            finally
            {
                if (!info.hbmColor.IsNull) PInvoke.DeleteObject((HGDIOBJ)(nint)info.hbmColor);
                if (!info.hbmMask.IsNull) PInvoke.DeleteObject((HGDIOBJ)(nint)info.hbmMask);
            }
        }
    }

    /// <summary>An icon drawn at <paramref name="size"/> on white into a bitmap of this process (no window is drawn on,
    /// the icon is not changed): its pixels as 0x00RRGGBB, or empty when it cannot be drawn.</summary>
    private static uint[] Picture(nint icon, int size)
    {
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

    /// <summary>Set (to 1) to write each dialog icon's size and distances to the diagnostics log (never into events), to
    /// calibrate <see cref="DialogFacts.MaxIconDistance"/> and the margins on a real machine.</summary>
    public const string IconDiagnosticsVariable = "TRUESTEP_RECORD_DIAG_ICONS";

    private static readonly bool IconDiagnostics = System.Environment.GetEnvironmentVariable(IconDiagnosticsVariable) == "1";

    /// <summary>W5: a standard dialog's (<c>#32770</c>) icon and default button name, and what the single-button rule
    /// needs (<see cref="DialogQuery"/>). Queries with a 100 ms timeout each; null where they did not answer or there is
    /// none. The icon is the system icon with the static's icon handle, else the one its picture shows at its own size
    /// (a message box can show its own copy of a system icon).</summary>
    public static DialogQuery DialogFactsOf(nint dialog, Action<string>? log = null)
    {
        string? icon = null, dflt = null;
        nint iconStatic = PInvoke.GetDlgItem((HWND)dialog, DialogFacts.MessageBoxIconId);
        // a message box's icon: a Static control with SS_ICON (another dialog may have any control with that id)
        if (iconStatic != 0 && !DialogFacts.IsIconStatic(Win.ClassName(iconStatic), PInvoke.GetWindowLong((HWND)iconStatic, WINDOW_LONG_PTR_INDEX.GWL_STYLE)))
            iconStatic = 0;
        if (iconStatic != 0)
        {
            nint h = 0;
            if (PInvoke.SendMessageTimeout((HWND)iconStatic, DialogFacts.STM_GETICON, default, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var hIcon) != 0)
                h = (nint)hIcon;
            if (h == 0 && PInvoke.SendMessageTimeout((HWND)iconStatic, DialogFacts.STM_GETIMAGE, (WPARAM)(nuint)DialogFacts.IMAGE_ICON, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var hImage) != 0)
                h = (nint)hImage;
            if (h != 0)
            {
                icon = DialogFacts.IconName(h, Icons.Value);
                if (icon == null || IconDiagnostics)
                {
                    int size = IconSizeOf(h) is var n and >= 16 and <= 256 ? n : DialogFacts.IconSize;
                    var distances = DialogFacts.IconDistances(Picture(h, size), SystemPictures(size));
                    var byPicture = DialogFacts.NearestIcon(distances);
                    if (IconDiagnostics) log?.Invoke(DialogFacts.IconDiagnostic(size, icon != null, distances, icon ?? byPicture, DialogFacts.IconSourceDistances(Picture(h, size), SystemPictures(size))));
                    icon ??= byPicture;
                }
            }
        }
        bool answered = false;
        if (PInvoke.SendMessageTimeout((HWND)dialog, DialogFacts.DM_GETDEFID, default, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var r) != 0)
        {
            answered = true;
            if (DialogFacts.DefaultId((long)r) is { } id)
            {
                nint button = PInvoke.GetDlgItem((HWND)dialog, id);
                if (button != 0) dflt = DialogFacts.ButtonName(Win.Text(button));
            }
        }
        // a message box: its icon static, or an OK / Cancel control and no input controls (a form dialog has those)
        bool okCancel = PInvoke.GetDlgItem((HWND)dialog, 1) != 0 || PInvoke.GetDlgItem((HWND)dialog, 2) != 0;
        var children = new List<string>();
        for (nint c = PInvoke.FindWindowEx((HWND)dialog, default, null, null); c != 0 && children.Count < 64; c = PInvoke.FindWindowEx((HWND)dialog, (HWND)c, null, null))
            children.Add(Win.ClassName(c));
        bool messageBox = DialogFacts.IsMessageBox(iconStatic != 0, okCancel, children);
        return new DialogQuery(icon, dflt, answered, messageBox);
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
