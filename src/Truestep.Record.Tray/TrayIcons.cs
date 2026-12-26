namespace Truestep.Record.Tray;

/// <summary>The icons of <see cref="IconPixels"/> as <see cref="Icon"/>s, created once (from .ico bytes: no native handle
/// to free) at the small-icon size of the primary display.</summary>
internal static class TrayIcons
{
    private static readonly Dictionary<TrayIconKind, Icon> Cache = [];

    public static Icon Get(TrayIconKind kind)
    {
        lock (Cache)
        {
            if (!Cache.TryGetValue(kind, out var icon))
            {
                using var ms = new MemoryStream(IconPixels.ToIco(kind));
                icon = new Icon(ms, SystemInformation.SmallIconSize);
                Cache[kind] = icon;
            }
            return icon;
        }
    }
}
