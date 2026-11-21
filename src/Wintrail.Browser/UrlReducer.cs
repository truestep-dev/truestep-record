using System.Text.RegularExpressions;

namespace Wintrail.Browser;

/// <summary>
/// Reduces a page URL to what is recorded: <c>origin + path</c>, query string and fragment dropped, path segments that
/// look like identifiers replaced by <c>:id</c> (an e-mail address by <c>:email</c>), matrix parameters (<c>;jsessionid=…</c>)
/// dropped. The extension does the same (browser-extension/src/url.ts); both are tested against
/// browser-extension/test/vectors/url.json. Idempotent: reducing a reduced URL gives the same URL.
/// </summary>
public static partial class UrlReducer
{
    public const string IdToken = ":id", EmailToken = ":email";

    /// <summary>The reduced URL, or null when <paramref name="url"/> is not an absolute http(s) URL.</summary>
    public static string? Reduce(string? url)
    {
        if (!TryParse(url, out var u)) return null;
        var origin = $"{u.Scheme}://{u.IdnHost.ToLowerInvariant()}{(u.IsDefaultPort ? "" : ":" + u.Port)}";
        var segments = u.AbsolutePath.Split('/');
        for (int i = 0; i < segments.Length; i++) segments[i] = Segment(segments[i]);
        var path = string.Join('/', segments);
        return origin + (path.Length == 0 ? "/" : path);
    }

    /// <summary>The lower-case host of an absolute http(s) URL, or null.</summary>
    public static string? Host(string? url) => TryParse(url, out var u) ? u.IdnHost.ToLowerInvariant() : null;

    private static bool TryParse(string? url, out Uri u)
    {
        u = null!;
        return url != null && Uri.TryCreate(url, UriKind.Absolute, out u!) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.Host.Length > 0;
    }

    /// <summary>One path segment: kept, or replaced by <see cref="IdToken"/> / <see cref="EmailToken"/>.</summary>
    internal static string Segment(string raw)
    {
        int semi = raw.IndexOf(';');
        if (semi >= 0) raw = raw[..semi];
        if (raw.Length == 0) return raw;
        string decoded;
        try { decoded = Uri.UnescapeDataString(raw); }
        catch (UriFormatException) { decoded = raw; }
        if (decoded.Contains('@')) return EmailToken;
        if (Digits().IsMatch(decoded) || Uuid().IsMatch(decoded) || Hex().IsMatch(decoded)) return IdToken;
        if (decoded.Length >= 16 && Token().IsMatch(decoded) && decoded.Any(char.IsAsciiLetter) && decoded.Any(char.IsAsciiDigit)) return IdToken;
        return raw;
    }

    [GeneratedRegex(@"[0-9]{3,}|^[0-9]+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex Uuid();

    [GeneratedRegex(@"^[0-9a-f]{8,}$", RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex Token();
}
