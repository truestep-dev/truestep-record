using System.Text.RegularExpressions;

namespace Wintrail.Browser;

/// <summary>
/// Reduces a page URL to what is recorded: <c>origin + path</c>, query string and fragment dropped; path segments that
/// look like identifiers become <c>:id</c>, e-mail addresses <c>:email</c>, free text (non-ASCII letters, spaces, more
/// than 24 characters, or the segment after a people collection such as <c>/users/</c>) <c>:name</c>, the segment after
/// <c>/search/</c> <c>:q</c>; matrix parameters (<c>;jsessionid=…</c>) are dropped. A hash route (<c>#/…</c>, <c>#!/…</c>)
/// is kept as a reduced path of its own, so single-page applications routing in the fragment still show the page.
/// The extension does the same (browser-extension/src/url.ts); both are tested against
/// browser-extension/test/vectors/url.json. Idempotent: reducing a reduced URL gives the same URL.
/// </summary>
public static partial class UrlReducer
{
    public const string IdToken = ":id", EmailToken = ":email", NameToken = ":name", QueryToken = ":q";

    private static readonly HashSet<string> NameCollections =
        ["user", "users", "customer", "customers", "people", "person", "member", "members", "account", "accounts", "profile", "profiles", "employee", "employees", "contact", "contacts"];

    private static readonly HashSet<string> QueryCollections = ["search", "q", "query", "find", "tag", "tags"];

    /// <summary>The reduced URL, or null when <paramref name="url"/> is not an absolute http(s) URL.</summary>
    public static string? Reduce(string? url)
    {
        if (!TryParse(url, out var u)) return null;
        var origin = $"{u.Scheme}://{u.IdnHost.ToLowerInvariant()}{(u.IsDefaultPort ? "" : ":" + u.Port)}";
        var path = ReducePath(u.AbsolutePath);
        return origin + (path.Length == 0 ? "/" : path) + HashRoute(u.Fragment);
    }

    /// <summary>Every segment through <see cref="Segment"/>, with the collection rules.</summary>
    internal static string ReducePath(string path)
    {
        var raw = path.Split('/');
        var output = new string[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            var s = Segment(raw[i]);
            var prev = i > 0 ? Decode(raw[i - 1].Split(';')[0]).ToLowerInvariant() : "";
            if (s.Length > 0 && s != IdToken && s != EmailToken)
            {
                if (NameCollections.Contains(prev)) s = NameToken;
                else if (QueryCollections.Contains(prev)) s = QueryToken;
            }
            output[i] = s;
        }
        return string.Join('/', output);
    }

    /// <summary>"#/orders/48213?tab=2" → "#/orders/:id"; "#!/x" → "#!/x"; an anchor ("#top") → "".</summary>
    internal static string HashRoute(string fragment)
    {
        var m = HashRoutePattern().Match(fragment);
        return m.Success ? "#" + m.Groups[1].Value + ReducePath(m.Groups[2].Value) : "";
    }

    /// <summary>The lower-case host of an absolute http(s) URL, or null.</summary>
    public static string? Host(string? url) => TryParse(url, out var u) ? u.IdnHost.ToLowerInvariant() : null;

    private static bool TryParse(string? url, out Uri u)
    {
        u = null!;
        return url != null && Uri.TryCreate(url, UriKind.Absolute, out u!) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.Host.Length > 0;
    }

    private static string Decode(string raw)
    {
        try { return Uri.UnescapeDataString(raw); }
        catch (UriFormatException) { return raw; }
    }

    /// <summary>One path segment: kept, or replaced by a token.</summary>
    internal static string Segment(string raw)
    {
        int semi = raw.IndexOf(';');
        if (semi >= 0) raw = raw[..semi];
        if (raw is "" or IdToken or EmailToken or NameToken or QueryToken) return raw;
        var decoded = Decode(raw);
        if (decoded.Contains('@')) return EmailToken;
        if (Digits().IsMatch(decoded) || Uuid().IsMatch(decoded) || Hex().IsMatch(decoded)) return IdToken;
        if (decoded.Length >= 16 && Token().IsMatch(decoded) && decoded.Any(char.IsAsciiLetter) && decoded.Any(char.IsAsciiDigit)) return IdToken;
        // free text: non-ASCII, spaces or long slugs are names, titles or search terms, not routes
        if (decoded.Any(c => c > 0x7F || char.IsWhiteSpace(c)) || decoded.Length > 24) return NameToken;
        return raw;
    }

    [GeneratedRegex(@"^#(!?)(/[^?]*)")]
    private static partial Regex HashRoutePattern();

    [GeneratedRegex(@"[0-9]{3,}|^[0-9]+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex Uuid();

    [GeneratedRegex(@"^[0-9a-f]{8,}$", RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex Token();
}
