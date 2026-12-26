using System.Collections.Concurrent;
using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// IntPtr-level facade over the CsWin32-generated user32 / kernel32 / imm32 P/Invokes the desktop sources use
/// (NativeMethods.txt). None of these send messages to other processes except where noted (SendMessageTimeout, with a
/// timeout). Windows only.
/// </summary>
internal static class Win
{
    public const uint WM_QUIT = 0x0012, WM_CLIPBOARDUPDATE = 0x031D, WM_IME_CONTROL = 0x0283;
    public const int IMC_GETCONVERSIONMODE = 0x0001, IMC_GETOPENSTATUS = 0x0005;

    public static string ClassName(nint h)
    {
        if (h == 0) return "";
        Span<char> b = stackalloc char[256];
        int n = PInvoke.GetClassName((HWND)h, b);
        return n > 0 ? new string(b[..n]) : "";
    }

    /// <summary>GetWindowText does not send WM_GETTEXT to windows of other processes, so it cannot hang.</summary>
    public static string Text(nint h)
    {
        if (h == 0) return "";
        Span<char> b = stackalloc char[512];
        int n = PInvoke.GetWindowText((HWND)h, b);
        return n > 0 ? new string(b[..n]) : "";
    }

    public static int Pid(nint h, out uint tid)
    {
        unsafe
        {
            uint pid = 0;
            tid = PInvoke.GetWindowThreadProcessId((HWND)h, &pid);
            return (int)pid;
        }
    }

    public static int Pid(nint h) => Pid(h, out _);
    public static nint Root(nint h) => h == 0 ? 0 : (nint)PInvoke.GetAncestor((HWND)h, GET_ANCESTOR_FLAGS.GA_ROOT);
    public static nint RootOwner(nint h) => h == 0 ? 0 : (nint)PInvoke.GetAncestor((HWND)h, GET_ANCESTOR_FLAGS.GA_ROOTOWNER);
    public static nint Owner(nint h) => h == 0 ? 0 : (nint)PInvoke.GetWindow((HWND)h, GET_WINDOW_CMD.GW_OWNER);
    public static bool IsTopLevel(nint h) => h != 0 && Root(h) == h;
    public static nint Foreground() => PInvoke.GetForegroundWindow();
    public static int ExStyle(nint h) => h == 0 ? 0 : PInvoke.GetWindowLong((HWND)h, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);

    /// <summary>Classes of the window and its parents up to the top level (GetAncestor/GetClassName: no messages).</summary>
    public static IEnumerable<string> AncestorClasses(nint h)
    {
        for (int i = 0; h != 0 && i < 16; i++, h = (nint)PInvoke.GetAncestor((HWND)h, GET_ANCESTOR_FLAGS.GA_PARENT))
        {
            if (h == PInvoke.GetDesktopWindow()) yield break;
            yield return ClassName(h);
        }
    }
    public static bool IsWindow(nint h) => PInvoke.IsWindow((HWND)h);
    public static bool IsEnabled(nint h) => PInvoke.IsWindowEnabled((HWND)h);
    public static nint FromPoint(int x, int y) => PInvoke.WindowFromPoint(new System.Drawing.Point(x, y));
    public static uint TickCount() => PInvoke.GetTickCount();
    public static uint CurrentThreadId() => PInvoke.GetCurrentThreadId();
    public static void PostQuit(uint threadId) => PInvoke.PostThreadMessage(threadId, WM_QUIT, default, default);
    public static nint ConsoleWindow() => PInvoke.GetConsoleWindow();
    public static TimeSpan DoubleClickTime() => TimeSpan.FromMilliseconds(PInvoke.GetDoubleClickTime());
    public static int Metric(SYSTEM_METRICS_INDEX i) => PInvoke.GetSystemMetrics(i);

    /// <summary>
    /// Whether the keyboard layout of <paramref name="window"/>'s thread types a character for <paramref name="vk"/> with
    /// these modifiers (AltGr = Ctrl+Alt on many layouts). ToUnicodeEx with flag 0x4 does not change the keyboard state
    /// (no dead-key side effects); the character itself is discarded. Called on the input consumer thread only.
    /// </summary>
    public static unsafe bool TypesCharacter(nint window, int vk, Modifiers mods)
    {
        Pid(window, out var tid);
        var hkl = PInvoke.GetKeyboardLayout(tid);
        byte* state = stackalloc byte[256];
        if ((mods & (Modifiers.LCtrl | Modifiers.RCtrl)) != 0) state[0x11] = state[0xA2] = 0x80;
        if ((mods & (Modifiers.LAlt | Modifiers.RAlt)) != 0) state[0x12] = state[0xA5] = 0x80;
        if ((mods & (Modifiers.LShift | Modifiers.RShift)) != 0) state[0x10] = state[0xA0] = 0x80;
        char* buffer = stackalloc char[8];
        int n = PInvoke.ToUnicodeEx((uint)vk, 0, state, buffer, 8, 0x4, hkl);
        bool typed = KeyClassifier.TypesCharacter(n, n > 0 ? buffer[0] : '\0');
        new Span<char>(buffer, 8).Clear();
        return typed;
    }

    /// <summary>SendMessageTimeout(WM_NULL, SMTO_ABORTIFHUNG): false on timeout, hung or gone.</summary>
    public static bool Ping(nint h, uint timeoutMs) =>
        PInvoke.SendMessageTimeout((HWND)h, 0, default, default, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, timeoutMs, out _) != 0;

    /// <summary>Keyboard layout (HKL) and IME open / conversion state of the window's thread. The IME queries go to the
    /// default IME window with SendMessageTimeout (100 ms); null when they did not answer.</summary>
    public static (long hkl, bool? open, long? conversion) InputState(nint h)
    {
        Pid(h, out var tid);
        long hkl = (long)(nint)PInvoke.GetKeyboardLayout(tid);
        var ime = (nint)PInvoke.ImmGetDefaultIMEWnd((HWND)h);
        if (ime == 0) return (hkl, null, null);
        bool? open = PInvoke.SendMessageTimeout((HWND)ime, WM_IME_CONTROL, IMC_GETOPENSTATUS, 0, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var o) != 0 ? o != 0 : null;
        long? conv = PInvoke.SendMessageTimeout((HWND)ime, WM_IME_CONTROL, IMC_GETCONVERSIONMODE, 0, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 100, out var c) != 0 ? (long)c : null;
        return (hkl, open, conv);
    }
}

/// <summary>pid → executable path (QueryFullProcessImageName with limited rights; process name for elevated processes).
/// Cached for 10 minutes. Thread-safe.</summary>
internal static class Processes
{
    private static readonly ConcurrentDictionary<int, (string? exe, long at)> Cache = new();

    private static long _misses, _missTotalUs, _missMaxUs;
    /// <summary>Cache misses (OpenProcess + QueryFullProcessImageName) and their cost, for source health.</summary>
    public static string Stats() =>
        $"exeMisses={Interlocked.Read(ref _misses)} exeMissMaxUs={Interlocked.Read(ref _missMaxUs)} " +
        $"exeMissAvgUs={(Interlocked.Read(ref _misses) is var n && n > 0 ? Interlocked.Read(ref _missTotalUs) / n : 0)}";

    public static string? Exe(int pid)
    {
        if (pid <= 0) return null;
        long now = Stopwatch.GetTimestamp();
        if (Cache.TryGetValue(pid, out var c) && Stopwatch.GetElapsedTime(c.at, now) < TimeSpan.FromMinutes(10)) return c.exe;
        try { return Lookup(pid, now); }
        finally
        {
            long us = (long)Stopwatch.GetElapsedTime(now).TotalMicroseconds;
            Interlocked.Increment(ref _misses);
            Interlocked.Add(ref _missTotalUs, us);
            if (us > Interlocked.Read(ref _missMaxUs)) Interlocked.Exchange(ref _missMaxUs, us);
        }
    }

    /// <summary>The executable path of a process now, bypassing the cache (for security checks: pids are reused).</summary>
    public static string? ExeNow(int pid) => pid > 0 ? Lookup(pid, Stopwatch.GetTimestamp()) : null;

    private static string? Lookup(int pid, long now)
    {
        string? exe = null;
        using (var h = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid))
        {
            if (!h.IsInvalid)
            {
                Span<char> b = stackalloc char[1024];
                uint size = (uint)b.Length;
                if (PInvoke.QueryFullProcessImageName(h, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, b, ref size)) exe = new string(b[..(int)size]);
            }
        }
        if (exe == null)
        {
            try { using var p = Process.GetProcessById(pid); exe = p.ProcessName + ".exe"; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
        }
        if (Cache.Count > 4096) Cache.Clear();
        Cache[pid] = (exe, now);
        return exe;
    }

    /// <summary>App info of a process with the title and technology of a top-level window (null when the exe is unknown).</summary>
    public static RawApp? App(int pid, nint topLevel, string? frameworkId = null)
    {
        var exe = Exe(pid);
        if (exe == null) return null;
        var title = topLevel != 0 ? Win.Text(topLevel) : null;
        return new RawApp(pid, exe, string.IsNullOrEmpty(title) ? null : title,
            AppTechMap.Classify(topLevel != 0 ? Win.ClassName(topLevel) : null, frameworkId));
    }
}
