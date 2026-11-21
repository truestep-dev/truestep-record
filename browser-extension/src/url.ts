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
