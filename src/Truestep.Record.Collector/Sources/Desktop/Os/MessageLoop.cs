using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>
/// A dedicated thread with a Win32 message loop, optionally with a hidden top-level window (WM_CLIPBOARDUPDATE,
/// WM_WTSSESSION_CHANGE and WM_POWERBROADCAST arrive as window messages; power broadcasts only reach top-level
/// windows). Hooks installed on this thread are called on it. Stopped by posting WM_QUIT when the token is cancelled.
/// </summary>
internal sealed class MessageLoop(string name, ThreadPriority priority = ThreadPriority.Normal)
{
    private static int _instances;
    private uint _threadId;
    private string? _className;
    private nint _hInstance;

    /// <summary>A window class name unique per loop instance: a recording restarted in the same process (the tray app)
    /// registers its classes again while the old ones may not be gone yet.</summary>
    internal static string WindowClassName(string name, int pid, int instance) => $"truestep-record-{name}-{pid}-{instance}";
    private WNDPROC? _wndProc; // kept alive while the window exists
    private Func<uint, nint, nint, nint?>? _handler;

    public nint Window { get; private set; }

    /// <summary>
    /// Runs the loop until <paramref name="ct"/> is cancelled. <paramref name="setup"/> runs on the loop thread before the
    /// loop (install hooks, register for notifications) and returns the cleanup that runs on the same thread after it.
    /// <paramref name="handler"/> receives the hidden window's messages (null = no window); return a value to handle one.
    /// </summary>
    public Task RunAsync(Func<MessageLoop, Action> setup, Func<uint, nint, nint, nint?>? handler, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler = handler;
        var thread = new Thread(() =>
        {
            Action? cleanup = null;
            try
            {
                _threadId = Win.CurrentThreadId();
                if (handler != null) CreateHiddenWindow();
                cleanup = setup(this);
            }
            catch (Exception ex)
            {
                started.TrySetResult();
                DestroyWindow();
                done.TrySetException(ex);
                return;
            }
            started.TrySetResult();
            try
            {
                while (true)
                {
                    int r = PInvoke.GetMessage(out var msg, default, 0, 0);
                    if (r <= 0) break; // WM_QUIT or error
                    PInvoke.TranslateMessage(in msg);
                    PInvoke.DispatchMessage(in msg);
                }
                cleanup?.Invoke();
                DestroyWindow();
                done.TrySetResult();
            }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "truestep-record-" + name, Priority = priority };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        started.Task.Wait(TimeSpan.FromSeconds(10));
        var reg = ct.Register(() => { if (_threadId != 0) Win.PostQuit(_threadId); });
        return done.Task.ContinueWith(t => { reg.Dispose(); return t; }, TaskScheduler.Default).Unwrap();
    }

    private unsafe void CreateHiddenWindow()
    {
        _wndProc = WndProc;
        var className = WindowClassName(name, Environment.ProcessId, Interlocked.Increment(ref _instances));
        var hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        _className = className;
        _hInstance = (nint)hInstance;
        fixed (char* cls = className)
        fixed (char* title = "truestep-record " + name)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _wndProc,
                hInstance = (HINSTANCE)(nint)hInstance,
                lpszClassName = cls,
            };
            if (PInvoke.RegisterClassEx(in wc) == 0) throw new InvalidOperationException($"RegisterClassEx failed: {Marshal.GetLastPInvokeError()}");
            // a hidden top-level window (not HWND_MESSAGE) so that WM_POWERBROADCAST is delivered too
            Window = PInvoke.CreateWindowEx(WINDOW_EX_STYLE.WS_EX_TOOLWINDOW, cls, title, WINDOW_STYLE.WS_OVERLAPPED,
                0, 0, 0, 0, default, default, (HINSTANCE)(nint)hInstance, null);
        }
        if (Window == 0) throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
    }

    private unsafe void DestroyWindow()
    {
        if (Window != 0) PInvoke.DestroyWindow((HWND)Window);
        Window = 0;
        if (_className != null)
        {
            fixed (char* cls = _className) PInvoke.UnregisterClass(cls, (HINSTANCE)_hInstance);
            _className = null;
        }
    }

    private LRESULT WndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        try
        {
            if (_handler?.Invoke(msg, (nint)(nuint)wParam, lParam) is { } r) return (LRESULT)r;
        }
        catch (Exception) { /* a window procedure must not throw into user32 */ }
        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
