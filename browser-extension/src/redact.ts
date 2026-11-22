// Label redaction, as the recorder's PrivacyFilter does it (which runs again on everything): URLs are reduced like a
// page URL (query strings and fragments dropped, ids templated: url.ts reduceUrlsIn), e-mail addresses become [email],
// runs of 7+ digits (optionally separated by '-' or spaces) become [number], strings are capped.

import { reduceUrlsIn } from './url.ts';

const EMAIL = /[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g;
const LONG_DIGITS = /(?<![0-9])[0-9](?:[- ]?[0-9]){6,}(?![0-9])/g;

export function redact(s: string, max = 200): string {
  const r = reduceUrlsIn(s).replace(EMAIL, '[email]').replace(LONG_DIGITS, '[number]');
  return r.length <= max ? r : r.slice(0, max) + '…';
}

/** Collapses whitespace and caps; undefined for empty strings. */
export function clean(s: string | null | undefined, max: number): string | undefined {
  if (s == null) return undefined;
  const t = s.replace(/\s+/g, ' ').trim();
  if (t === '') return undefined;
  return t.length <= max ? t : t.slice(0, max);
}
