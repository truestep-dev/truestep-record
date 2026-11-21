// The policy the recorder sends through the native host (docs/browser.md#policy-domains-values-pause).

export interface Policy {
  recorder: boolean;
  paused: boolean;
  /** Normalized entries: "orders.example.com" (that host) or "*.intra.example" (it and every subdomain). */
  domains: string[];
  values: boolean;
  /** End of the value window, Unix ms. */
  valuesUntil: number | null;
  dialogs: boolean;
  /** The recorder's key for AI-chat hashes (base64, 16–64 bytes), or null: no hashes at all. */
  hashKey: string | null;
}

export const OFF: Policy = { recorder: false, paused: false, domains: [], values: false, valuesUntil: null, dialogs: false, hashKey: null };

const BASE64 = /^[A-Za-z0-9+/]+={0,2}$/;

/** A base64 key of 16–64 bytes, else null. */
export function sanitizeKey(v: unknown): string | null {
  if (typeof v !== 'string' || v.length > 128 || v.length % 4 !== 0 || !BASE64.test(v)) return null;
  const bytes = (v.length / 4) * 3 - (v.endsWith('==') ? 2 : v.endsWith('=') ? 1 : 0);
  return bytes >= 16 && bytes <= 64 ? v : null;
}

const HOST = /^(\*\.)?[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$/;

/** Takes only the known, well-formed fields of a policy message. */
export function sanitizePolicy(m: unknown): Policy {
  if (typeof m !== 'object' || m === null) return OFF;
  const o = m as Record<string, unknown>;
  if (o.type !== 'policy') return OFF;
  const domains = Array.isArray(o.domains)
    ? o.domains.filter((d): d is string => typeof d === 'string' && HOST.test(d)).slice(0, 500)
    : [];
  const until = typeof o.valuesUntil === 'number' && Number.isFinite(o.valuesUntil) ? o.valuesUntil : null;
  return {
    recorder: o.recorder === true,
    paused: o.paused === true,
    domains,
    values: o.values === true && until !== null,
    valuesUntil: until,
    dialogs: o.dialogs === true,
    hashKey: sanitizeKey(o.hashKey),
  };
}


/** True when `host` is allowed by the policy's domain list (same rules as DomainList.cs). */
export function allowsHost(p: Policy, host: string | null | undefined): boolean {
  if (!host) return false;
  const h = host.toLowerCase().replace(/\.$/, '');
  return p.domains.some((d) => {
    if (d.startsWith('*.')) {
      const base = d.slice(2);
      return h === base || h.endsWith('.' + base);
    }
    return h === d;
  });
}

/** Whether anything is observed at all. */
export function observing(p: Policy, localPause: boolean): boolean {
  return p.recorder && !p.paused && !localPause && p.domains.length > 0;
}

/** Whether page text / values may be sent at `now` (Unix ms). */
export function valuesActive(p: Policy, now: number): boolean {
  return p.values && p.valuesUntil !== null && now < p.valuesUntil;
}

/** Match patterns for chrome.permissions / chrome.scripting ("*.example.com" also matches example.com itself). */
export function matchPatterns(domains: string[]): string[] {
  return domains.map((d) => `*://${d}/*`);
}

/** What is injected into tabs that were already open when observation starts (registered scripts only run on the
 * next load): the dialog wrapper into the page's main world when JS dialogs are observed, then the content script. */
export function existingTabInjections(dialogs: boolean): { file: string; world: 'MAIN' | 'ISOLATED' }[] {
  return [...(dialogs ? [{ file: 'dialogs-main.js', world: 'MAIN' as const }] : []), { file: 'content.js', world: 'ISOLATED' as const }];
}
