namespace Truestep.Record.Tray;

/// <summary>
/// The tray icons, drawn in code (no binary assets): premultiplication-free 32-bit ARGB pixels, row by row, anti-aliased
/// by 4×4 supersampling. The WinForms layer turns them into an <c>Icon</c>.
/// </summary>
public static class IconPixels
{
    private const uint Transparent = 0x00000000;
    private const uint Red = 0xFFD93025, RedEdge = 0xFF8C1D18;
    private const uint Grey = 0xFF70757A, GreyEdge = 0xFF3C4043, White = 0xFFFFFFFF;
    private const uint Amber = 0xFFF9AB00, AmberEdge = 0xFF8A5A00, Dark = 0xFF202124;

    /// <summary>ARGB pixels of a <paramref name="size"/>×<paramref name="size"/> icon.</summary>
    public static uint[] Render(TrayIconKind kind, int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 8);
        var px = new uint[size * size];
        const int ss = 4;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                // average the supersamples per channel (alpha-weighted)
                double a = 0, r = 0, g = 0, b = 0;
                for (int sy = 0; sy < ss; sy++)
                    for (int sx = 0; sx < ss; sx++)
                    {
                        double u = (x + (sx + 0.5) / ss) / size, v = (y + (sy + 0.5) / ss) / size; // 0..1
                        uint c = Shade(kind, u, v);
                        double ca = (c >> 24) / 255.0;
                        a += ca;
                        r += ca * ((c >> 16) & 0xFF);
                        g += ca * ((c >> 8) & 0xFF);
                        b += ca * (c & 0xFF);
                    }
                if (a == 0) { px[y * size + x] = Transparent; continue; }
                uint A = (uint)Math.Round(a / (ss * ss) * 255), R = (uint)Math.Round(r / a), G = (uint)Math.Round(g / a), B = (uint)Math.Round(b / a);
                px[y * size + x] = (A << 24) | (R << 16) | (G << 8) | B;
            }
        return px;
    }

    /// <summary>Sizes put in one .ico, so Windows picks the right one for the display scale (100 % … 300 %).</summary>
    public static IReadOnlyList<int> IcoSizes { get; } = [16, 20, 24, 32, 40, 48];

    /// <summary>An .ico file (32-bit BMP images with alpha, one per size) for <c>new System.Drawing.Icon(stream, size)</c>:
    /// no native icon handle to leak and nothing to P/Invoke.</summary>
    public static byte[] ToIco(TrayIconKind kind, IReadOnlyList<int>? sizes = null)
    {
        sizes ??= IcoSizes;
        var images = sizes.Select(s => Bmp(Render(kind, s), s)).ToList();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Count);           // ICONDIR
        int offset = 6 + 16 * sizes.Count;
        for (int i = 0; i < sizes.Count; i++)                                              // ICONDIRENTRY
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0); w.Write((ushort)1); w.Write((ushort)32);
            w.Write((uint)images[i].Length); w.Write((uint)offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>One icon image: BITMAPINFOHEADER (height doubled for the mask), BGRA rows bottom-up, an all-zero AND mask.</summary>
    private static byte[] Bmp(uint[] px, int size)
    {
        int maskStride = (size + 31) / 32 * 4;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(40); w.Write(size); w.Write(size * 2); w.Write((ushort)1); w.Write((ushort)32);
        w.Write(0); w.Write(size * size * 4 + maskStride * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = size - 1; y >= 0; y--)
            for (int x = 0; x < size; x++) w.Write(px[y * size + x]); // little endian ARGB = B, G, R, A
        w.Write(new byte[maskStride * size]);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Colour at (u, v) in the unit square.</summary>
    private static uint Shade(TrayIconKind kind, double u, double v)
    {
        double dx = u - 0.5, dy = v - 0.5, d = Math.Sqrt(dx * dx + dy * dy);
        switch (kind)
        {
            case TrayIconKind.Recording:
                return d <= 0.40 ? Red : d <= 0.47 ? RedEdge : Transparent;
            case TrayIconKind.RecordingValues:
                return d <= 0.40 ? (d is >= 0.13 and <= 0.24 ? White : Red) : d <= 0.47 ? RedEdge : Transparent;
            case TrayIconKind.Paused:
                if (d > 0.47) return Transparent;
                if (d > 0.40) return GreyEdge;
                bool bar = v is >= 0.28 and <= 0.72 && (u is >= 0.32 and <= 0.45 || u is >= 0.55 and <= 0.68);
                return bar ? White : Grey;
            case TrayIconKind.Error:
            {
                // triangle with apex at the top: inside when below both slanted edges and above the base
                const double top = 0.06, bottom = 0.94;
                if (v < top || v > bottom) return Transparent;
                double half = (v - top) / (bottom - top) * 0.47;
                double inset = Math.Abs(dx);
                if (inset > half) return Transparent;
                bool edge = inset > half - 0.07 || v > bottom - 0.07;
                bool mark = Math.Abs(dx) <= 0.06 && (v is >= 0.34 and <= 0.68 || v is >= 0.75 and <= 0.85);
                return mark ? Dark : edge ? AmberEdge : Amber;
            }
            default: // Idle: grey ring
                return d is >= 0.30 and <= 0.45 ? Grey : Transparent;
        }
    }
}
