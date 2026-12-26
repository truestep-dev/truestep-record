// URL reduction: origin + path, query and fragment dropped, identifier- and name-like path segments templated; a hash
// route (`#/…`, `#!/…`) is kept as a reduced path of its own, so single-page applications that route in the fragment
// still show which page is open. The recorder does the same again (src/Truestep.Record.Browser/UrlReducer.cs); both are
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

/** How many more passes `reduceUrlsIn` makes until the label no longer changes; one that still changes gives `[url]`. */
export const MAX_PASSES = 8;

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
 * the label is cut to MAX_LABEL_SCAN and scanned forward by whole code points, without a URL parser, repeatedly until
 * it no longer changes (idempotent); a `?`/`#`/`&`/`;` (or `%3F`/`%23`/`%26`, small forms) in URL-like text (`/`, `.`,
 * a scheme's or port's `:` in its run or an earlier run since the last delimiter; an ASCII word before `?`; or after a
 * query already dropped) that starts a parameter with an ASCII key (or, for `?`/`#`, a 16+ character token) is
 * dropped up to the next delimiter, whatever the host (a quote or bracket ends it only when no parameter follows);
 * explicit `scheme://` URLs, `//host`, localhost, IP addresses and ASCII hosts with a common TLD get their path
 * templated (`reducePath`), their query dropped and their fragment unless a hash route; `user:pass@` is dropped
 * before anything host-like; long-token segments after a single-label host (`intranet/…`) become `:id`;
 * `javascript:` keeps nothing, `data:` its media type. Never throws: anything unexpected gives `[url]`. */
export function reduceUrlsIn(label: string): string {
  try {
    // repeated until nothing changes (a removed part can make the rest read differently): idempotent
    let current = scanLabel(label);
    for (let pass = 0; pass < MAX_PASSES; pass++) {
      const next = scanLabel(current);
      if (next === current) return current;
      current = next;
    }
    return '[url]';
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
  let runStart = 0;
  // the output length before input index k was handled: what was written from k on can be taken back
  const outAt = new Array<number>(n + 1).fill(0);
  // credStartIn: where a user name may start; colonSeen: a ':' since then (the password part, where characters that
  // end a user name no longer do); prevCredStartIn: the previous run's start of "user:pass…" (a space in the password)
  let credStartIn = 0;
  let prevCredStartIn = -1;
  let colonSeen = false;
  // runUrlish: the current run of non-space text has '/', '.', a host:port or scheme ':' or '\\' (or a URL) so far;
  // segUrlish: an earlier run did, since the last delimiter (" - ", " | ", …): text after a URL with spaces in its
  // path; dropped: a query was dropped somewhere in the label — later parameters go too, delimiter or not
  let runUrlish = false;
  let segUrlish = false;
  let dropped = false;
  while (i < n) {
    outAt[i] = o.length;
    if (isSpace(s.charCodeAt(i))) {
      if (delimiterAt(s, i)) segUrlish = false;
      else segUrlish ||= runUrlish;
      runUrlish = false;
      prevCredStartIn = colonSeen && credStartIn < i && !delimiterAt(s, i) ? credStartIn : -1;
      o += s[i];
      i++;
      credStartIn = runStart = i;
      colonSeen = false;
      continue;
    }
    const r = opaque(s, f, i) ?? schemeUrl(s, f, i) ?? slashSlashUrl(s, f, i) ?? bareUrl(s, f, i) ?? hostPathUrl(s, f, i);
    if (r !== null) {
      // "sato@example.com/x": the user part before a recognised host goes (not "@types/node": no '/' in it)
      if (r.cred && credStartIn < i - 1) o = o.slice(0, outAt[credStartIn]);
      o += r.text;
      const end = Math.max(r.end, i + 1);
      if (/[?#&]/.test(s.slice(i, end))) dropped = true;
      i = end;
      credStartIn = i;
      colonSeen = false;
      runUrlish = true;
      continue;
    }
    const ml = queryMarker(f, i);
    if (ml > 0 && (runUrlish || segUrlish || dropped || (f[i] === '?' && asciiWord(f, runStart, i))) && queryQualifies(f, i, ml)) {
      i = queryEnd(s, i);
      dropped = true;
      credStartIn = i;
      colonSeen = false;
      continue;
    }
    const c = f[i];
    // "user:password@" before anything host-like, recognised or not ("admin:hunter2@intranet/app")
    if (c === '@') {
      const cr = credentials(s, f, credStartIn, prevCredStartIn, i, runUrlish);
      if (cr !== null) {
        o = o.slice(0, outAt[cr.from]);
        i = cr.last + 1;
        credStartIn = i;
        colonSeen = false;
        prevCredStartIn = -1;
        runUrlish = true;
        continue;
      }
    }
    const orig = s.charCodeAt(i);
    if (isHigh(s.charCodeAt(i)) && i + 1 < n && isLow(s.charCodeAt(i + 1))) {
      o += s.slice(i, i + 2);
      i += 2;
    } else {
      o += s[i];
      i++;
    }
    if (endsUserName(orig, c, colonSeen)) {
      credStartIn = i;
      colonSeen = false;
    } else if (c === ':') colonSeen = true;
    if (c === '/' || c === '.' || c === '\\' || (c === ':' && colonIsUrlish(f, i - 1))) runUrlish = true;
  }
  return o;
}

/** A character after which a user name may start: a path separator, a quote, a bracket, '=', ',', ';', '|', CJK
 * punctuation; before the user part's ':' also any character a user name cannot have ("接続先", "→"). */
function endsUserName(original: number, folded: string, colonSeen: boolean): boolean {
  if ('/\\([{<"\'`=,;|)]}>'.includes(folded)) return true;
  if ((original >= 0x3000 && original <= 0x303f) || (original >= 0x2190 && original <= 0x21ff)) return true;
  return !colonSeen && !(asciiAlnum(folded) || '._%+~-:@'.includes(folded));
}

/** A ':' that belongs to a URL: a scheme's ("x:/") or a port's after a host name or address ("server01:8080",
 * "10.0.0.1:80") — not "Re:", "fix:", "Meeting:" or a time ("10:30"). */
function colonIsUrlish(f: string, i: number): boolean {
  if (i + 1 < f.length && (f[i + 1] === '/' || f[i + 1] === '\\')) return i > 0 && isLetter(f[i - 1]);
  // a scheme written without slashes ("about:blank?…", "mailto:…?subject=", "msteams:…")
  let w = i;
  while (w > 0 && (asciiAlnum(f[w - 1]) || '+.-'.includes(f[w - 1]))) w--;
  const word = asciiLower(f.slice(w, i));
  if (OPAQUE_SCHEMES.has(word) || word.startsWith('ms-')) return true;
  let d = i + 1;
  while (d < f.length && d - i <= 5 && f[d] >= '0' && f[d] <= '9') d++;
  if (d === i + 1 || (d < f.length && asciiAlnum(f[d]))) return false;
  let letterOrDot = false;
  for (let b = i - 1; b >= 0 && (asciiAlnum(f[b]) || '.-_'.includes(f[b])); b--) letterOrDot ||= !(f[b] >= '0' && f[b] <= '9');
  return letterOrDot;
}

/** Schemes written without "//": their ':' makes the text URL-like. */
const OPAQUE_SCHEMES = new Set(['about', 'mailto', 'tel', 'sms', 'sip', 'msteams', 'slack', 'zoommtg', 'skype', 'blob', 'view-source', 'javascript', 'data', 'intent', 'market', 'webcal']);

/** The run so far is one ASCII word ("intranet" in "intranet?sid=…"). */
function asciiWord(f: string, from: number, to: number): boolean {
  if (to <= from || !isLetter(f[from])) return false;
  for (let p = from; p < to; p++) if (!(asciiAlnum(f[p]) || f[p] === '_' || f[p] === '-')) return false;
  return true;
}

/** Not user names before "name:…@": schemes whose part after ':' is an address ("mailto:taro@…"). */
const ADDRESS_SCHEMES = new Set(['mailto', 'sip', 'sips', 'tel', 'sms', 'xmpp', 'im', 'callto']);

/** "user:password@" whose '@' is at `at` (UrlReducer.Credentials documents the rule): where it starts and its last
 * '@', or null. */
function credentials(s: string, f: string, credStartIn: number, prevCredStartIn: number, at: number, urlRun: boolean): { from: number; last: number } | null {
  let st = credStartIn;
  for (let tries = 0; st < at && tries < 3; tries++) {
    const last = credentialsFrom(s, f, st, at, false, urlRun);
    if (last >= 0) return { from: st, last };
    const next = f.indexOf(':', st);
    if (next < 0 || next >= at) break;
    st = next + 1;
  }
  if (prevCredStartIn >= 0 && prevCredStartIn < at) {
    const last = credentialsFrom(s, f, prevCredStartIn, at, true, urlRun);
    if (last >= 0) return { from: prevCredStartIn, last };
  }
  return null;
}

function credentialsFrom(s: string, f: string, st: number, at: number, spaced: boolean, urlRun: boolean): number {
  if (!isLetter(f[st])) return -1;
  let colon = st;
  while (colon < at && (asciiAlnum(f[colon]) || '._-'.includes(f[colon]))) colon++;
  if (colon >= at || f[colon] !== ':' || ADDRESS_SCHEMES.has(asciiLower(f.slice(st, colon)))) return -1;
  const pwStart = colon + 1;
  if (at - pwStart < 1 || at - pwStart > 128) return -1;
  let spaces = 0;
  for (let p = pwStart; p < at; p++) {
    if (f[p] === '/' || f[p] === '\\') return -1;
    if (isSpace(s.charCodeAt(p))) {
      if (!spaced || (p > pwStart && isSpace(s.charCodeAt(p - 1)))) return -1;
      spaces++;
    }
  }
  if (spaced !== (spaces === 1)) return -1;
  // the last '@' before whitespace or a path that a host-like character follows
  let last = -1;
  for (let p = at; p < f.length && p - st <= 200 && !isSpace(s.charCodeAt(p)) && f[p] !== '/' && f[p] !== '\\'; p++)
    if (f[p] === '@' && p + 1 < f.length && hostChar(s.charCodeAt(p + 1), f[p + 1])) last = p;
  let hostStart: number;
  if (last >= 0) hostStart = last + 1;
  else if (!spaced && at + 2 < f.length && isSpace(s.charCodeAt(at + 1)) && hostChar(s.charCodeAt(at + 2), f[at + 2]) && passwordLike(f.slice(pwStart, at))) return at; // "taro:hunter2@ intranet/app"
  // nothing host-like after it, in text that is already a URL ("…/intranet/a:b@&t=1"): the user part goes anyway
  else if (!spaced && urlRun && (at + 1 >= f.length || !hostChar(s.charCodeAt(at + 1), f[at + 1]))) return at;
  else return -1;
  let hostEnd = hostStart;
  while (hostEnd < f.length && (hostChar(s.charCodeAt(hostEnd), f[hostEnd]) || ('.-_:'.includes(f[hostEnd]) && hostEnd > hostStart && f[hostEnd - 1] !== ':'))) hostEnd++;
  // a port belongs to the host; the URL context is a path after it, or a port
  let port = false;
  const colonIn = f.slice(hostStart, hostEnd).indexOf(':');
  if (colonIn >= 0) {
    const c = hostStart + colonIn;
    port = c + 1 < hostEnd && f[c + 1] >= '0' && f[c + 1] <= '9';
    hostEnd = c;
  }
  const path = hostEnd < f.length && (f[hostEnd] === '/' || f[hostEnd] === '\\');
  if (spaced) return path || port ? last : -1;
  return path || port || hostAt(f, hostStart) >= 0 || passwordLike(f.slice(pwStart, at)) ? last : -1;
}

/** A character a host can start with or contain: an ASCII letter or digit, '[' (IPv6), or a non-ASCII letter
 * ("社内サーバ") — not CJK punctuation or full-width symbols. */
function hostChar(original: number, folded: string): boolean {
  return asciiAlnum(folded) || folded === '[' || (original > 0x7f && folded.charCodeAt(0) > 0x7f && !isSpace(original) && /[\p{L}\p{Nd}]/u.test(String.fromCharCode(original)));
}

/** A password-looking text: 4+ characters with a digit or a symbol other than ':' and '.', not only digits, ':' and
 * '.' (a time, a version). */
function passwordLike(pw: string): boolean {
  if (pw.length < 4) return false;
  let digit = false;
  let symbol = false;
  let other = false;
  for (const ch of pw.split('')) {
    if (ch >= '0' && ch <= '9') digit = true;
    else if (!(asciiAlnum(ch) || ch === ':' || ch === '.' || isSpace(ch.charCodeAt(0)))) symbol = true;
    if (!((ch >= '0' && ch <= '9') || ch === ':' || ch === '.')) other = true;
  }
  return (digit || symbol) && other;
}

/** A scheme-less single-label host with a port and a path ("server01:8080/…"), or with a path and a query
 * ("intranet/x?…"): its path segments that are long tokens become `:id`. Relative paths ("refs/heads/…",
 * "src/LongName/x.cs") are left alone. */
function hostPathUrl(s: string, f: string, i: number): Hit | null {
  if (!isLetter(f[i])) return null;
  if (i > 0 && (asciiAlnum(f[i - 1]) || '_.-/\\'.includes(f[i - 1]))) return null;
  let p = i + 1;
  while (p < f.length && p - i < 63 && (asciiAlnum(f[p]) || f[p] === '_' || f[p] === '-')) p++;
  let port = false;
  if (p < f.length && f[p] === ':') {
    let q = p + 1;
    while (q < f.length && q - p <= 5 && f[q] >= '0' && f[q] <= '9') q++;
    if (q > p + 1) {
      p = q;
      port = true;
    }
  }
  if (p >= f.length || (f[p] !== '/' && f[p] !== '\\')) return null;
  let pathEnd = pathEndAt(s, f, p);
  const query = pathEnd < f.length && (f[pathEnd] === '?' || f[pathEnd] === '#');
  if (!port && !query) return null;
  while (pathEnd > p && '.,;:!)]}'.includes(f[pathEnd - 1])) pathEnd--;
  const segments = f.slice(p, pathEnd).split(/[/\\]/);
  let changed = false;
  for (let k = 0; k < segments.length; k++)
    if (longToken(segments[k])) {
      segments[k] = ID_TOKEN;
      changed = true;
    }
  if (!changed) return null;
  return { text: s.slice(i, p) + segments.join('/'), end: pathEnd };
}

/** A path segment that is a key, not a word: 16+ letters, digits, '_' or '-' with a digit and a letter, or 20+
 * letters in both cases. */
function longToken(seg: string): boolean {
  return (seg.length >= 16 && /^[A-Za-z0-9_-]+$/.test(seg) && /[0-9]/.test(seg) && /[A-Za-z]/.test(seg)) || mixedLetters(seg);
}

/** 20+ ASCII letters with upper and lower case ("AbCdEfGhIjKlMnOpQrStUv"): a generated key. */
function mixedLetters(seg: string): boolean {
  return seg.length >= 20 && /^[A-Za-z]+$/.test(seg) && /[A-Z]/.test(seg) && /[a-z]/.test(seg);
}

/** Where a URL's path starting at `p` ends: at whitespace, a stop character, '?', '#', or non-ASCII text glued to an
 * ASCII segment. */
function pathEndAt(s: string, f: string, p: number): number {
  const n = f.length;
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
  return p;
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
    out += c >= 0xff01 && c <= 0xff5e ? String.fromCharCode(c - 0xfee0)
      : c === 0xfe56 ? '?' : c === 0xfe5f ? '#' : c === 0xfe60 ? '&' : c === 0xfe54 ? ';' : c === 0xfe66 ? '=' : s[k]; // small forms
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
  const p = pathEndAt(s, f, hostEnd);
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
  // eq: a parameter whose key is ASCII ("?token=", "#access_token=", "&k=") — not "#案件=A社" or "?場所=本社"
  let eq = false;
  let token = true;
  let keyAscii = true;
  while (e < f.length && !isSpace(f.charCodeAt(e))) {
    const c = f[e];
    if (c === '=' || (c === '%' && e + 2 < f.length && f[e + 1] === '3' && (f[e + 2] === 'D' || f[e + 2] === 'd'))) eq ||= keyAscii;
    if ('?&;#/'.includes(c)) keyAscii = true;
    else if (!(asciiAlnum(c) || '._~%+-[]='.includes(c))) keyAscii = false;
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
    // a quote or bracket ends the query unless more parameters follow it ("?name=O'Brien&token=…")
    if (quotes && (c === 0x22 || c === 0x27 || c === 0x3c || c === 0x3e || c === 0x300d || c === 0x300f || c === 0x3011 || c === 0x3009 || c === 0x300b || c === 0xff09)
      && !moreParameters(s, p + 1)) break;
    p++;
  }
  return p;
}

/** '&' or '=' before the next delimiter or line break. */
function moreParameters(s: string, p: number): boolean {
  for (; p < s.length && !delimiterAt(s, p); p++) {
    const c = s.charCodeAt(p);
    if (c === 0x0d || c === 0x0a || c === 0x85 || c === 0x2028 || c === 0x2029) return false;
    if (c === 0x26 || c === 0x3d || c === 0xff06 || c === 0xff1d) return true;
  }
  return false;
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
  if (mixedLetters(decoded)) return ID_TOKEN; // "AbCdEfGhIjKlMnOpQrStUv": a generated key
  // free text: non-ASCII, spaces, other special characters or long slugs are names, titles or search terms, not routes
  if (/[^A-Za-z0-9._~-]/.test(decoded) || decoded.length > 24) return NAME_TOKEN;
  return raw;
}
