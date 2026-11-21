// URL reduction: origin + path, query and fragment dropped, identifier-like path segments templated.
// The recorder does the same again (src/Wintrail.Browser/UrlReducer.cs); both are tested against test/vectors/url.json.

export const ID_TOKEN = ':id';
export const EMAIL_TOKEN = ':email';

function parse(href: string): URL | null {
  try {
    const u = new URL(href);
    return (u.protocol === 'http:' || u.protocol === 'https:') && u.hostname !== '' ? u : null;
  } catch {
    return null;
  }
}

/** The reduced URL, or null when `href` is not an absolute http(s) URL. */
export function reduceUrl(href: string): string | null {
  const u = parse(href);
  if (!u) return null;
  const path = u.pathname.split('/').map(segment).join('/');
  return `${u.protocol}//${u.host}${path === '' ? '/' : path}`;
}

/** The lower-case host of an http(s) URL, or null. */
export function hostOf(href: string): string | null {
  return parse(href)?.hostname ?? null;
}

/** One path segment: kept, or replaced by `:id` / `:email`. Matrix parameters (`;jsessionid=…`) are dropped. */
export function segment(raw: string): string {
  const semi = raw.indexOf(';');
  if (semi >= 0) raw = raw.slice(0, semi);
  if (raw === '') return raw;
  let decoded = raw;
  try {
    decoded = decodeURIComponent(raw);
  } catch {
    // keep the raw segment
  }
  if (decoded.includes('@')) return EMAIL_TOKEN;
  if (/[0-9]{3,}|^[0-9]+$/.test(decoded)) return ID_TOKEN;
  if (/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(decoded)) return ID_TOKEN;
  if (/^[0-9a-f]{8,}$/i.test(decoded)) return ID_TOKEN;
  if (decoded.length >= 16 && /^[A-Za-z0-9_-]+$/.test(decoded) && /[A-Za-z]/.test(decoded) && /[0-9]/.test(decoded)) return ID_TOKEN;
  return raw;
}
