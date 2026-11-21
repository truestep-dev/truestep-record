using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;

namespace Wintrail.Cli;

/// <summary>Puts text on the clipboard (CF_UNICODETEXT) for <c>wintrail context --copy</c>. Windows only.</summary>
internal static class ClipboardText
{
    private const uint CfUnicodeText = 13;

    public static bool TrySet(string text)
    {
        if (!OperatingSystem.IsWindows()) return false;
        bool open = false;
        for (int i = 0; i < 10 && !open; i++)
        {
            open = PInvoke.OpenClipboard(HWND.Null);
            if (!open) Thread.Sleep(50); // another application has it open for a moment
        }
        if (!open) return false;
        try
        {
            if (!PInvoke.EmptyClipboard()) return false;
            nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
            var h = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, bytes);
            if (h == default) return false;
            unsafe
            {
                var p = (char*)PInvoke.GlobalLock(h);
                if (p == null) { PInvoke.GlobalFree(h); return false; }
                text.AsSpan().CopyTo(new Span<char>(p, text.Length));
                p[text.Length] = '\0';
                PInvoke.GlobalUnlock(h);
            }
            if (PInvoke.SetClipboardData(CfUnicodeText, (HANDLE)(nint)h) == default)
            {
                PInvoke.GlobalFree(h);
                return false;
            }
            return true; // the clipboard owns the memory now
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }
}
