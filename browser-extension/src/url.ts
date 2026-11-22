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
    const prev = i > 0 ? asciiLower(decode(raw[i - 1].split(';')[0])) : '';
    if (s !== '' && s !== ID_TOKEN && s !== EMAIL_TOKEN) {
      if (NAME_COLLECTIONS.has(prev)) s = NAME_TOKEN;
      else if (QUERY_COLLECTIONS.has(prev)) s = QUERY_TOKEN;
      else if (isPluralCollection(prev) && /^[A-Za-z][A-Za-z._-]*$/.test(s) && !ROUTE_WORDS.has(asciiLower(s))) s = ID_TOKEN;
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

/** A label is cut to this many UTF-16 code units (not inside a surrogate pair) before URLs in it are looked for. */
export const MAX_LABEL_SCAN = 512;

/** Top-level domains a scheme-less host may end in (lower case). Not those that are also file extensions (md, py,
 * sh, rs, pl, ps, zip, mov, …). Same list as UrlReducer.cs. */
export const TLDS = new Set([
  'com', 'net', 'org', 'edu', 'gov', 'mil', 'int', 'info', 'biz', 'name', 'pro', 'mobi', 'app', 'dev', 'io', 'ai',
  'co', 'me', 'tv', 'cc', 'fm', 'to', 'ly', 'ms', 'so', 'gg', 'gle', 'page', 'link', 'site', 'online', 'tech',
  'cloud', 'store', 'shop', 'blog', 'xyz', 'top', 'club', 'live', 'news', 'media', 'studio', 'design', 'art',
  'tokyo', 'osaka', 'nagoya', 'yokohama', 'kyoto', 'jp', 'us', 'uk', 'de', 'fr', 'it', 'es', 'nl', 'ru', 'cn',
  'kr', 'tw', 'hk', 'sg', 'au', 'ca', 'in', 'br', 'mx', 'ch', 'se', 'no', 'fi', 'dk', 'be', 'at', 'nz', 'ie', 'il',
  'za', 'ar', 'cl', 'id', 'my', 'th', 'vn', 'ph', 'tr', 'gr', 'cz', 'hu', 'ro', 'pt', 'ua', 'eu', 'asia', 'global',
  'world', 'today', 'work', 'works', 'network', 'systems', 'solutions', 'services', 'company', 'group', 'email',
  'support', 'help', 'zone', 'space', 'website', 'digital', 'agency', 'jobs', 'careers', 'events', 'team', 'chat',
  'example', 'test', 'invalid', 'localhost', 'local', 'internal', 'intranet', 'corp', 'lan', 'home', 'arpa',
]);

/** URLs inside a label (an element's name, a page title, link text), conservatively and in layers — exactly as the
 * recorder's UrlReducer.ReduceUrlsIn (see its documentation; both run test/vectors/labels.json and label-fuzz.json):
 * the label is cut to MAX_LABEL_SCAN and scanned once, forward by whole code points, without a URL parser;
 * a `?`/`#`/`&`/`;` (or `%3F`/`%23`/`%26`) in URL-like text (`/`, `.` or `:` in its run, or in an earlier run since the last delimiter) that starts
 * parameters (or, for `?`/`#`, a 16+ character token) is dropped up to the next delimiter, whatever the host;
 * explicit `scheme://` URLs, `//host`, localhost, IP addresses and ASCII hosts with a common TLD get their path
 * templated (`reducePath`), their query dropped and their fragment unless a hash route; credentials are dropped;
 * `javascript:` keeps nothing, `data:` its media type. Never throws: anything unexpected gives `[url]`. */
export function reduceUrlsIn(label: string): string {
  try {
    return scanLabel(label);
  } catch {
    return '[url]';
  }
}

function scanLabel(label: string): string {
  const s = label.length <= MAX_LABEL_SCAN ? label : label.slice(0, isHigh(label.charCodeAt(MAX_LABEL_SCAN - 1)) ? MAX_LABEL_SCAN - 1 : MAX_LABEL_SCAN);
  const f = fold(s);
  if (!/[:/\\?#&;%]/.test(f)) return s;
  const n = s.length;
  let o = '';
  let i = 0;
  let credStart = 0;
  // runUrlish: the current run of non-space text has '/', '.', ':' or '\\' (or a URL) so far; segUrlish: an earlier
  // run did, since the last delimiter (" - ", " | ", …): text after a URL with spaces in its path
  let runUrlish = false;
  let segUrlish = false;
  while (i < n) {
    if (isSpace(s.charCodeAt(i))) {
      if (delimiterAt(s, i)) segUrlish = false;
      else segUrlish ||= runUrlish;
      runUrlish = false;
      o += s[i];
      i++;
      credStart = o.length;
      continue;
    }
    const r = opaque(s, f, i) ?? schemeUrl(s, f, i) ?? slashSlashUrl(s, f, i) ?? bareUrl(s, f, i);
    if (r !== null) {
      if (r.cred) o = o.slice(0, credStart); // "admin:pw@host/…": the user part goes
      o += r.text;
      i = Math.max(r.end, i + 1);
      runUrlish = true;
      continue;
    }
    const ml = queryMarker(f, i);
    if (ml > 0 && (runUrlish || segUrlish) && queryQualifies(f, i, ml)) {
      i = queryEnd(s, i);
      continue;
    }
    const c = f[i];
    if (isHigh(s.charCodeAt(i)) && i + 1 < n && isLow(s.charCodeAt(i + 1))) {
      o += s.slice(i, i + 2);
      i += 2;
    } else {
      o += s[i];
      i++;
    }
    if (c === '(' || c === '[' || c === '<' || c === '=' || c === '"' || c === "'") credStart = o.length;
    if (c === '/' || c === '.' || c === ':' || c === '\\') runUrlish = true;
  }
  return o;
}

type Hit = { text: string; end: number; cred?: boolean };

function isHigh(c: number): boolean {
  return c >= 0xd800 && c <= 0xdbff;
}

function isLow(c: number): boolean {
  return c >= 0xdc00 && c <= 0xdfff;
}

/** Full-width ASCII forms (U+FF01–U+FF5E) as ASCII, one code unit each (indexes stay the same). */
export function fold(s: string): string {
  let out = '';
  for (let k = 0; k < s.length; k++) {
    const c = s.charCodeAt(k);
    out += c >= 0xff01 && c <= 0xff5e ? String.fromCharCode(c - 0xfee0) : s[k];
  }
  return out;
}

function asciiAlnum(c: string | undefined): boolean {
  return c !== undefined && ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'));
}

function startsWithAscii(f: string, i: number, word: string): boolean {
  if (i + word.length > f.length) return false;
  return asciiLower(f.slice(i, i + word.length)) === word;
}

/** `javascript:` (nothing kept up to a delimiter) and `data:` (the media type kept). */
function opaque(s: string, f: string, i: number): Hit | null {
  if (i > 0 && (asciiAlnum(f[i - 1]) || '+.-'.includes(f[i - 1]))) return null;
  if (startsWithAscii(f, i, 'javascript:')) return { text: s.slice(i, i + 11), end: queryEnd(s, i + 11, false) };
  if (!startsWithAscii(f, i, 'data:')) return null;
  let p = i + 5;
  while (p < f.length && (asciiAlnum(f[p]) || '.+/-'.includes(f[p]))) p++;
  let end = p;
  if (p < f.length && (f[p] === ';' || f[p] === ',')) while (end < f.length && !isSpace(s.charCodeAt(end))) end++;
  return { text: s.slice(i, p), end };
}

function isLetter(c: string | undefined): boolean {
  return c !== undefined && ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'));
}

/** A `scheme://` URL (http(s) also with one slash or backslashes). */
function schemeUrl(s: string, f: string, i: number): Hit | null {
  const n = f.length;
  if (!isLetter(f[i])) return null;
  if (i > 0 && (asciiAlnum(f[i - 1]) || '+.-'.includes(f[i - 1]))) return null;
  let j = i + 1;
  while (j < n && (asciiAlnum(f[j]) || '+.-'.includes(f[j]))) j++;
  if (j - i < 2 || j >= n || f[j] !== ':') return null; // one letter: a drive (C:\)
  const scheme = asciiLower(f.slice(i, j));
  let k = j + 1;
  let seps = 0;
  while (k < n && seps < 2 && (f[k] === '/' || f[k] === '\\')) {
    k++;
    seps++;
  }
  const web = scheme === 'http' || scheme === 'https';
  if (!((seps === 2 && (f[j + 1] === '/' || web)) || (web && seps === 1))) return null;
  // credentials: the last '@' before the path (a password may contain spaces when it follows "user:")
  let hostStart = k;
  let limit = k;
  while (limit < n && limit - k < 128 && !'/\\?'.includes(f[limit]) && !delimiterAt(s, limit) && !'\r\n\t"<>'.includes(s[limit])) limit++;
  const at = limit > k ? f.lastIndexOf('@', limit - 1) : -1;
  if (at >= k && userInfo(s, f, k, at)) hostStart = at + 1;
  let hostEnd = hostStart;
  while (hostEnd < n && !isSpace(s.charCodeAt(hostEnd)) && !'/\\?#'.includes(f[hostEnd]) && !isStop(s.charCodeAt(hostEnd), f[hostEnd])) hostEnd++;
  const host = f.slice(hostStart, hostEnd);
  if (/[^\x00-\x7f]/.test(host) || (host === '' && scheme !== 'file')) {
    // not templated (a non-ASCII host): only the credentials go; the query rule still applies to the rest
    return { text: s.slice(i, k) + s.slice(hostStart, hostEnd), end: hostEnd };
  }
  return finish(s, f, i, `${scheme}://`, host, hostEnd, scheme);
}

/** Text between "scheme://" and '@' that is a user part: no whitespace, or "user:pass" with spaces in the password and
 * no dot before the '@'. */
function userInfo(s: string, f: string, from: number, at: number): boolean {
  let space = false;
  let dot = false;
  let colon = false;
  for (let p = from; p < at; p++) {
    if (isSpace(s.charCodeAt(p))) {
      if (!colon) return false;
      space = true;
    } else if (f[p] === '.') dot = true;
    else if (f[p] === ':' && !space) colon = true;
  }
  return !space || !dot;
}

/** A protocol-relative `//host/…`. */
function slashSlashUrl(s: string, f: string, i: number): Hit | null {
  if (i + 2 >= f.length || f[i] !== '/' || f[i + 1] !== '/') return null;
  if (i > 0 && (asciiAlnum(f[i - 1]) || ':/\\._-'.includes(f[i - 1]))) return null;
  const hostEnd = hostAt(f, i + 2);
  if (hostEnd < 0) return null;
  return finish(s, f, i, '//', f.slice(i + 2, hostEnd), hostEnd, '');
}

const IPV4 = /^[0-9]{1,3}(?:\.[0-9]{1,3}){3}$/;

/** A scheme-less `host/…` (`cred`: right after '@', the user part before it goes). */
function bareUrl(s: string, f: string, i: number): Hit | null {
  if (i > 0 && (asciiAlnum(f[i - 1]) || '_.-/\\'.includes(f[i - 1]))) return null;
  const hostEnd = hostAt(f, i);
  if (hostEnd < 0 || hostEnd >= f.length || (f[hostEnd] !== '/' && f[hostEnd] !== '\\')) return null;
  const host = f.slice(i, hostEnd);
  // "10.0.0.0/24": an address block
  if (IPV4.test(host)) {
    let p = hostEnd + 1;
    let d = 0;
    while (p < f.length && f[p] >= '0' && f[p] <= '9') {
      p++;
      d++;
    }
    if ((d === 1 || d === 2) && (p === f.length || isSpace(s.charCodeAt(p)))) return null;
  }
  const hit = finish(s, f, i, '', host, hostEnd, '');
  hit.cred = i > 0 && f[i - 1] === '@';
  return hit;
}

function isHex(c: string): boolean {
  return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}

/** The end of a host at `i` (with an optional port; a trailing dot allowed), or -1: localhost, an IPv4 address, a
 * bracketed IPv6 address, or an ASCII name with a top-level domain in TLDS. */
function hostAt(f: string, i: number): number {
  const n = f.length;
  let p = i;
  if (p < n && f[p] === '[') {
    let q = p + 1;
    while (q < n && (isHex(f[q]) || f[q] === ':' || f[q] === '.')) q++;
    if (q >= n || f[q] !== ']' || q === p + 1) return -1;
    p = q + 1;
  } else {
    let labels = 0;
    let lastStart = p;
    for (;;) {
      let q = p;
      while (q < n && (asciiAlnum(f[q]) || f[q] === '_' || f[q] === '-')) q++;
      if (q === p) break;
      labels++;
      lastStart = p;
      p = q;
      if (p + 1 < n && f[p] === '.' && (asciiAlnum(f[p + 1]) || f[p + 1] === '_' || f[p + 1] === '-')) {
        p++;
        continue;
      }
      break;
    }
    if (labels === 0) return -1;
    const name = f.slice(i, p);
    const tld = asciiLower(f.slice(lastStart, p));
    const ok = asciiLower(name) === 'localhost' || IPV4.test(name) || (labels >= 2 && TLDS.has(tld) && /^[a-z]+$/.test(tld));
    if (!ok) return -1;
    if (p < n && f[p] === '.') p++; // "example.com./"
  }
  if (p < n && f[p] === ':') {
    let q = p + 1;
    while (q < n && q - p <= 5 && f[q] >= '0' && f[q] <= '9') q++;
    if (q > p + 1) p = q;
  }
  return p;
}

/** A recognised URL from its host on: path templated, query dropped to a delimiter, fragment dropped unless a hash
 * route; the original text when nothing changes but ASCII letter case. */
function finish(s: string, f: string, start: number, prefix: string, host: string, hostEnd: number, scheme: string): Hit {
  const n = f.length;
  let p = hostEnd;
  let segStart = true;
  let segNonAscii = false;
  while (p < n) {
    const c = f[p];
    if (isSpace(s.charCodeAt(p)) || isStop(s.charCodeAt(p), c) || c === '?' || c === '#') break;
    if (c === '/' || c === '\\') {
      segStart = true;
      segNonAscii = false;
      p++;
      continue;
    }
    if (c.charCodeAt(0) > 0x7f) {
      if (!segStart && !segNonAscii) break; // text glued to the URL
      segNonAscii = true;
    }
    segStart = false;
    p += isHigh(s.charCodeAt(p)) && p + 1 < n && isLow(s.charCodeAt(p + 1)) ? 2 : 1;
  }
  let pathEnd = p;
  let suffix = '';
  let end: number;
  if (p < n && f[p] === '?') end = queryEnd(s, p);
  else if (p < n && f[p] === '#') {
    let q = p;
    while (q < n && !isSpace(s.charCodeAt(q)) && !isStop(s.charCodeAt(q), f[q])) q++;
    const fragment = f.slice(p, q);
    if (/^#(!?)(\/.*)$/s.test(fragment)) {
      // a hash route: kept reduced (cut at its own query, which goes to the next delimiter)
      suffix = hashRoute(fragment);
      end = /[?&;]|%3f|%26|%3d/i.test(fragment) ? queryEnd(s, p) : q;
    } else end = fragment.includes('=') ? queryEnd(s, p) : q; // parameters, or an anchor (dropped)
  } else {
    // trailing sentence punctuation is not part of the URL
    while (pathEnd > hostEnd && '.,;:!)]}'.includes(f[pathEnd - 1])) pathEnd--;
    end = pathEnd;
  }
  const path = f.slice(hostEnd, pathEnd).replace(/\\/g, '/');
  const reducedPath = scheme === 'file' && /^\/[A-Za-z]:(\/|$)/.test(path) ? path.slice(0, 3) + reducePath(path.slice(3)) : reducePath(path);
  const reduced = prefix + asciiLower(host) + reducedPath + suffix;
  return { text: asciiLower(reduced) === asciiLower(f.slice(start, end)) ? s.slice(start, end) : reduced, end };
}

/** A query marker at `i`: its length (1, or 3 for %3F / %23 / %26), else 0. */
function queryMarker(f: string, i: number): number {
  if ('?#&;'.includes(f[i])) return 1;
  if (f[i] === '%' && i + 2 < f.length && ((f[i + 1] === '3' && (f[i + 2] === 'F' || f[i + 2] === 'f')) || (f[i + 1] === '2' && (f[i + 2] === '3' || f[i + 2] === '6')))) return 3;
  return 0;
}

/** The query rule (the caller checked the marker is in or after URL-ish text): the marker starts parameters, or
 * (`?`, `#`) a long token. */
function queryQualifies(f: string, i: number, ml: number): boolean {
  const t = i + ml;
  let e = t;
  let eq = false;
  let token = true;
  while (e < f.length && !isSpace(f.charCodeAt(e))) {
    const c = f[e];
    if (c === '=' || (c === '%' && e + 2 < f.length && f[e + 1] === '3' && (f[e + 2] === 'D' || f[e + 2] === 'd'))) eq = true;
    if (!(asciiAlnum(c) || '._~%+/-'.includes(c))) token = false;
    e++;
  }
  const question = f[i] === '?' || f[i] === '#' || (ml === 3 && f[i + 1] === '3') || (ml === 3 && f[i + 2] === '3');
  return eq || (question && token && e - t >= 16);
}

/** Where a query starting at `p` ends: at a delimiter, a line break, a quote, an angle bracket, a closing CJK
 * bracket, or the end. */
function queryEnd(s: string, p: number, quotes = true): number {
  while (p < s.length && !delimiterAt(s, p)) {
    const c = s.charCodeAt(p);
    if (c === 0x0d || c === 0x0a || c === 0x85 || c === 0x2028 || c === 0x2029) break;
    if (quotes && (c === 0x22 || c === 0x27 || c === 0x3c || c === 0x3e || c === 0x300d || c === 0x300f || c === 0x3011 || c === 0x3009 || c === 0x300b || c === 0xff09)) break;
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
export function isSpace(c: number): boolean {
  return (c >= 0x09 && c <= 0x0d) || c === 0x20 || c === 0x85 || c === 0xa0 || c === 0x1680 || (c >= 0x2000 && c <= 0x200a)
    || c === 0x2028 || c === 0x2029 || c === 0x202f || c === 0x205f || c === 0x3000 || c === 0xfeff;
}

/** Characters that end a URL's host or path: quotes, angle brackets, backtick, CJK punctuation, a full-width closing
 * parenthesis (also where a dropped query ends). */
function isStop(original: number, folded: string): boolean {
  return folded === '"' || folded === "'" || folded === '<' || folded === '>' || folded === '`' || (original >= 0x3000 && original <= 0x303f) || original === 0xff09;
}

/** Lower-cases ASCII letters only (the same in UrlReducer.cs; no Unicode case folding). */
export function asciiLower(s: string): string {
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
