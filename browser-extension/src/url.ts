// URL reduction: origin + path, query and fragment dropped, identifier- and name-like path segments templated; a hash
// route (`#/…`, `#!/…`) is kept as a reduced path of its own, so single-page applications that route in the fragment
// still show which page is open. The recorder does the same again (src/Wintrail.Browser/UrlReducer.cs); both are
// tested against test/vectors/url.json.

export const ID_TOKEN = ':id';
export const EMAIL_TOKEN = ':email';
export const NAME_TOKEN = ':name';
export const QUERY_TOKEN = ':q';

/** A segment after one of these is a person's or account's name (`/users/yamada-taro`). */
const NAME_COLLECTIONS = new Set(['user', 'users', 'customer', 'customers', 'people', 'person', 'member', 'members', 'account', 'accounts', 'profile', 'profiles', 'employee', 'employees', 'contact', 'contacts']);
/** A segment after one of these is a search term (`/search/invoice%20acme`). */
const QUERY_COLLECTIONS = new Set(['search', 'q', 'query', 'find', 'tag', 'tags']);
/** Common route words: kept after a plural collection (`/orders/new`), and never a collection themselves
 * (`/settings/profile`). Everything else after a plural collection is a record key (`/orders/sato` → `/orders/:id`).
 * Same list as UrlReducer.cs. */
export const ROUTE_WORDS = new Set([
  'new', 'edit', 'list', 'view', 'detail', 'details', 'settings', 'search', 'create', 'add', 'delete', 'remove', 'update',
  'show', 'index', 'all', 'summary', 'overview', 'history', 'export', 'import', 'print', 'preview', 'copy', 'approve',
  'approval', 'approvals', 'cancel', 'confirm', 'status', 'pending', 'open', 'closed', 'active', 'archived', 'archive',
  'draft', 'drafts', 'mine', 'recent', 'today', 'home', 'help', 'about', 'login', 'logout', 'dashboard', 'report',
  'reports', 'items', 'lines', 'invoice', 'invoices', 'payment', 'payments', 'config', 'admin', 'api', 'upload',
  'download', 'bulk', 'compare', 'calendar', 'map', 'tree', 'grid', 'table', 'form', 'wizard', 'step', 'done',
  'complete', 'completed', 'inbox', 'sent', 'trash', 'docs', 'news', 'assets', 'static', 'files', 'images', 'tools',
]);

function parse(href: string): URL | null {
  try {
    const u = new URL(href);
    return (u.protocol === 'http:' || u.protocol === 'https:') && u.hostname !== '' ? u : null;
  } catch {
    return null;
  }
}

/** A plural collection noun (`orders`, `tickets`): lower-case letters ending in "s", not a route word. */
function isPluralCollection(s: string): boolean {
  return /^[a-z]{3,}s$/.test(s) && !ROUTE_WORDS.has(s);
}

/** Reduces a path ("/a/b/48213"): every segment through `segment`, with the collection rules. */
export function reducePath(path: string): string {
  const raw = path.split('/');
  const out: string[] = [];
  for (let i = 0; i < raw.length; i++) {
    let s = segment(raw[i]);
    const prev = i > 0 ? decode(raw[i - 1].split(';')[0]).toLowerCase() : '';
    if (s !== '' && s !== ID_TOKEN && s !== EMAIL_TOKEN) {
      if (NAME_COLLECTIONS.has(prev)) s = NAME_TOKEN;
      else if (QUERY_COLLECTIONS.has(prev)) s = QUERY_TOKEN;
      else if (isPluralCollection(prev) && /^[A-Za-z][A-Za-z._-]*$/.test(s) && !ROUTE_WORDS.has(s.toLowerCase())) s = ID_TOKEN;
    }
    out.push(s);
  }
  return out.join('/');
}

/** The reduced URL, or null when `href` is not an absolute http(s) URL. */
export function reduceUrl(href: string): string | null {
  const u = parse(href);
  if (!u) return null;
  const path = reducePath(u.pathname);
  return `${u.protocol}//${u.host}${path === '' ? '/' : path}${hashRoute(u.hash)}`;
}

/** Where a URL starts in text (UrlReducer.cs has the same pattern): a `scheme://`, an opaque scheme, or a scheme-less
 * host (optionally after `user@`) with an optional port, followed by `/ ? #`. */
const URL_START = /(?<![A-Za-z0-9+.\-])(?:(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*):\/\/|(?<opaque>mailto|about|data|javascript):)|(?<![\p{L}\p{N}_@.\/\-])(?<bare>(?:[A-Za-z0-9._%+~!$&*=\-]+(?::[A-Za-z0-9._%+~!$&*=\-]*)?@)?(?<hostport>(?<host>localhost|\[[0-9A-Fa-f:.]+\]|[0-9]{1,3}(?:\.[0-9]{1,3}){3}|(?:[\p{L}\p{N}](?:[\p{L}\p{N}\-]*[\p{L}\p{N}])?\.)+[\p{L}\p{N}\-]{2,63})(?::[0-9]{1,5})?))(?=[\/?#])/gu;
const IPV4 = /^[0-9]{1,3}(?:\.[0-9]{1,3}){3}$/;

/** Top-level domains a scheme-less host may end in (lower case). Not file extensions that are also country codes
 * (md, py, sh, rs, pl, ps, …). Same list as UrlReducer.cs. */
export const TLDS = new Set([
  'com', 'net', 'org', 'edu', 'gov', 'mil', 'int', 'info', 'biz', 'name', 'pro', 'mobi', 'app', 'dev', 'io', 'ai',
  'co', 'me', 'tv', 'cc', 'us', 'uk', 'jp', 'de', 'fr', 'it', 'es', 'nl', 'ru', 'cn', 'kr', 'tw', 'hk', 'sg', 'au',
  'ca', 'in', 'br', 'mx', 'ch', 'se', 'no', 'fi', 'dk', 'be', 'at', 'nz', 'ie', 'il', 'za', 'ar', 'cl', 'id', 'my',
  'th', 'vn', 'ph', 'tr', 'gr', 'cz', 'hu', 'ro', 'pt', 'ua', 'eu', 'asia', 'online', 'site', 'tech', 'cloud',
  'store', 'shop', 'blog', 'xyz', 'top', 'club', 'live', 'news', 'example', 'test', 'invalid', 'local', 'internal',
  'intranet', 'corp', 'lan', 'home', 'arpa',
]);

/** Every URL inside a label (an element's name, a page title, link text) reduced by the page-URL rule (`reduceUrl`).
 * Recognised: any `scheme://` (http(s): the page-URL rule; others: scheme, host and the templated path), credentials
 * dropped; scheme-less `host/…`, `host?…`, `host#…` with localhost, an IPv4 address (not a CIDR block), a bracketed
 * IPv6 address or a dotted name with a known (`TLDS`) or internationalised top-level domain, `user@` dropped;
 * `mailto:` / `about:` (query dropped), `data:` (media type only), `javascript:` (nothing). A path ends at whitespace
 * unless the next word continues it (has `/ ? # = &`), at quotes, angle brackets, CJK punctuation, and at non-ASCII
 * letters glued to an ASCII segment. Once a query or fragment starts, everything up to a clear delimiter (" - ",
 * " | ", a line break, a tab, a quote, the end) belongs to it and is dropped. A URL that does not parse becomes
 * `[url]`; one the rule leaves as it is (apart from ASCII case) is not touched. The recorder does the same
 * (UrlReducer.ReduceUrlsIn); both are tested against test/vectors/labels.json. */
export function reduceUrlsIn(label: string): string {
  if (!/[:/?#]/.test(label)) return label;
  let out = '';
  let copied = 0;
  let at = 0;
  while (at < label.length) {
    URL_START.lastIndex = at;
    const m = URL_START.exec(label);
    if (!m) break;
    const r = rewriteUrl(label, m);
    if (r === null) {
      at = m.index + 1;
      continue;
    }
    out += label.slice(copied, m.index) + r.text;
    copied = at = r.end;
  }
  if (copied === 0) return label;
  return out + label.slice(copied);
}

function rewriteUrl(s: string, m: RegExpExecArray): { text: string; end: number } | null {
  const g = m.groups!;
  let end = m.index + m[0].length;
  if (g.opaque !== undefined) return opaque(s, g.opaque, end);
  const bare = g.bare !== undefined;
  let scheme: string;
  let hostPort: string;
  let restStart: number;
  if (bare) {
    if (!hostLooksReal(g.host!)) return null;
    scheme = 'http';
    hostPort = g.hostport!;
    restStart = end;
  } else {
    scheme = asciiLower(g.scheme!);
    let a = end;
    while (a < s.length && !'/?#'.includes(s[a]) && !isSpace(s.charCodeAt(a)) && !isStop(s.charCodeAt(a))) a++;
    const authority = s.slice(end, a);
    if (authority === '' && scheme !== 'file') return null;
    const userEnd = authority.lastIndexOf('@');
    hostPort = userEnd >= 0 ? authority.slice(userEnd + 1) : authority;
    restStart = a;
  }
  const scanned = scanRest(s, restStart);
  end = scanned.end;
  if (bare && !scanned.query && isCidr(g.host!, hostPort, s.slice(restStart, end))) return null;
  let original = s.slice(m.index, end);
  let rest = s.slice(restStart, end);
  if (!scanned.query) {
    // trailing sentence punctuation is not part of a URL that ended in its path
    let t = rest.length;
    while (t > 0 && '.,;:!)]}'.includes(rest[t - 1])) t--;
    end -= rest.length - t;
    original = original.slice(0, original.length - (rest.length - t));
    rest = rest.slice(0, t);
  }
  const encoded = encodeSpaces(rest);
  let reduced: string | null;
  if (scheme === 'http' || scheme === 'https') {
    reduced = reduceUrl(`${scheme}://${hostPort}${encoded}`);
    if (reduced === null) return { text: '[url]', end };
    if (bare) reduced = reduced.slice(scheme.length + 3);
    if ((rest === '' || rest[0] !== '/') && reduced.endsWith('/')) reduced = reduced.slice(0, -1); // none added
  } else {
    const q = encoded.search(/[?#]/);
    reduced = `${scheme}://${asciiLower(hostPort)}${reducePath(q >= 0 ? encoded.slice(0, q) : encoded)}`;
  }
  return { text: asciiLower(reduced) === asciiLower(original) ? original : reduced, end };
}

/** `mailto:` / `about:` / `data:` / `javascript:`. */
function opaque(s: string, kind: string, start: number): { text: string; end: number } {
  let p = start;
  switch (kind) {
    case 'mailto': {
      while (p < s.length && s[p] !== '?' && s[p] !== '#' && !isSpace(s.charCodeAt(p)) && !isStop(s.charCodeAt(p))) p++;
      const end = p < s.length && (s[p] === '?' || s[p] === '#') ? queryEnd(s, p) : p;
      return { text: `mailto:${s.slice(start, p)}`, end };
    }
    case 'about': {
      while (p < s.length && /[A-Za-z0-9-]/.test(s[p])) p++;
      const end = p < s.length && (s[p] === '?' || s[p] === '#') ? queryEnd(s, p) : p;
      return { text: `about:${s.slice(start, p)}`, end };
    }
    case 'data': {
      while (p < s.length && /[A-Za-z0-9.+/-]/.test(s[p])) p++;
      let end = p;
      if (p < s.length && (s[p] === ';' || s[p] === ',')) while (end < s.length && !isSpace(s.charCodeAt(end)) && !isStop(s.charCodeAt(end))) end++;
      return { text: `data:${s.slice(start, p)}`, end };
    }
    default: // javascript
      return { text: 'javascript:', end: queryEnd(s, p) };
  }
}

/** The end of a URL's path, query and fragment starting at `p`; `query`: a query or fragment started (everything up
 * to a delimiter belongs to it). */
function scanRest(s: string, p: number): { end: number; query: boolean } {
  let segStart = true;
  let segNonAscii = false;
  while (p < s.length) {
    const c = s.charCodeAt(p);
    if (c === 0x3f || c === 0x23) return { end: queryEnd(s, p), query: true };
    if (isSpace(c)) {
      if (delimiterAt(s, p)) return { end: p, query: false };
      let q = p;
      while (q < s.length && isSpace(s.charCodeAt(q))) q++;
      let w = q;
      while (w < s.length && !isSpace(s.charCodeAt(w))) w++;
      if (q === s.length || !/[/?#=&]/.test(s.slice(q, w))) return { end: p, query: false };
      p = q; // the next word continues the path ("/a b?token=…")
      continue;
    }
    if (isStop(c)) return { end: p, query: false };
    if (c === 0x2f) {
      segStart = true;
      segNonAscii = false;
      p++;
      continue;
    }
    if (c > 0x7f) {
      if (!segStart && !segNonAscii) return { end: p, query: false }; // text glued to the URL
      segNonAscii = true;
    }
    segStart = false;
    p++;
  }
  return { end: p, query: false };
}

/** Where a query or fragment starting at `p` ends: at a clear delimiter or the end. */
function queryEnd(s: string, p: number): number {
  while (p < s.length && !delimiterAt(s, p)) {
    const c = s.charCodeAt(p);
    if (c === 0x0d || c === 0x0a || c === 0x09 || c === 0x85 || c === 0x2028 || c === 0x2029 || c === 0x22 || c === 0x3c || c === 0x3e) break;
    p++;
  }
  return p;
}

/** " - ", " – ", " — ", " | " (window-title and label separators). */
function delimiterAt(s: string, p: number): boolean {
  if (p + 2 >= s.length || s.charCodeAt(p) !== 0x20 || s.charCodeAt(p + 2) !== 0x20) return false;
  const c = s.charCodeAt(p + 1);
  return c === 0x2d || c === 0x2013 || c === 0x2014 || c === 0x7c;
}

/** The whitespace both reducers know (the same explicit list in UrlReducer.cs). */
function isSpace(c: number): boolean {
  return (c >= 0x09 && c <= 0x0d) || c === 0x20 || c === 0x85 || c === 0xa0 || c === 0x1680 || (c >= 0x2000 && c <= 0x200a)
    || c === 0x2028 || c === 0x2029 || c === 0x202f || c === 0x205f || c === 0x3000 || c === 0xfeff;
}

/** Characters that end a URL in text: quotes, angle brackets, backtick, CJK and full-width punctuation. */
function isStop(c: number): boolean {
  return c === 0x22 || c === 0x27 || c === 0x3c || c === 0x3e || c === 0x60
    || (c >= 0x3000 && c <= 0x303f)
    || (c >= 0xff01 && c <= 0xff0f) || (c >= 0xff1a && c <= 0xff20) || (c >= 0xff3b && c <= 0xff40) || (c >= 0xff5b && c <= 0xff65);
}

function encodeSpaces(s: string): string {
  let out = '';
  for (let i = 0; i < s.length; i++) out += isSpace(s.charCodeAt(i)) ? '%20' : s[i];
  return out;
}

/** A scheme-less host is a URL's host: localhost, an IP address, a known or internationalised top-level domain. */
function hostLooksReal(host: string): boolean {
  if (host === 'localhost' || host.startsWith('[') || IPV4.test(host)) return true;
  const tld = host.slice(host.lastIndexOf('.') + 1);
  return TLDS.has(asciiLower(tld)) || asciiLower(tld).startsWith('xn--') || /[^\x00-\x7f]/.test(tld);
}

/** "192.168.1.0/24": an IPv4 block, not a URL. */
function isCidr(host: string, hostPort: string, rest: string): boolean {
  return host === hostPort && IPV4.test(host) && (rest.length === 2 || rest.length === 3) && rest[0] === '/' && /^[0-9]+$/.test(rest.slice(1));
}

/** Lower-cases ASCII letters only (the same in UrlReducer.cs; no Unicode case folding). */
function asciiLower(s: string): string {
  return s.replace(/[A-Z]/g, (c) => String.fromCharCode(c.charCodeAt(0) + 32));
}

/** "#/orders/48213?tab=2" → "#/orders/:id"; "#!/x" → "#!/x"; anything else (an anchor) → "". The route is cut at the
 * first query-like character (`?`, `&`, `;`, or their escapes `%3F`, `%26`, `%3D`). */
export function hashRoute(hash: string): string {
  const m = /^#(!?)(\/.*)$/s.exec(hash);
  if (!m) return '';
  const cut = m[2].search(/[?&;]|%3f|%26|%3d/i);
  return `#${m[1]}${reducePath(cut >= 0 ? m[2].slice(0, cut) : m[2])}`;
}

/** The lower-case host of an http(s) URL, or null. */
export function hostOf(href: string): string | null {
  return parse(href)?.hostname ?? null;
}

function decode(raw: string): string {
  try {
    return decodeURIComponent(raw);
  } catch {
    return raw;
  }
}

/** One path segment: kept, or replaced by `:id` / `:email` / `:name` / `:q`. Matrix parameters (`;jsessionid=…`) are
 * dropped. */
export function segment(raw: string): string {
  const semi = raw.indexOf(';');
  if (semi >= 0) raw = raw.slice(0, semi);
  if (raw === '' || raw === ID_TOKEN || raw === EMAIL_TOKEN || raw === NAME_TOKEN || raw === QUERY_TOKEN) return raw;
  const decoded = decode(raw);
  if (/[=&?]/.test(decoded)) return QUERY_TOKEN; // a parameter in the path (`pw=hunter2`)
  if (decoded.includes('@')) return EMAIL_TOKEN;
  if (/[0-9]{3,}|^[0-9]+$/.test(decoded)) return ID_TOKEN;
  if (/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(decoded)) return ID_TOKEN;
  if (/^[0-9a-f]{8,}$/i.test(decoded)) return ID_TOKEN;
  if (decoded.length >= 16 && /^[A-Za-z0-9_-]+$/.test(decoded) && /[A-Za-z]/.test(decoded) && /[0-9]/.test(decoded)) return ID_TOKEN;
  // free text: non-ASCII, spaces, other special characters or long slugs are names, titles or search terms, not routes
  if (/[^A-Za-z0-9._~-]/.test(decoded) || decoded.length > 24) return NAME_TOKEN;
  return raw;
}
