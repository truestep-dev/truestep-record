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
        try
        {
            if (!TryParse(url, out var u)) return null;
            var origin = $"{u.Scheme}://{HostOf(u)}{(u.IsDefaultPort ? "" : ":" + u.Port)}";
            var path = ReducePath(u.AbsolutePath);
            return origin + (path.Length == 0 ? "/" : path) + HashRoute(u.Fragment);
        }
        catch (Exception) { return null; } // Uri.IdnHost throws for some hosts a page controls ("https://\u0301x.example/")
    }

    /// <summary>A label is cut to this many UTF-16 code units (not inside a surrogate pair) before URLs in it are looked
    /// for: labels are capped at 200 characters anyway, and the scan stays linear and fast for any input.</summary>
    public const int MaxLabelScan = 512;

    /// <summary>
    /// URLs inside a label (a UI Automation name, a window title, a page title, link text): browsers show history and
    /// suggestions with full query strings (Edge's address-bar dropdown: "http://host/orders?token=…"), so no label is
    /// trusted to be URL-free. Conservative, in layers (browser-extension/src/url.ts does exactly the same; both run
    /// browser-extension/test/vectors/labels.json and the generated label-fuzz.json):
    /// <list type="number">
    /// <item><b>Safety.</b> The label is cut to <see cref="MaxLabelScan"/>; one left-to-right pass that always moves
    /// forward by whole code points; no URL parser, no IDN conversion; anything unexpected gives <c>[url]</c>.</item>
    /// <item><b>Queries, whatever the host.</b> A <c>?</c>, <c>#</c>, <c>&amp;</c> or <c>;</c> (also <c>%3F</c>,
    /// <c>%23</c>, <c>%26</c>) in URL-like text (its run of non-space text so far, or an earlier run since the last
    /// delimiter, contains <c>/</c>, <c>.</c> or <c>:</c>), followed by a parameter (<c>k=v</c>, <c>k=</c>) or, for <c>?</c> / <c>#</c>, by a token of 16+
    /// URL characters: dropped up to the next delimiter (" - ", " | ", " – ", " — ", a line break, a quote, a
    /// closing bracket, the end) — query values may contain spaces.</item>
    /// <item><b>URLs whose path is templated</b> like a page URL's (<see cref="ReducePath"/>): an explicit
    /// <c>scheme://</c> (any letter case, full-width forms too; <c>http:/</c> and backslashes for http(s)),
    /// <c>//host</c>, and scheme-less <c>localhost</c>, IP addresses and ASCII host names with a common top-level
    /// domain (<see cref="Tlds"/>) followed by a path. Host names keep their text (ASCII lower-cased); non-ASCII hosts
    /// are not templated. A recognised URL's query is dropped to the next delimiter, its fragment unless it is a hash
    /// route (<c>#/…</c>, reduced). A path ends at whitespace, quotes, CJK punctuation and at non-ASCII text glued to an
    /// ASCII segment ("…/48213を開く").</item>
    /// <item><b>Credentials</b> (<c>user:pass@</c>, also scheme-less <c>admin@host/…</c>) are dropped.</item>
    /// <item><c>javascript:</c> keeps nothing up to the next delimiter, <c>data:</c> only its media type.</item>
    /// </list>
    /// Idempotent: reducing a reduced label gives the same label.
    /// </summary>
    public static string ReduceUrlsIn(string label)
    {
        try { return ScanLabel(label); }
        catch (Exception) { return "[url]"; } // never let a label stop the recording
    }

    /// <summary>Top-level domains a scheme-less host may end in (lower case): generic, country and common brand-free
    /// ones. Not those that are also file extensions (md, py, sh, rs, pl, ps, zip, mov, …).</summary>
    public static readonly IReadOnlySet<string> Tlds = new HashSet<string>
    {
        "com", "net", "org", "edu", "gov", "mil", "int", "info", "biz", "name", "pro", "mobi", "app", "dev", "io", "ai",
        "co", "me", "tv", "cc", "fm", "to", "ly", "ms", "so", "gg", "gle", "page", "link", "site", "online", "tech",
        "cloud", "store", "shop", "blog", "xyz", "top", "club", "live", "news", "media", "studio", "design", "art",
        "tokyo", "osaka", "nagoya", "yokohama", "kyoto", "jp", "us", "uk", "de", "fr", "it", "es", "nl", "ru", "cn",
        "kr", "tw", "hk", "sg", "au", "ca", "in", "br", "mx", "ch", "se", "no", "fi", "dk", "be", "at", "nz", "ie", "il",
        "za", "ar", "cl", "id", "my", "th", "vn", "ph", "tr", "gr", "cz", "hu", "ro", "pt", "ua", "eu", "asia", "global",
        "world", "today", "work", "works", "network", "systems", "solutions", "services", "company", "group", "email",
        "support", "help", "zone", "space", "website", "digital", "agency", "jobs", "careers", "events", "team", "chat",
        "example", "test", "invalid", "localhost", "local", "internal", "intranet", "corp", "lan", "home", "arpa",
    };

    private static string ScanLabel(string label)
    {
        var s = label.Length <= MaxLabelScan ? label : label[..(char.IsHighSurrogate(label[MaxLabelScan - 1]) ? MaxLabelScan - 1 : MaxLabelScan)];
        var f = Fold(s);
        if (f.IndexOfAny([':', '/', '\\', '?', '#', '&', ';', '%']) < 0) return s;
        var o = new System.Text.StringBuilder(s.Length);
        int n = s.Length, i = 0, credStart = 0;
        // runUrlish: the current run of non-space text has '/', '.', ':' or '\' (or a URL) so far; segUrlish: an
        // earlier run did, since the last delimiter (" - ", " | ", …): text after a URL with spaces in its path
        bool runUrlish = false, segUrlish = false;
        while (i < n)
        {
            if (IsSpace(s[i]))
            {
                if (DelimiterAt(s, i)) segUrlish = false;
                else segUrlish |= runUrlish;
                runUrlish = false;
                o.Append(s[i]);
                i++;
                credStart = o.Length;
                continue;
            }
            string? r;
            int end;
            bool cred = false;
            if ((r = Opaque(s, f, i, out end)) != null || (r = SchemeUrl(s, f, i, out end)) != null
                || (r = SlashSlashUrl(s, f, i, out end)) != null || (r = BareUrl(s, f, i, out end, out cred)) != null)
            {
                if (cred) o.Length = credStart; // "admin:pw@host/…": the user part goes
                o.Append(r);
                i = Math.Max(end, i + 1);
                runUrlish = true;
                continue;
            }
            int ml = QueryMarker(f, i);
            if (ml > 0 && (runUrlish || segUrlish) && QueryQualifies(f, i, ml))
            {
                i = QueryEnd(s, i);
                continue;
            }
            char c = f[i];
            o.Append(s[i]);
            if (char.IsHighSurrogate(s[i]) && i + 1 < n && char.IsLowSurrogate(s[i + 1])) { o.Append(s[i + 1]); i += 2; }
            else i++;
            if (c is '(' or '[' or '<' or '=' or '"' or '\'') credStart = o.Length;
            if (c is '/' or '.' or ':' or '\\') runUrlish = true;
        }
        return o.ToString();
    }

    /// <summary>Full-width ASCII forms (U+FF01–U+FF5E) as ASCII, one code unit each (indexes stay the same).</summary>
    internal static string Fold(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (int k = 0; k < src.Length; k++) span[k] = src[k] is >= '\uFF01' and <= '\uFF5E' ? (char)(src[k] - 0xFEE0) : src[k];
    });

    private static bool AsciiAlnum(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool StartsWithAscii(string f, int i, string word)
    {
        if (i + word.Length > f.Length) return false;
        for (int k = 0; k < word.Length; k++)
        {
            char c = f[i + k];
            if ((c is >= 'A' and <= 'Z' ? (char)(c + 32) : c) != word[k]) return false;
        }
        return true;
    }

    /// <summary><c>javascript:</c> (nothing kept up to a delimiter) and <c>data:</c> (the media type kept).</summary>
    private static string? Opaque(string s, string f, int i, out int end)
    {
        end = i;
        if (i > 0 && (AsciiAlnum(f[i - 1]) || f[i - 1] is '+' or '.' or '-')) return null;
        if (StartsWithAscii(f, i, "javascript:")) { end = QueryEnd(s, i + 11, quotes: false); return s[i..(i + 11)]; }
        if (!StartsWithAscii(f, i, "data:")) return null;
        int p = i + 5;
        while (p < f.Length && (AsciiAlnum(f[p]) || f[p] is '.' or '+' or '/' or '-')) p++;
        end = p;
        if (p < f.Length && f[p] is ';' or ',') while (end < f.Length && !IsSpace(s[end])) end++;
        return s[i..p];
    }

    /// <summary>A <c>scheme://</c> URL (http(s) also with one slash or backslashes).</summary>
    private static string? SchemeUrl(string s, string f, int i, out int end)
    {
        end = i;
        int n = f.Length;
        if (!(f[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) return null;
        if (i > 0 && (AsciiAlnum(f[i - 1]) || f[i - 1] is '+' or '.' or '-')) return null;
        int j = i + 1;
        while (j < n && (AsciiAlnum(f[j]) || f[j] is '+' or '.' or '-')) j++;
        if (j - i < 2 || j >= n || f[j] != ':') return null; // one letter: a drive (C:\)
        var scheme = AsciiLower(f[i..j]);
        int k = j + 1, seps = 0;
        while (k < n && seps < 2 && f[k] is '/' or '\\') { k++; seps++; }
        bool web = scheme is "http" or "https";
        if (!(seps == 2 && (f[j + 1] == '/' || web) || web && seps == 1)) return null;
        // credentials: the last '@' before the path (a password may contain spaces when it follows "user:")
        int hostStart = k, limit = k;
        while (limit < n && limit - k < 128 && f[limit] is not ('/' or '\\' or '?') && !DelimiterAt(s, limit) && s[limit] is not ('\r' or '\n' or '\t' or '"' or '<' or '>')) limit++;
        int at = limit > k ? f.LastIndexOf('@', limit - 1, limit - k) : -1;
        if (at >= k && UserInfo(s, f, k, at)) hostStart = at + 1;
        int hostEnd = hostStart;
        while (hostEnd < n && !IsSpace(s[hostEnd]) && f[hostEnd] is not ('/' or '\\' or '?' or '#') && !IsStop(s[hostEnd], f[hostEnd])) hostEnd++;
        var host = f[hostStart..hostEnd];
        bool ascii = host.All(ch => ch < 0x80);
        if (!ascii || (host.Length == 0 && scheme != "file"))
        {
            // not templated (a non-ASCII host): only the credentials go; the query rule still applies to the rest
            end = hostEnd;
            return s[i..k] + s[hostStart..hostEnd];
        }
        return Finish(s, f, i, scheme + "://", host, hostEnd, scheme, out end);
    }

    /// <summary>Text between "scheme://" and '@' that is a user part: no whitespace, or "user:pass" with spaces in the
    /// password and no dot before the '@'.</summary>
    private static bool UserInfo(string s, string f, int from, int at)
    {
        bool space = false, dot = false, colon = false;
        for (int p = from; p < at; p++)
        {
            if (IsSpace(s[p])) { if (!colon) return false; space = true; }
            else if (f[p] == '.') dot = true;
            else if (f[p] == ':' && !space) colon = true;
        }
        return !space || !dot;
    }

    /// <summary>A protocol-relative <c>//host/…</c>.</summary>
    private static string? SlashSlashUrl(string s, string f, int i, out int end)
    {
        end = i;
        if (i + 2 >= f.Length || f[i] != '/' || f[i + 1] != '/') return null;
        if (i > 0 && (AsciiAlnum(f[i - 1]) || f[i - 1] is ':' or '/' or '\\' or '.' or '_' or '-')) return null;
        int hostEnd = HostAt(f, i + 2);
        if (hostEnd < 0) return null;
        return Finish(s, f, i, "//", f[(i + 2)..hostEnd], hostEnd, "", out end);
    }

    /// <summary>A scheme-less <c>host/…</c> (<paramref name="cred"/>: right after '@', the user part before it goes).</summary>
    private static string? BareUrl(string s, string f, int i, out int end, out bool cred)
    {
        end = i;
        cred = false;
        if (i > 0 && (AsciiAlnum(f[i - 1]) || f[i - 1] is '_' or '.' or '-' or '/' or '\\')) return null;
        int hostEnd = HostAt(f, i);
        if (hostEnd < 0 || hostEnd >= f.Length || f[hostEnd] is not ('/' or '\\')) return null;
        var host = f[i..hostEnd];
        // "10.0.0.0/24": an address block
        if (IPv4().IsMatch(host))
        {
            int p = hostEnd + 1, d = 0;
            while (p < f.Length && f[p] is >= '0' and <= '9') { p++; d++; }
            if (d is 1 or 2 && (p == f.Length || IsSpace(s[p]))) return null;
        }
        cred = i > 0 && f[i - 1] == '@';
        return Finish(s, f, i, "", host, hostEnd, "", out end);
    }

    /// <summary>The end of a host at <paramref name="i"/> (with an optional port; a trailing dot allowed), or -1:
    /// localhost, an IPv4 address, a bracketed IPv6 address, or an ASCII name with a top-level domain in <see cref="Tlds"/>.</summary>
    private static int HostAt(string f, int i)
    {
        int n = f.Length, p = i;
        if (p < n && f[p] == '[')
        {
            int q = p + 1;
            while (q < n && (Uri.IsHexDigit(f[q]) || f[q] is ':' or '.')) q++;
            if (q >= n || f[q] != ']' || q == p + 1) return -1;
            p = q + 1;
        }
        else
        {
            int labels = 0, lastStart = p;
            while (true)
            {
                int q = p;
                while (q < n && (AsciiAlnum(f[q]) || f[q] is '_' or '-')) q++;
                if (q == p) break;
                labels++;
                lastStart = p;
                p = q;
                if (p + 1 < n && f[p] == '.' && (AsciiAlnum(f[p + 1]) || f[p + 1] is '_' or '-')) { p++; continue; }
                break;
            }
            if (labels == 0) return -1;
            var name = f[i..p];
            var tld = AsciiLower(f[lastStart..p]);
            bool ok = AsciiLower(name) == "localhost" || IPv4().IsMatch(name)
                || labels >= 2 && Tlds.Contains(tld) && tld.All(ch => ch is >= 'a' and <= 'z');
            if (!ok) return -1;
            if (p < n && f[p] == '.') p++; // "example.com./"
        }
        if (p < n && f[p] == ':')
        {
            int q = p + 1;
            while (q < n && q - p <= 5 && f[q] is >= '0' and <= '9') q++;
            if (q > p + 1) p = q;
        }
        return p;
    }

    /// <summary>A recognised URL from its host on: path templated, query dropped to a delimiter, fragment dropped
    /// unless a hash route; the original text when nothing changes but ASCII letter case.</summary>
    private static string Finish(string s, string f, int start, string prefix, string host, int hostEnd, string scheme, out int end)
    {
        int n = f.Length, p = hostEnd;
        bool segStart = true, segNonAscii = false;
        while (p < n)
        {
            char c = f[p];
            if (IsSpace(s[p]) || IsStop(s[p], c) || c is '?' or '#') break;
            if (c is '/' or '\\') { segStart = true; segNonAscii = false; p++; continue; }
            if (c > 0x7F)
            {
                if (!segStart && !segNonAscii) break; // text glued to the URL
                segNonAscii = true;
            }
            segStart = false;
            p += char.IsHighSurrogate(s[p]) && p + 1 < n && char.IsLowSurrogate(s[p + 1]) ? 2 : 1;
        }
        int pathEnd = p;
        string suffix = "";
        if (p < n && f[p] == '?') end = QueryEnd(s, p);
        else if (p < n && f[p] == '#')
        {
            int q = p;
            while (q < n && !IsSpace(s[q]) && !IsStop(s[q], f[q])) q++;
            var fragment = f[p..q];
            if (HashRoutePattern().IsMatch(fragment))
            {
                // a hash route: kept reduced (cut at its own query, which goes to the next delimiter)
                suffix = HashRoute(fragment);
                end = QueryStart().IsMatch(fragment) ? QueryEnd(s, p) : q;
            }
            else end = fragment.Contains('=') ? QueryEnd(s, p) : q; // parameters, or an anchor (dropped)
        }
        else
        {
            // trailing sentence punctuation is not part of the URL
            while (pathEnd > hostEnd && f[pathEnd - 1] is '.' or ',' or ';' or ':' or '!' or ')' or ']' or '}') pathEnd--;
            end = pathEnd;
        }
        var path = f[hostEnd..pathEnd].Replace('\\', '/');
        string reducedPath;
        if (scheme == "file" && path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && (path.Length == 3 || path[3] == '/'))
            reducedPath = path[..3] + ReducePath(path[3..]); // a drive letter stays
        else reducedPath = ReducePath(path);
        var reduced = prefix + AsciiLower(host) + reducedPath + suffix;
        return AsciiLower(reduced) == AsciiLower(f[start..end]) ? s[start..end] : reduced;
    }

    /// <summary>A query marker at <paramref name="i"/>: its length (1, or 3 for %3F / %23 / %26), else 0.</summary>
    private static int QueryMarker(string f, int i)
    {
        if (f[i] is '?' or '#' or '&' or ';') return 1;
        if (f[i] == '%' && i + 2 < f.Length && (f[i + 1] == '3' && f[i + 2] is 'F' or 'f' || f[i + 1] == '2' && f[i + 2] is '3' or '6')) return 3;
        return 0;
    }

    /// <summary>The query rule (the caller checked the marker is in or after URL-ish text): the marker starts
    /// parameters, or (<c>?</c>, <c>#</c>) a long token.</summary>
    private static bool QueryQualifies(string f, int i, int ml)
    {
        int t = i + ml, e = t;
        bool eq = false, token = true;
        while (e < f.Length && !IsSpace(f[e]))
        {
            char c = f[e];
            if (c == '=' || c == '%' && e + 2 < f.Length && f[e + 1] == '3' && f[e + 2] is 'D' or 'd') eq = true;
            if (!(AsciiAlnum(c) || c is '.' or '_' or '~' or '%' or '+' or '/' or '-')) token = false;
            e++;
        }
        bool question = f[i] is '?' or '#' || ml == 3 && f[i + 1] == '3' || ml == 3 && f[i + 2] == '3';
        return eq || question && token && e - t >= 16;
    }

    /// <summary>Where a query starting at <paramref name="p"/> ends: at a delimiter, a line break, a quote, an
    /// angle bracket, a closing CJK bracket, or the end.</summary>
    private static int QueryEnd(string s, int p, bool quotes = true)
    {
        while (p < s.Length && !DelimiterAt(s, p) && s[p] is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
               && !(quotes && s[p] is '"' or '\'' or '<' or '>' or '\u300D' or '\u300F' or '\u3011' or '\u3009' or '\u300B' or '\uFF09')) p++;
        return p;
    }

    /// <summary>" - ", " – ", " — ", " | " (window-title and label separators).</summary>
    private static bool DelimiterAt(string s, int p) =>
        p + 2 < s.Length && s[p] == ' ' && s[p + 2] == ' ' && s[p + 1] is '-' or '\u2013' or '\u2014' or '|';

    /// <summary>The whitespace both reducers know (the same explicit list in url.ts).</summary>
    public static bool IsSpace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u0085' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF'
        || c is >= '\u2000' and <= '\u200A';

    /// <summary>Characters that end a URL's host or path: quotes, angle brackets, backtick, CJK punctuation, a
    /// full-width closing parenthesis (also where a dropped query ends).</summary>
    private static bool IsStop(char original, char folded) =>
        folded is '"' or '\'' or '<' or '>' or '`' || original is >= '\u3000' and <= '\u303F' or '\uFF09';

    /// <summary>Lower-cases ASCII letters only (the same in url.ts; no culture or Unicode case folding).</summary>
    internal static string AsciiLower(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (int k = 0; k < src.Length; k++) span[k] = src[k] is >= 'A' and <= 'Z' ? (char)(src[k] + 32) : src[k];
    });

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
            var prev = i > 0 ? AsciiLower(Decode(raw[i - 1].Split(';')[0])) : "";
            if (s.Length > 0 && s != IdToken && s != EmailToken)
            {
                if (NameCollections.Contains(prev)) s = NameToken;
                else if (QueryCollections.Contains(prev)) s = QueryToken;
                else if (IsPluralCollection(prev) && Letters().IsMatch(s) && !RouteWords.Contains(AsciiLower(s))) s = IdToken;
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
    public static string? Host(string? url)
    {
        try { return TryParse(url, out var u) ? HostOf(u) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>The host as the browser writes it: lower-case, IDN as punycode, an IPv6 address in brackets ([::1]).</summary>
    private static string HostOf(Uri u) =>
        u.HostNameType == UriHostNameType.IPv6 ? "[" + u.IdnHost.Trim('[', ']').ToLowerInvariant() + "]" : u.IdnHost.ToLowerInvariant();

    private static bool TryParse(string? url, out Uri u)
    {
        u = null!;
        return url != null && Uri.TryCreate(url, UriKind.Absolute, out u!) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            && u.Host.Length > 0;
    }

    /// <summary>Percent-decoding as JavaScript's <c>decodeURIComponent</c> does it (the extension's reducer): every
    /// <c>%XX</c> run decoded as strict UTF-8; a malformed escape or invalid UTF-8 leaves the whole segment as it is.</summary>
    private static string Decode(string raw)
    {
        if (raw.IndexOf('%') < 0) return raw;
        var sb = new System.Text.StringBuilder(raw.Length);
        var bytes = new List<byte>();
        var strict = new System.Text.UTF8Encoding(false, true);
        try
        {
            for (int i = 0; i < raw.Length;)
            {
                if (raw[i] == '%')
                {
                    if (i + 2 >= raw.Length || !Uri.IsHexDigit(raw[i + 1]) || !Uri.IsHexDigit(raw[i + 2])) return raw;
                    bytes.Add(Convert.ToByte(raw.Substring(i + 1, 2), 16));
                    i += 3;
                    continue;
                }
                if (bytes.Count > 0) { sb.Append(strict.GetString(bytes.ToArray())); bytes.Clear(); }
                sb.Append(raw[i]);
                i++;
            }
            if (bytes.Count > 0) sb.Append(strict.GetString(bytes.ToArray()));
            return sb.ToString();
        }
        catch (System.Text.DecoderFallbackException) { return raw; }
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
