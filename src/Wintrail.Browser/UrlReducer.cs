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

    /// <summary>Common route words: kept after a plural collection (<c>/orders/new</c>), and never a collection themselves
    /// (<c>/settings/profile</c>). Everything else after a plural collection is a record key (<c>/orders/sato</c> →
    /// <c>/orders/:id</c>). Same list as browser-extension/src/url.ts.</summary>
    public static readonly IReadOnlySet<string> RouteWords = new HashSet<string>
    {
        "new", "edit", "list", "view", "detail", "details", "settings", "search", "create", "add", "delete", "remove", "update",
        "show", "index", "all", "summary", "overview", "history", "export", "import", "print", "preview", "copy", "approve",
        "approval", "approvals", "cancel", "confirm", "status", "pending", "open", "closed", "active", "archived", "archive",
        "draft", "drafts", "mine", "recent", "today", "home", "help", "about", "login", "logout", "dashboard", "report",
        "reports", "items", "lines", "invoice", "invoices", "payment", "payments", "config", "admin", "api", "upload",
        "download", "bulk", "compare", "calendar", "map", "tree", "grid", "table", "form", "wizard", "step", "done",
        "complete", "completed", "inbox", "sent", "trash", "docs", "news", "assets", "static", "files", "images", "tools",
    };

    /// <summary>A plural collection noun (<c>orders</c>, <c>tickets</c>): lower-case letters ending in "s", not a route word.</summary>
    private static bool IsPluralCollection(string s) => PluralNoun().IsMatch(s) && !RouteWords.Contains(s);

    /// <summary>The reduced URL, or null when <paramref name="url"/> is not an absolute http(s) URL.</summary>
    public static string? Reduce(string? url)
    {
        if (!TryParse(url, out var u)) return null;
        var origin = $"{u.Scheme}://{HostOf(u)}{(u.IsDefaultPort ? "" : ":" + u.Port)}";
        var path = ReducePath(u.AbsolutePath);
        return origin + (path.Length == 0 ? "/" : path) + HashRoute(u.Fragment);
    }

    /// <summary>
    /// Every URL inside a label (a UI Automation name, a window title, a page title, link text) reduced by the same rule
    /// as a page URL (<see cref="Reduce"/>): <c>http(s)://…</c> and scheme-less <c>host/…</c> forms (a host name with a
    /// dot-separated top-level domain, <c>localhost</c> or an IPv4 address, followed by <c>/</c>, <c>?</c> or <c>#</c>).
    /// A URL that does not parse becomes <c>[url]</c>; one the rule leaves as it is (apart from letter case) is not
    /// touched; trailing punctuation stays outside the URL. Browsers show history and suggestions with their full query
    /// strings (Edge's address-bar dropdown: "http://host/orders?token=…"), so no label is trusted to be URL-free.
    /// The extension does the same (browser-extension/src/url.ts, <c>reduceUrlsIn</c>); both are tested against
    /// browser-extension/test/vectors/labels.json.
    /// </summary>
    public static string ReduceUrlsIn(string label)
    {
        if (label.IndexOfAny(['/', '?', '#']) < 0) return label; // no URL without one of them
        return UrlInText().Replace(label, m =>
        {
            var cut = TrailingPunctuation().Match(m.Value).Index;
            var core = m.Value[..cut];
            var trail = m.Value[cut..];
            if (core.Length == 0) return m.Value;
            bool bare = !core.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !core.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            var reduced = Reduce(bare ? "http://" + core : core);
            if (reduced == null) return "[url]" + trail;
            if (bare) reduced = reduced["http://".Length..];
            var afterScheme = bare ? core : core[(core.IndexOf("//", StringComparison.Ordinal) + 2)..];
            // no path in the label ("x.example?q=1"): none added
            int hostEnd = afterScheme.IndexOfAny(['/', '?', '#']);
            if ((hostEnd < 0 || afterScheme[hostEnd] != '/') && reduced.EndsWith('/')) reduced = reduced[..^1];
            return string.Equals(reduced, core, StringComparison.OrdinalIgnoreCase) ? m.Value : reduced + trail;
        });
    }

    /// <summary>A URL in free text: with an http(s) scheme, or a host (dotted name with a letter top-level domain,
    /// localhost, IPv4) and optional port followed by a path, query or fragment. Same pattern as url.ts.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9+.-])https?://[^\s""'<>]+|(?<![A-Za-z0-9_@.:/-])(?:localhost|[0-9]{1,3}(?:\.[0-9]{1,3}){3}|(?:[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z]{2,63})(?::[0-9]{1,5})?[/?#][^\s""'<>]*", RegexOptions.IgnoreCase)]
    private static partial Regex UrlInText();

    /// <summary>Punctuation that ends a sentence or closes a bracket after a URL ("see https://x.example/a.").</summary>
    [GeneratedRegex(@"[.,;:!?)\]}'""」』）。、]*$")]
    private static partial Regex TrailingPunctuation();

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
                else if (IsPluralCollection(prev) && Letters().IsMatch(s) && !RouteWords.Contains(s.ToLowerInvariant())) s = IdToken;
            }
            output[i] = s;
        }
        return string.Join('/', output);
    }

    /// <summary>"#/orders/48213?tab=2" → "#/orders/:id"; "#!/x" → "#!/x"; an anchor ("#top") → "".</summary>
    internal static string HashRoute(string fragment)
    {
        var m = HashRoutePattern().Match(fragment);
        if (!m.Success) return "";
        var route = m.Groups[2].Value;
        var cut = QueryStart().Match(route); // the route ends at the first query-like character or its escape
        return "#" + m.Groups[1].Value + ReducePath(cut.Success ? route[..cut.Index] : route);
    }

    /// <summary>The lower-case host of an absolute http(s) URL, or null.</summary>
    public static string? Host(string? url) => TryParse(url, out var u) ? HostOf(u) : null;

    /// <summary>The host as the browser writes it: lower-case, IDN as punycode, an IPv6 address in brackets ([::1]).</summary>
    private static string HostOf(Uri u) =>
        u.HostNameType == UriHostNameType.IPv6 ? "[" + u.IdnHost.Trim('[', ']').ToLowerInvariant() + "]" : u.IdnHost.ToLowerInvariant();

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
        if (decoded.IndexOfAny(['=', '&', '?']) >= 0) return QueryToken; // a parameter in the path (pw=hunter2)
        if (decoded.Contains('@')) return EmailToken;
        if (Digits().IsMatch(decoded) || Uuid().IsMatch(decoded) || Hex().IsMatch(decoded)) return IdToken;
        if (decoded.Length >= 16 && Token().IsMatch(decoded) && decoded.Any(char.IsAsciiLetter) && decoded.Any(char.IsAsciiDigit)) return IdToken;
        // free text: non-ASCII, spaces or long slugs are names, titles or search terms, not routes
        // free text: non-ASCII, spaces, other special characters or long slugs are names, titles or search terms
        if (!SafeSegment().IsMatch(decoded) || decoded.Length > 24) return NameToken;
        return raw;
    }

    [GeneratedRegex(@"^#(!?)(/.*)$", RegexOptions.Singleline)]
    private static partial Regex HashRoutePattern();

    [GeneratedRegex(@"[?&;]|%3f|%26|%3d", RegexOptions.IgnoreCase)]
    private static partial Regex QueryStart();

    [GeneratedRegex(@"^[A-Za-z0-9._~-]+$")]
    private static partial Regex SafeSegment();

    [GeneratedRegex(@"^[a-z]{3,}s$")]
    private static partial Regex PluralNoun();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z._-]*$")]
    private static partial Regex Letters();

    [GeneratedRegex(@"[0-9]{3,}|^[0-9]+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase)]
    private static partial Regex Uuid();

    [GeneratedRegex(@"^[0-9a-f]{8,}$", RegexOptions.IgnoreCase)]
    private static partial Regex Hex();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex Token();
}
