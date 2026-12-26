using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;

namespace Truestep.Record.Cli;

/// <summary>Puts text on the clipboard (CF_UNICODETEXT) for <c>truestep-record context --copy</c>. Windows only. The pack is
/// kept out of Windows clipboard history and cloud clipboard (<c>CanIncludeInClipboardHistory</c> = 0,
/// <c>CanUploadToCloudClipboard</c> = 0); other clipboard tools still see it, and the recorder records it as formats
/// only.</summary>
internal static class ClipboardText
{
    private const uint CfUnicodeText = 13;

    /// <summary>The registered formats that keep the content out of clipboard history and cloud sync.</summary>
    internal static readonly string[] PrivateFormats = ["CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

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
            if (!SetData(CfUnicodeText, System.Runtime.InteropServices.MemoryMarshal.AsBytes((text + "\0").AsSpan()))) return false;
            Span<byte> zero = stackalloc byte[4]; // DWORD 0
            foreach (var name in PrivateFormats)
            {
                uint format = PInvoke.RegisterClipboardFormat(name);
                if (format == 0 || !SetData(format, zero)) return false;
            }
            return true;
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private static unsafe bool SetData(uint format, ReadOnlySpan<byte> data)
    {
        var h = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)data.Length);
        if (h == default) return false;
        var p = PInvoke.GlobalLock(h);
        if (p == null) { PInvoke.GlobalFree(h); return false; }
        data.CopyTo(new Span<byte>(p, data.Length));
        PInvoke.GlobalUnlock(h);
        if (PInvoke.SetClipboardData(format, (HANDLE)(nint)h) == default)
        {
            PInvoke.GlobalFree(h);
            return false;
        }
        return true; // the clipboard owns the memory now
    }
}
