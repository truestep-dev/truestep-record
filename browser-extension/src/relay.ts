// What the service worker does to every event before it leaves the browser: checks the sender's origin against the
// policy, takes tab / frame / URL from the browser (not from the page), reduces the URL, redacts the title, drops page
// text outside the value window, caps sizes.

import type { AiAttachment, AiFacts, ElementDesc, PageEvent, PathStep, TargetState, Uniqueness, Verb } from './protocol.ts';
import { PROMPT_KINDS } from './ai/classify.ts';
import { stripText } from './protocol.ts';
import { allowsHost, observing, valuesActive, type Policy } from './policy.ts';
import { clean, redact } from './redact.ts';
import { hostOf, reduceUrl } from './url.ts';

export const VERBS: ReadonlySet<Verb> = new Set<Verb>([
  'navigate', 'tab_activate', 'title_change', 'click', 'double_click', 'invoke', 'submit', 'value_change', 'toggle_change', 'focus',
  'itemstatus_change', 'alert_show', 'dialog_open', 'dialog_close', 'ai_prompt', 'ai_answer', 'copy',
]);

const HASH = /^[0-9a-f]{32}$/;
const ATTACHMENT_KINDS = new Set(['image', 'file', 'clipboard_image']);
const count = (v: unknown, max: number): number | undefined =>
  typeof v === 'number' && Number.isInteger(v) && v >= 0 && v <= max ? v : undefined;

/** The AI facts of an event, from known fields only. Hashes only when the policy carries a hash key (the content
 * script computes none without one; this is defence in depth against an unkeyed hash). */
export function aiFacts(v: unknown, keyed: boolean): AiFacts | undefined {
  if (typeof v !== 'object' || v === null) return undefined;
  const o = v as Record<string, unknown>;
  const turn = count(o.turn, 100_000);
  if (!turn) return undefined;
  const ai: AiFacts = { turn };
  const hash = (x: unknown) => (keyed && typeof x === 'string' && HASH.test(x) ? x : undefined);
  const conv = hash(o.conv);
  if (conv) ai.conv = conv;
  if (typeof o.kind === 'string') ai.kind = (PROMPT_KINDS as readonly string[]).includes(o.kind) ? o.kind : 'other';
  const h = hash(o.hash);
  if (h) ai.hash = h;
  if (typeof o.text === 'string' && o.text.trim() !== '') ai.text = o.text.slice(0, 1000);
  if (Array.isArray(o.attachments)) {
    ai.attachments = o.attachments.slice(0, 10).flatMap((x): AiAttachment[] => {
      if (typeof x !== 'object' || x === null) return [];
      const a = x as Record<string, unknown>;
      if (typeof a.kind !== 'string' || !ATTACHMENT_KINDS.has(a.kind)) return [];
      const r: AiAttachment = { kind: a.kind as AiAttachment['kind'] };
      const nh = hash(a.nameHash);
      if (nh) r.nameHash = nh;
      const size = count(a.size, Number.MAX_SAFE_INTEGER);
      if (size !== undefined) r.size = size;
      const mtime = count(a.mtime, 253402300799000);
      if (mtime) r.mtime = mtime;
      return [r];
    });
  }
  return ai;
}

export interface SenderInfo {
  tabId?: number;
  frameId?: number;
  /** The frame's URL as the browser reports it. */
  url?: string;
  /** The tab's title as the browser reports it. */
  tabTitle?: string;
}

const str = (v: unknown, max: number): string | undefined => (typeof v === 'string' ? clean(v, max) : undefined);

function step(v: unknown): PathStep | null {
  if (typeof v !== 'object' || v === null) return null;
  const o = v as Record<string, unknown>;
  const role = str(o.role, 40);
  if (!role) return null;
  const s: PathStep = { role };
  const name = str(o.name, 80);
  if (name) {
    s.name = redact(name);
    s.nameSource = o.nameSource === 'label' ? 'label' : 'content'; // unknown: treated as page data
  }
  const id = str(o.id, 64);
  if (id) s.id = redact(id);
  return s;
}

function element(v: unknown): ElementDesc | undefined {
  if (typeof v !== 'object' || v === null) return undefined;
  const o = v as Record<string, unknown>;
  if (typeof o.key !== 'number' || !Number.isInteger(o.key)) return undefined;
  const d: ElementDesc = {
    key: o.key,
    role: str(o.role, 40) ?? 'generic',
    tag: str(o.tag, 20) ?? '',
    path: Array.isArray(o.path) ? o.path.slice(0, 6).map(step).filter((s): s is PathStep => s !== null) : [],
  };
  const name = str(o.name, 80);
  if (name) {
    d.name = redact(name);
    d.nameSource = o.nameSource === 'label' ? 'label' : 'content'; // unknown: treated as page data
  }
  const type = str(o.type, 20);
  if (type) d.type = type;
  const id = str(o.id, 64);
  if (id) {
    d.id = redact(id);
    if (o.idCount === 1 || o.idCount === 2) d.idCount = o.idCount;
    if (o.inShadow === true) d.inShadow = true;
  }
  if (o.sensitive === true) d.sensitive = true;
  return d;
}

/** Who sent a runtime message: the extension's own pages (the options page, also when it is open in a tab: it then
 * has a `tab` too), a content script in a page, or something else. Checked in this order. */
export function senderKind(sender: { id?: string; url?: string; tab?: unknown }, extensionId: string, extensionBase: string): 'extension' | 'content' | 'other' {
  if (sender.id === extensionId && typeof sender.url === 'string' && sender.url.startsWith(extensionBase)) return 'extension';
  if (sender.id === extensionId && sender.tab) return 'content';
  return 'other';
}

/** The tab's title may describe a frame's event only when the tab's own (top-level) origin is allowed. */
export function tabTitleFor(p: Policy, tab: { url?: string; title?: string } | undefined): string | undefined {
  return tab?.url && allowsHost(p, hostOf(tab.url)) ? tab.title : undefined;
}

/** Host-permission patterns to give back: granted for a domain an earlier recorder policy allowed and the current
 * recorder policy no longer does. (A missing recorder revokes nothing: the next start would need new grants.) */
export function revokedPatterns(previous: string[], current: string[], granted: string[]): string[] {
  return previous.filter((p) => !current.includes(p) && granted.includes(p));
}

const PATTERNS = new Set(['Invoke', 'Value', 'Toggle', 'SelectionItem', 'ExpandCollapse', 'ScrollItem']);

/** Replay facts of a click (src/replay.ts): counts 0..2 only. */
export function uniqueness(raw: unknown): Uniqueness | undefined {
  if (typeof raw !== 'object' || raw === null) return undefined;
  const o = raw as Record<string, unknown>;
  const u: Uniqueness = {};
  for (const k of ['automationId', 'name', 'path'] as const) {
    const v = o[k];
    if (typeof v === 'number' && Number.isInteger(v) && v >= 0) u[k] = Math.min(v, 2);
  }
  return Object.keys(u).length > 0 ? u : undefined;
}

/** Replay facts of a click: booleans and known pattern names only. */
export function targetState(raw: unknown): TargetState | undefined {
  if (typeof raw !== 'object' || raw === null) return undefined;
  const o = raw as Record<string, unknown>;
  if (typeof o.enabled !== 'boolean' || typeof o.offscreen !== 'boolean') return undefined;
  const patterns = Array.isArray(o.patterns) ? o.patterns.filter((p): p is string => typeof p === 'string' && PATTERNS.has(p)).slice(0, 6) : [];
  const t: TargetState = { enabled: o.enabled, offscreen: o.offscreen, patterns };
  if (typeof o.readOnly === 'boolean') t.readOnly = o.readOnly;
  return t;
}

/** The event as it is sent to the host, or null when it must not leave the browser. */
export function prepareEvent(raw: unknown, sender: SenderInfo, p: Policy, localPause: boolean, now: number): PageEvent | null {
  if (!observing(p, localPause)) return null;
  if (sender.tabId === undefined || sender.tabId < 0 || !sender.url || !allowsHost(p, hostOf(sender.url))) return null;
  if (typeof raw !== 'object' || raw === null) return null;
  const o = raw as Record<string, unknown>;
  if (typeof o.verb !== 'string' || !VERBS.has(o.verb as Verb) || typeof o.t !== 'number' || !Number.isFinite(o.t)) return null;
  const url = reduceUrl(sender.url);
  if (url === null) return null;
  const title = str(sender.tabTitle ?? o.title, 300);
  let e: PageEvent = {
    verb: o.verb as Verb,
    t: o.t,
    doc: str(o.doc, 16) ?? '',
    url,
    tab: sender.tabId,
    frame: sender.frameId ?? 0,
  };
  if (title) e.title = redact(title);
  const el = element(o.el);
  if (el) e.el = el;
  if (typeof o.state === 'string' && ['on', 'off', 'invalid', ''].includes(o.state)) e.state = o.state;
  const role = str(o.role, 20);
  if (role) e.role = role;
  if (typeof o.value === 'string' && !el?.sensitive) e = { ...e, value: o.value.slice(0, 1000) };
  const text = str(o.text, 1000);
  if (text) e.text = text;
  if (typeof o.dialog === 'object' && o.dialog !== null) {
    const d = o.dialog as Record<string, unknown>;
    if (d.type === 'alert' || d.type === 'confirm' || d.type === 'prompt') {
      e.dialog = { type: d.type };
      if (typeof d.message === 'string') e.dialog.message = d.message.slice(0, 1000);
      if (typeof d.result === 'boolean') e.dialog.result = d.result;
    }
  }
  if (e.verb === 'click' || e.verb === 'double_click') {
    const uniq = uniqueness(o.uniq);
    if (uniq) e.uniq = uniq;
    const target = targetState(o.target);
    if (target) e.target = target;
  }
  const ai = aiFacts(o.ai, p.hashKey !== null);
  if (ai) e.ai = ai;
  // AI verbs carry their facts; a copy is reported only from an AI answer
  if ((e.verb === 'ai_prompt' || e.verb === 'ai_answer' || e.verb === 'copy') && !e.ai) return null;

  if (!valuesActive(p, now)) e = stripText(e);
  return e;
}
