using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Truestep.Record.Collector.Sources.Excel;

/// <summary>
/// Thin IntPtr facade over CsWin32-generated user32 / kernel32 P/Invokes (NativeMethods.txt). The signatures, constants
/// and structs come from Windows metadata; nothing here is hand-declared.
/// </summary>
internal static class Win32
{
    public static readonly uint WM_APP = PInvoke.WM_APP;
    public const uint WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 258;

    public static string ClassName(IntPtr h) { Span<char> b = stackalloc char[256]; int n = PInvoke.GetClassName((HWND)h, b); return n > 0 ? new string(b[..n]) : ""; }
    public static string Text(IntPtr h) { Span<char> b = stackalloc char[512]; int n = PInvoke.GetWindowText((HWND)h, b); return n > 0 ? new string(b[..n]) : ""; }
    public static uint ProcessIdOf(IntPtr h) { PInvoke.GetWindowThreadProcessId((HWND)h, out uint pid); return pid; }
    public static bool IsWindow(IntPtr h) => PInvoke.IsWindow((HWND)h);
    public static bool IsWindowVisible(IntPtr h) => PInvoke.IsWindowVisible((HWND)h);
    public static IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? cls, string? title)
        => PInvoke.FindWindowEx((HWND)parent, (HWND)childAfter, cls, title);
    public static uint GetCurrentThreadId() => PInvoke.GetCurrentThreadId();
    public static bool PostThreadMessage(uint tid, uint msg) => PInvoke.PostThreadMessage(tid, msg, default, default);

    public static List<IntPtr> FindTopLevel(string cls, bool visibleOnly)
    {
        var list = new List<IntPtr>();
        PInvoke.EnumWindows((h, _) =>
        {
            if (ClassName(h) == cls && (!visibleOnly || IsWindowVisible(h))) list.Add(h);
            return true;
        }, default);
        return list;
    }

    /// <summary>Waits for a message or one of <paramref name="handles"/> (MWMO_INPUTAVAILABLE). Returns the WAIT_EVENT value.</summary>
    public static uint WaitForMessageOr(ReadOnlySpan<IntPtr> handles, uint timeoutMs)
    {
        Span<HANDLE> hs = stackalloc HANDLE[handles.Length];
        for (int i = 0; i < handles.Length; i++) hs[i] = (HANDLE)handles[i];
        return (uint)PInvoke.MsgWaitForMultipleObjectsEx(hs, timeoutMs, QUEUE_STATUS_FLAGS.QS_ALLINPUT,
            MSG_WAIT_FOR_MULTIPLE_OBJECTS_EX_FLAGS.MWMO_INPUTAVAILABLE);
    }

    /// <summary>Dispatches every pending message. Returns false when WM_QUIT was seen.</summary>
    public static bool PumpPending()
    {
        while (PInvoke.PeekMessage(out var msg, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_REMOVE))
        {
            if (msg.message == PInvoke.WM_QUIT) return false;
            PInvoke.TranslateMessage(in msg);
            PInvoke.DispatchMessage(in msg);
        }
        return true;
    }

    /// <summary>A waitable handle on the process (SYNCHRONIZE), or null.</summary>
    public static Microsoft.Win32.SafeHandles.SafeFileHandle? OpenProcessForWait(uint pid)
    {
        var h = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_SYNCHRONIZE, false, pid);
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }
}
