using System.Text.RegularExpressions;

namespace Truestep.Record.Browser;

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

    /// <summary>How many more passes <see cref="ReduceUrlsIn"/> makes until the label no longer changes; a label that
    /// still changes then gives <c>[url]</c>.</summary>
    public const int MaxPasses = 8;

    /// <summary>
    /// URLs inside a label (a UI Automation name, a window title, a page title, link text): browsers show history and
    /// suggestions with full query strings (Edge's address-bar dropdown: "http://host/orders?token=…"), so no label is
    /// trusted to be URL-free. Conservative, in layers (browser-extension/src/url.ts does exactly the same; both run
    /// browser-extension/test/vectors/labels.json and the generated label-fuzz.json):
    /// <list type="number">
    /// <item><b>Safety.</b> The label is cut to <see cref="MaxLabelScan"/>; left-to-right passes that always move
    /// forward by whole code points, repeated until the label no longer changes (at most <see cref="MaxPasses"/> more,
    /// else <c>[url]</c>): idempotent; no URL parser, no IDN conversion; anything unexpected gives <c>[url]</c>.</item>
    /// <item><b>Queries, whatever the host.</b> A <c>?</c>, <c>#</c>, <c>&amp;</c> or <c>;</c> (also <c>%3F</c>,
    /// <c>%23</c>, <c>%26</c>, and the small forms ﹖ ﹟ ﹠ ﹔) in URL-like text — its run of non-space text so far, or an
    /// earlier run since the last delimiter, has <c>/</c>, <c>.</c>, a scheme's or a port's <c>:</c> (not "Re:",
    /// "fix:", "10:30"); a single ASCII word before <c>?</c> ("intranet?sid="); or a query was already dropped in the
    /// label — followed by a parameter with an ASCII key (<c>k=v</c>, <c>k=</c>; not "#案件=A社") or, for <c>?</c> /
    /// <c>#</c>, by a token of 16+ URL characters: dropped up to the next delimiter (" - ", " | ", " – ", " — ", a line
    /// break, the end; a quote, an angle bracket or a closing bracket too, unless more parameters follow it) — query
    /// values may contain spaces and quotes.</item>
    /// <item><b>URLs whose path is templated</b> like a page URL's (<see cref="ReducePath"/>): an explicit
    /// <c>scheme://</c> (any letter case, full-width forms too; <c>http:/</c> and backslashes for http(s)),
    /// <c>//host</c>, and scheme-less <c>localhost</c>, IP addresses and ASCII host names with a common top-level
    /// domain (<see cref="Tlds"/>) followed by a path. Host names keep their text (ASCII lower-cased); non-ASCII hosts
    /// are not templated. A recognised URL's query is dropped to the next delimiter, its fragment unless it is a hash
    /// route (<c>#/…</c>, reduced). A path ends at whitespace, quotes, CJK punctuation and at non-ASCII text glued to an
    /// ASCII segment ("…/48213を開く").</item>
    /// <item><b>Credentials</b> (<c>user:pass@</c> before a host in a URL or with a password-looking password,
    /// <see cref="Credentials"/>; <c>admin@host/…</c> before a recognised host) are dropped — never across a path
    /// separator ("node_modules/@types/node").</item>
    /// <item>Scheme-less single-label hosts with a port or a query (<c>server01:8080/…</c>, <c>intranet/x?…</c>): path
    /// segments that are long tokens (16+ letters and digits, 20+ mixed-case letters) become <c>:id</c>.</item>
    /// <item><c>javascript:</c> keeps nothing up to the next delimiter, <c>data:</c> only its media type.</item>
    /// </list>
    /// Not covered: text after a delimiter that has no query marker ("… - token=x"), words after a space in a path, the
    /// paths of non-ASCII hosts (only their queries go).
    /// </summary>
    public static string ReduceUrlsIn(string label)
    {
        try
        {
            // repeated until nothing changes (a removed part can make the rest read differently): idempotent
            var current = ScanLabel(label);
            for (int pass = 0; pass < MaxPasses; pass++)
            {
                var next = ScanLabel(current);
                if (next == current) return current;
                current = next;
            }
            return "[url]";
        }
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
        int n = s.Length, i = 0, runStart = 0;
        // the output length before input index k was handled: what was written from k on can be taken back
        var outAt = new int[n + 1];
        // credStartIn: where a user name may start; colonSeen: a ':' since then (the password part, where characters
        // that end a user name no longer do); prevCredStartIn: the previous run's start of "user:pass…" (a space in
        // the password)
        int credStartIn = 0, prevCredStartIn = -1;
        bool colonSeen = false;
        // runUrlish: the current run of non-space text has '/', '.', a host:port or scheme ':' or '\' (or a URL) so
        // far; segUrlish: an earlier run did, since the last delimiter (" - ", " | ", …): text after a URL with spaces
        // in its path; dropped: a query was dropped somewhere in the label — later parameters go too, delimiter or not
        bool runUrlish = false, segUrlish = false, dropped = false;
        while (i < n)
        {
            outAt[i] = o.Length;
            if (IsSpace(s[i]))
            {
                if (DelimiterAt(s, i)) segUrlish = false;
                else segUrlish |= runUrlish;
                runUrlish = false;
                prevCredStartIn = colonSeen && credStartIn < i && !DelimiterAt(s, i) ? credStartIn : -1;
                o.Append(s[i]);
                i++;
                credStartIn = runStart = i;
                colonSeen = false;
                continue;
            }
            string? r;
            int end;
            bool cred = false;
            if ((r = Opaque(s, f, i, out end)) != null || (r = SchemeUrl(s, f, i, out end)) != null
                || (r = SlashSlashUrl(s, f, i, out end)) != null || (r = BareUrl(s, f, i, out end, out cred)) != null
                || (r = HostPathUrl(s, f, i, out end)) != null)
            {
                // "sato@example.com/x": the user part before a recognised host goes (not "@types/node": no '/' in it)
                if (cred && credStartIn < i - 1) o.Length = outAt[credStartIn];
                o.Append(r);
                end = Math.Max(end, i + 1);
                if (s.AsSpan(i, end - i).IndexOfAny("?#&") >= 0) dropped = true;
                i = end;
                credStartIn = i;
                colonSeen = false;
                runUrlish = true;
                continue;
            }
            int ml = QueryMarker(f, i);
            if (ml > 0 && (runUrlish || segUrlish || dropped || f[i] == '?' && AsciiWord(f, runStart, i)) && QueryQualifies(f, i, ml))
            {
                i = QueryEnd(s, i);
                dropped = true;
                credStartIn = i;
                colonSeen = false;
                continue;
            }
            char c = f[i];
            // "user:password@" before anything host-like, recognised or not ("admin:hunter2@intranet/app")
            if (c == '@' && Credentials(s, f, credStartIn, prevCredStartIn, i, runUrlish, out int from, out int last))
            {
                o.Length = outAt[from];
                i = last + 1;
                credStartIn = i;
                colonSeen = false;
                prevCredStartIn = -1;
                runUrlish = true;
                continue;
            }
            char orig = s[i];
            o.Append(s[i]);
            if (char.IsHighSurrogate(s[i]) && i + 1 < n && char.IsLowSurrogate(s[i + 1])) { o.Append(s[i + 1]); i += 2; }
            else i++;
            if (EndsUserName(orig, c, colonSeen)) { credStartIn = i; colonSeen = false; }
            else if (c == ':') colonSeen = true;
            if (c is '/' or '.' or '\\' || c == ':' && ColonIsUrlish(f, i - 1)) runUrlish = true;
        }
        return o.ToString();
    }

    /// <summary>A character after which a user name may start: a path separator, a quote, a bracket, '=', ',', ';',
    /// '|', CJK punctuation; before the user part's ':' also any character a user name cannot have ("接続先", "→").</summary>
    private static bool EndsUserName(char original, char folded, bool colonSeen)
    {
        if (folded is '/' or '\\' or '(' or '[' or '{' or '<' or '"' or '\'' or '`' or '=' or ',' or ';' or '|' or ')' or ']' or '}' or '>') return true;
        if (original is >= '\u3000' and <= '\u303F' || original is >= '\u2190' and <= '\u21FF') return true;
        return !colonSeen && !(AsciiAlnum(folded) || folded is '.' or '_' or '%' or '+' or '~' or '-' or ':' or '@');
    }

    /// <summary>A ':' that belongs to a URL: a scheme's ("x:/") or a port's after a host name or address
    /// ("server01:8080", "10.0.0.1:80") — not "Re:", "fix:", "Meeting:" or a time ("10:30").</summary>
    private static bool ColonIsUrlish(string f, int i)
    {
        if (i + 1 < f.Length && f[i + 1] is '/' or '\\') return i > 0 && f[i - 1] is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
        // a scheme written without slashes ("about:blank?…", "mailto:…?subject=", "msteams:…")
        int w = i;
        while (w > 0 && (AsciiAlnum(f[w - 1]) || f[w - 1] is '+' or '.' or '-')) w--;
        var word = AsciiLower(f[w..i]);
        if (OpaqueSchemes.Contains(word) || word.StartsWith("ms-", StringComparison.Ordinal)) return true;
        int d = i + 1;
        while (d < f.Length && d - i <= 5 && f[d] is >= '0' and <= '9') d++;
        if (d == i + 1 || d < f.Length && AsciiAlnum(f[d])) return false;
        bool letterOrDot = false;
        for (int b = i - 1; b >= 0 && (AsciiAlnum(f[b]) || f[b] is '.' or '-' or '_'); b--) letterOrDot |= !(f[b] is >= '0' and <= '9');
        return letterOrDot;
    }

    /// <summary>Schemes written without "//": their ':' makes the text URL-like.</summary>
    private static readonly HashSet<string> OpaqueSchemes =
        ["about", "mailto", "tel", "sms", "sip", "msteams", "slack", "zoommtg", "skype", "blob", "view-source", "javascript", "data", "intent", "market", "webcal"];

    /// <summary>The run so far is one ASCII word ("intranet" in "intranet?sid=…").</summary>
    private static bool AsciiWord(string f, int from, int to)
    {
        if (to <= from || !(f[from] is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) return false;
        for (int p = from; p < to; p++) if (!(AsciiAlnum(f[p]) || f[p] is '_' or '-')) return false;
        return true;
    }

    /// <summary>Not user names before "name:…@": schemes whose part after ':' is an address ("mailto:taro@…").</summary>
    private static readonly HashSet<string> AddressSchemes = ["mailto", "sip", "sips", "tel", "sms", "xmpp", "im", "callto"];

    /// <summary>
    /// "user:password@" whose '@' is at <paramref name="at"/>: <paramref name="from"/> where it starts (the user part
    /// may start at <paramref name="credStartIn"/> or right after one of the next two ':' — "接続先:taro:…", or in the
    /// previous run when the password has a space), <paramref name="last"/> its last '@' (a password may contain '@').
    /// The user part is a name (a letter, then letters, digits, '.', '_', '-'), not an address scheme; the password at
    /// most 128 characters. Taken when what follows looks like a host in a URL — a '/' or a port after it, a
    /// recognised host (<see cref="HostAt"/>) — or the password looks like one (4+ characters with a digit or a symbol,
    /// not a time or a version: "hunter2", "p@ss"). Not "Meeting:10:30@RoomA", "app.py:12@main", "Status:OK@server01".
    /// </summary>
    private static bool Credentials(string s, string f, int credStartIn, int prevCredStartIn, int at, bool urlRun, out int from, out int last)
    {
        from = last = -1;
        int tries = 0;
        for (int st = credStartIn; st < at && tries < 3; tries++)
        {
            if (CredentialsFrom(s, f, st, at, spaced: false, urlRun, out last)) { from = st; return true; }
            int next = f.IndexOf(':', st, at - st);
            if (next < 0) break;
            st = next + 1;
        }
        if (prevCredStartIn >= 0 && prevCredStartIn < at && CredentialsFrom(s, f, prevCredStartIn, at, spaced: true, urlRun, out last)) { from = prevCredStartIn; return true; }
        return false;
    }

    private static bool CredentialsFrom(string s, string f, int st, int at, bool spaced, bool urlRun, out int last)
    {
        last = -1;
        if (!(f[st] is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) return false;
        int colon = st;
        while (colon < at && (AsciiAlnum(f[colon]) || f[colon] is '.' or '_' or '-')) colon++;
        if (colon >= at || f[colon] != ':' || AddressSchemes.Contains(AsciiLower(f[st..colon]))) return false;
        int pwStart = colon + 1;
        if (at - pwStart is < 1 or > 128) return false;
        int spaces = 0;
        for (int p = pwStart; p < at; p++)
        {
            if (f[p] is '/' or '\\') return false;
            if (IsSpace(s[p])) { if (!spaced || p > pwStart && IsSpace(s[p - 1])) return false; spaces++; }
        }
        if (spaced != (spaces == 1)) return false;
        // the last '@' before whitespace or a path that a host-like character follows
        for (int p = at; p < f.Length && p - st <= 200 && !IsSpace(s[p]) && f[p] is not ('/' or '\\'); p++)
            if (f[p] == '@' && p + 1 < f.Length && HostChar(s[p + 1], f[p + 1])) last = p;
        int hostStart;
        if (last >= 0) hostStart = last + 1;
        else if (!spaced && at + 2 < f.Length && IsSpace(s[at + 1]) && HostChar(s[at + 2], f[at + 2]) && PasswordLike(f[pwStart..at])) { last = at; return true; } // "taro:hunter2@ intranet/app"
        // nothing host-like after it, in text that is already a URL ("…/intranet/a:b@&t=1"): the user part goes anyway
        else if (!spaced && urlRun && (at + 1 >= f.Length || !HostChar(s[at + 1], f[at + 1]))) { last = at; return true; }
        else return false;
        int hostEnd = hostStart;
        while (hostEnd < f.Length && (HostChar(s[hostEnd], f[hostEnd]) || f[hostEnd] is '.' or '-' or '_' or ':' && hostEnd > hostStart && f[hostEnd - 1] != ':')) hostEnd++;
        // a port belongs to the host; the URL context is a path after it, or a port
        bool port = false;
        int colonIn = f.IndexOf(':', hostStart, hostEnd - hostStart);
        if (colonIn >= 0)
        {
            port = colonIn + 1 < hostEnd && f[colonIn + 1] is >= '0' and <= '9';
            hostEnd = colonIn;
        }
        bool path = hostEnd < f.Length && f[hostEnd] is '/' or '\\';
        if (spaced) return path || port;
        return path || port || HostAt(f, hostStart) >= 0 || PasswordLike(f[pwStart..at]);
    }

    /// <summary>A character a host can start with or contain: an ASCII letter or digit, '[' (IPv6), or a non-ASCII
    /// letter ("社内サーバ") — not CJK punctuation or full-width symbols.</summary>
    private static bool HostChar(char original, char folded) =>
        AsciiAlnum(folded) || folded == '[' || original > 0x7F && folded > 0x7F && !IsSpace(original) && char.IsLetterOrDigit(original);

    /// <summary>A password-looking text: 4+ characters with a digit or a symbol other than ':' and '.', not only
    /// digits, ':' and '.' (a time, a version).</summary>
    private static bool PasswordLike(string pw)
    {
        if (pw.Length < 4) return false;
        bool digit = false, symbol = false, other = false;
        foreach (var ch in pw)
        {
            if (ch is >= '0' and <= '9') digit = true;
            else if (!(AsciiAlnum(ch) || ch is ':' or '.' || IsSpace(ch))) symbol = true;
            if (!(ch is >= '0' and <= '9' or ':' or '.')) other = true;
        }
        return (digit || symbol) && other;
    }

    /// <summary>A scheme-less single-label host with a port and a path ("server01:8080/…"), or with a path and a query
    /// ("intranet/x?…"): not a recognised URL, but its path segments that are long tokens (16+ letters and digits, or
    /// 20+ mixed-case letters) become <c>:id</c>. Relative paths ("refs/heads/…", "src/LongName/x.cs") are left alone.</summary>
    private static string? HostPathUrl(string s, string f, int i, out int end)
    {
        end = i;
        if (!(f[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z')) return null;
        if (i > 0 && (AsciiAlnum(f[i - 1]) || f[i - 1] is '_' or '.' or '-' or '/' or '\\')) return null;
        int p = i + 1;
        while (p < f.Length && p - i < 63 && (AsciiAlnum(f[p]) || f[p] is '_' or '-')) p++;
        bool port = false;
        if (p < f.Length && f[p] == ':')
        {
            int q = p + 1;
            while (q < f.Length && q - p <= 5 && f[q] is >= '0' and <= '9') q++;
            if (q > p + 1) { p = q; port = true; }
        }
        if (p >= f.Length || f[p] is not ('/' or '\\')) return null;
        int pathEnd = PathEnd(s, f, p);
        bool query = pathEnd < f.Length && f[pathEnd] is '?' or '#';
        if (!port && !query) return null;
        while (pathEnd > p && f[pathEnd - 1] is '.' or ',' or ';' or ':' or '!' or ')' or ']' or '}') pathEnd--;
        var segments = f[p..pathEnd].Split('/', '\\');
        bool changed = false;
        for (int k = 0; k < segments.Length; k++)
            if (LongToken(segments[k])) { segments[k] = IdToken; changed = true; }
        end = pathEnd;
        if (!changed) return null;
        return s[i..p] + string.Join('/', segments);
    }

    /// <summary>A path segment that is a key, not a word: 16+ letters, digits, '_' or '-' with a digit and a letter, or
    /// 20+ letters in both cases.</summary>
    private static bool LongToken(string seg) =>
        seg.Length >= 16 && Token().IsMatch(seg) && seg.Any(char.IsAsciiDigit) && seg.Any(char.IsAsciiLetter)
        || MixedLetters(seg);

    /// <summary>20+ ASCII letters with upper and lower case ("AbCdEfGhIjKlMnOpQrStUv"): a generated key.</summary>
    internal static bool MixedLetters(string seg) =>
        seg.Length >= 20 && seg.All(char.IsAsciiLetter) && seg.Any(char.IsAsciiLetterUpper) && seg.Any(char.IsAsciiLetterLower);

    /// <summary>Full-width ASCII forms (U+FF01–U+FF5E) and the small ﹖ ﹟ ﹠ ﹔ ﹦ as ASCII, one code unit each (indexes
    /// stay the same).</summary>
    internal static string Fold(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (int k = 0; k < src.Length; k++)
            span[k] = src[k] switch
            {
                >= '\uFF01' and <= '\uFF5E' => (char)(src[k] - 0xFEE0),
                '\uFE56' => '?', '\uFE5F' => '#', '\uFE60' => '&', '\uFE54' => ';', '\uFE66' => '=', // small forms
                _ => src[k],
            };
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
        int n = f.Length, p = PathEnd(s, f, hostEnd);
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

    /// <summary>Where a URL's path starting at <paramref name="p"/> ends: at whitespace, a stop character, '?', '#', or
    /// non-ASCII text glued to an ASCII segment.</summary>
    private static int PathEnd(string s, string f, int p)
    {
        int n = f.Length;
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
        return p;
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
        // eq: a parameter whose key is ASCII ("?token=", "#access_token=", "&k=") — not "#案件=A社" or "?場所=本社"
        bool eq = false, token = true, keyAscii = true;
        while (e < f.Length && !IsSpace(f[e]))
        {
            char c = f[e];
            if (c == '=' || c == '%' && e + 2 < f.Length && f[e + 1] == '3' && f[e + 2] is 'D' or 'd') eq |= keyAscii;
            if (c is '?' or '&' or ';' or '#' or '/') keyAscii = true;
            else if (!(AsciiAlnum(c) || c is '.' or '_' or '~' or '%' or '+' or '-' or '[' or ']' or '=')) keyAscii = false;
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
        while (p < s.Length && !DelimiterAt(s, p) && s[p] is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029'))
        {
            // a quote or bracket ends the query unless more parameters follow it ("?name=O'Brien&token=…")
            if (quotes && s[p] is '"' or '\'' or '<' or '>' or '\u300D' or '\u300F' or '\u3011' or '\u3009' or '\u300B' or '\uFF09' && !MoreParameters(s, p + 1)) break;
            p++;
        }
        return p;
    }

    /// <summary>'&amp;' or '=' before the next delimiter or line break.</summary>
    private static bool MoreParameters(string s, int p)
    {
        for (; p < s.Length && !DelimiterAt(s, p) && s[p] is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029'); p++)
            if (s[p] is '&' or '=' or '\uFF06' or '\uFF1D') return true;
        return false;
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
        if (MixedLetters(decoded)) return IdToken; // "AbCdEfGhIjKlMnOpQrStUv": a generated key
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
