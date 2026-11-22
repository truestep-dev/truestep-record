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
    /// Every URL inside a label (a UI Automation name, a window title, a page title, link text) reduced by the page-URL
    /// rule (<see cref="Reduce"/>). Browsers show history and suggestions with full query strings (Edge's address-bar
    /// dropdown: "http://host/orders?token=…"), so no label is trusted to be URL-free. Recognised:
    /// <list type="bullet">
    /// <item>any <c>scheme://</c> (http, https, ftp, file, edge, chrome, …): for http(s) the page-URL rule; for others
    /// scheme, host and the templated path; credentials (<c>user:pass@</c>) dropped;</item>
    /// <item>scheme-less <c>host/…</c>, <c>host?…</c>, <c>host#…</c>: <c>localhost</c>, an IPv4 address (not a CIDR
    /// block like <c>10.0.0.0/24</c>), a bracketed IPv6 address, or a dotted name whose top-level domain is a known one
    /// (<see cref="Tlds"/>; file names such as <c>README.md#install</c> are not hosts) or an internationalised one;
    /// with an optional <c>user@</c> (dropped) and port;</item>
    /// <item><c>mailto:</c> (its query dropped), <c>about:</c> (its query dropped), <c>data:</c> (only the media
    /// type kept), <c>javascript:</c> (nothing kept).</item>
    /// </list>
    /// A URL's path ends at whitespace unless the next word continues it (has <c>/ ? # = &amp;</c>), at quotes and
    /// angle brackets, at CJK punctuation, and at non-ASCII letters glued to an ASCII segment ("…/48213を開く").
    /// Once its query or fragment starts, everything up to a clear delimiter (" - ", " | ", a line break, a tab, a
    /// quote, the end) is part of it and dropped: query values may contain spaces. A URL that does not parse becomes
    /// <c>[url]</c>; one the rule leaves as it is (apart from ASCII letter case) is not touched. The extension does the
    /// same (browser-extension/src/url.ts, <c>reduceUrlsIn</c>); both are tested against
    /// browser-extension/test/vectors/labels.json.
    /// </summary>
    public static string ReduceUrlsIn(string label)
    {
        if (label.IndexOfAny([':', '/', '?', '#']) < 0) return label; // no URL without one of them
        var sb = new System.Text.StringBuilder(label.Length);
        int copied = 0, at = 0;
        while (at < label.Length)
        {
            var m = UrlStart().Match(label, at);
            if (!m.Success) break;
            var rewritten = RewriteUrl(label, m, out int end);
            if (rewritten == null) { at = m.Index + 1; continue; }
            sb.Append(label, copied, m.Index - copied).Append(rewritten);
            copied = at = end;
        }
        if (copied == 0) return label;
        sb.Append(label, copied, label.Length - copied);
        return sb.ToString();
    }

    /// <summary>Top-level domains a scheme-less host may end in (lower case). Not file extensions that are also
    /// country codes (md, py, sh, rs, pl, ps, …).</summary>
    public static readonly IReadOnlySet<string> Tlds = new HashSet<string>
    {
        "com", "net", "org", "edu", "gov", "mil", "int", "info", "biz", "name", "pro", "mobi", "app", "dev", "io", "ai",
        "co", "me", "tv", "cc", "us", "uk", "jp", "de", "fr", "it", "es", "nl", "ru", "cn", "kr", "tw", "hk", "sg", "au",
        "ca", "in", "br", "mx", "ch", "se", "no", "fi", "dk", "be", "at", "nz", "ie", "il", "za", "ar", "cl", "id", "my",
        "th", "vn", "ph", "tr", "gr", "cz", "hu", "ro", "pt", "ua", "eu", "asia", "online", "site", "tech", "cloud",
        "store", "shop", "blog", "xyz", "top", "club", "live", "news", "example", "test", "invalid", "local", "internal",
        "intranet", "corp", "lan", "home", "arpa",
    };

    private static string? RewriteUrl(string s, Match m, out int end)
    {
        end = m.Index + m.Length;
        if (m.Groups["opaque"].Success) return Opaque(s, m.Groups["opaque"].Value, end, out end);
        bool bare = m.Groups["bare"].Success;
        string scheme, hostPort;
        int restStart;
        if (bare)
        {
            var host = m.Groups["host"].Value;
            if (!HostLooksReal(host)) return null;
            scheme = "http";
            hostPort = m.Groups["hostport"].Value;
            restStart = end;
        }
        else
        {
            scheme = AsciiLower(m.Groups["scheme"].Value);
            int a = end;
            while (a < s.Length && s[a] is not ('/' or '?' or '#') && !IsSpace(s[a]) && !IsStop(s[a])) a++;
            var authority = s[end..a];
            if (authority.Length == 0 && scheme != "file") return null;
            int userEnd = authority.LastIndexOf('@');
            hostPort = userEnd >= 0 ? authority[(userEnd + 1)..] : authority;
            restStart = a;
        }
        end = ScanRest(s, restStart, out bool query);
        if (bare && !query && IsCidr(m.Groups["host"].Value, hostPort, s[restStart..end])) return null;
        var original = s[m.Index..end];
        var rest = s[restStart..end];
        if (!query)
        {
            // trailing sentence punctuation is not part of a URL that ended in its path
            int t = rest.Length;
            while (t > 0 && rest[t - 1] is '.' or ',' or ';' or ':' or '!' or ')' or ']' or '}') t--;
            end -= rest.Length - t;
            original = original[..(original.Length - (rest.Length - t))];
            rest = rest[..t];
        }
        var encoded = EncodeSpaces(rest);
        string? reduced;
        if (scheme is "http" or "https")
        {
            reduced = Reduce(scheme + "://" + hostPort + encoded);
            if (reduced == null) return "[url]";
            if (bare) reduced = reduced[(scheme.Length + 3)..];
            if ((rest.Length == 0 || rest[0] != '/') && reduced.EndsWith('/')) reduced = reduced[..^1]; // none added
        }
        else
        {
            int q = encoded.IndexOfAny(['?', '#']);
            reduced = scheme + "://" + AsciiLower(hostPort) + ReducePath(q >= 0 ? encoded[..q] : encoded);
        }
        return AsciiLower(reduced) == AsciiLower(original) ? original : reduced;
    }

    /// <summary><c>mailto:</c> / <c>about:</c> / <c>data:</c> / <c>javascript:</c>.</summary>
    private static string Opaque(string s, string kind, int start, out int end)
    {
        int p = start;
        switch (kind)
        {
            case "mailto":
                while (p < s.Length && s[p] is not ('?' or '#') && !IsSpace(s[p]) && !IsStop(s[p])) p++;
                end = p < s.Length && s[p] is '?' or '#' ? QueryEnd(s, p) : p;
                return "mailto:" + s[start..p];
            case "about":
                while (p < s.Length && (char.IsAsciiLetterOrDigit(s[p]) || s[p] == '-')) p++;
                end = p < s.Length && s[p] is '?' or '#' ? QueryEnd(s, p) : p;
                return "about:" + s[start..p];
            case "data":
                while (p < s.Length && (char.IsAsciiLetterOrDigit(s[p]) || s[p] is '.' or '+' or '/' or '-')) p++;
                end = p;
                if (p < s.Length && s[p] is ';' or ',') while (end < s.Length && !IsSpace(s[end]) && !IsStop(s[end])) end++;
                return "data:" + s[start..p];
            default: // javascript
                end = QueryEnd(s, p);
                return "javascript:";
        }
    }

    /// <summary>The end of a URL's path, query and fragment starting at <paramref name="p"/>; <paramref name="query"/>:
    /// a query or fragment started (everything up to a delimiter belongs to it).</summary>
    private static int ScanRest(string s, int p, out bool query)
    {
        query = false;
        bool segStart = true, segNonAscii = false;
        while (p < s.Length)
        {
            char c = s[p];
            if (c is '?' or '#') { query = true; return QueryEnd(s, p); }
            if (IsSpace(c))
            {
                if (DelimiterAt(s, p)) return p;
                int q = p;
                while (q < s.Length && IsSpace(s[q])) q++;
                int w = q;
                while (w < s.Length && !IsSpace(s[w])) w++;
                if (q == s.Length || s.AsSpan(q, w - q).IndexOfAny("/?#=&") < 0) return p;
                p = q; // the next word continues the path ("/a b?token=…")
                continue;
            }
            if (IsStop(c)) return p;
            if (c == '/') { segStart = true; segNonAscii = false; p++; continue; }
            if (c > 0x7F)
            {
                if (!segStart && !segNonAscii) return p; // "48213を開く": text glued to the URL
                segNonAscii = true;
            }
            segStart = false;
            p++;
        }
        return p;
    }

    /// <summary>Where a query or fragment starting at <paramref name="p"/> ends: at a clear delimiter or the end.</summary>
    private static int QueryEnd(string s, int p)
    {
        while (p < s.Length && !DelimiterAt(s, p) && s[p] is not ('\r' or '\n' or '\t' or '\u0085' or '\u2028' or '\u2029' or '"' or '<' or '>')) p++;
        return p;
    }

    /// <summary>" - ", " – ", " — ", " | " (window-title and label separators).</summary>
    private static bool DelimiterAt(string s, int p) =>
        p + 2 < s.Length && s[p] == ' ' && s[p + 2] == ' ' && s[p + 1] is '-' or '\u2013' or '\u2014' or '|';

    /// <summary>The whitespace both reducers know (the same explicit list in url.ts).</summary>
    public static bool IsSpace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u0085' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF'
        || c is >= '\u2000' and <= '\u200A';

    /// <summary>Characters that end a URL in text: quotes, angle brackets, backtick, CJK and full-width punctuation.</summary>
    private static bool IsStop(char c) =>
        c is '"' or '\'' or '<' or '>' or '`'
        || c is >= '\u3000' and <= '\u303F'
        || c is >= '\uFF01' and <= '\uFF0F' || c is >= '\uFF1A' and <= '\uFF20' || c is >= '\uFF3B' and <= '\uFF40' || c is >= '\uFF5B' and <= '\uFF65';

    private static string EncodeSpaces(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s) sb.Append(IsSpace(c) ? "%20" : c.ToString());
        return sb.ToString();
    }

    /// <summary>A scheme-less host is a URL's host: localhost, an IP address, a known or internationalised TLD.</summary>
    private static bool HostLooksReal(string host)
    {
        if (host == "localhost" || host.StartsWith('[') || IPv4().IsMatch(host)) return true;
        var tld = host[(host.LastIndexOf('.') + 1)..];
        return Tlds.Contains(AsciiLower(tld)) || tld.StartsWith("xn--", StringComparison.OrdinalIgnoreCase) || tld.Any(ch => ch > 0x7F);
    }

    /// <summary>"192.168.1.0/24": an IPv4 block, not a URL.</summary>
    private static bool IsCidr(string host, string hostPort, string rest) =>
        host == hostPort && IPv4().IsMatch(host) && rest.Length is 2 or 3 && rest[0] == '/' && rest[1..].All(char.IsAsciiDigit);

    /// <summary>Lower-cases ASCII letters only (the same in url.ts; no culture or Unicode case folding).</summary>
    internal static string AsciiLower(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (int i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i];
    });

    /// <summary>Where a URL starts in text (url.ts has the same pattern): a <c>scheme://</c>, an opaque scheme, or a
    /// scheme-less host (optionally after <c>user@</c>) with an optional port, followed by <c>/ ? #</c>.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9+.\-])(?:(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*)://|(?<opaque>mailto|about|data|javascript):)|(?<![\p{L}\p{N}_@.\/\-])(?<bare>(?:[A-Za-z0-9._%+~!$&*=\-]+(?::[A-Za-z0-9._%+~!$&*=\-]*)?@)?(?<hostport>(?<host>localhost|\[[0-9A-Fa-f:.]+\]|[0-9]{1,3}(?:\.[0-9]{1,3}){3}|(?:[\p{L}\p{N}](?:[\p{L}\p{N}\-]*[\p{L}\p{N}])?\.)+[\p{L}\p{N}\-]{2,63})(?::[0-9]{1,5})?))(?=[\/?#])")]
    private static partial Regex UrlStart();

    [GeneratedRegex(@"^[0-9]{1,3}(?:\.[0-9]{1,3}){3}$")]
    private static partial Regex IPv4();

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
