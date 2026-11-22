// Replay facts of a click (docs/event-schema.md#replay-facts): how many elements of the page share the clicked
// element's locators (uniqueness), and the element's state (target). Reads only: attributes, roles, the layout box.
// Counts only leave the page — never names or values beyond what describe() already sends.

import type { TargetState, Uniqueness } from './protocol.ts';
import { named, pathOf, roleOf, stableId } from './describe.ts';

/** Counting stops here: 2 means "two or more". */
export const CAP = 2;
/** Elements of the clicked role looked at per click at most, and the time it may take: beyond either, uniqueness is
 * left out (the click is reported without it). */
export const MAX_SCAN = 2000;
export const MAX_MS = 20;

/** The path of describe() as one comparable string (role, name, id per step). */
function pathKey(el: Element, content: boolean): string {
  return pathOf(el, content).map((s) => `${s.role}|${s.id ?? ''}|${s.id ? '' : (s.name ?? '')}`).join('/');
}

/** The element's own predicate as in the path string: its stable id, else its name. */
function ownKey(el: Element, role: string, content: boolean): string {
  const id = stableId(el.getAttribute('id'));
  return id ? `#${id}` : `@${named(el, role, content)?.name ?? ''}`;
}

/**
 * W1 uniqueness of `el` in its document: the elements with the same role and the same stable id (`automationId` — the
 * DOM id is what Chromium exposes as AutomationId), the same accessible name (`name`, by the same rules as describe(),
 * so `content` decides whether page text may name elements), and the same describe() path (`path`). Counts stop at
 * CAP; a locator the element does not have is left out; on a page with more than MAX_SCAN elements of that role, or
 * when counting takes longer than MAX_MS, nothing is counted.
 */
export function uniquenessOf(el: Element, content = false, now: () => number = () => performance.now()): Uniqueness | undefined {
  const start = now();
  const doc = el.ownerDocument;
  const role = roleOf(el);
  const id = stableId(el.getAttribute('id'));
  const name = named(el, role, content)?.name;
  const myPath = pathKey(el, content);
  const myKey = ownKey(el, role, content);
  let ids = 0;
  let names = 0;
  let paths = 0;
  let scanned = 0;
  const all = doc.getElementsByTagName('*');
  for (let i = 0; i < all.length; i++) {
    // the time budget covers the whole loop (every element is looked at for its role), the count only that role
    if (i % 256 === 255 && now() - start > MAX_MS) return undefined;
    const other = all[i];
    if (roleOf(other) !== role) continue;
    if (++scanned > MAX_SCAN || (scanned % 100 === 0 && now() - start > MAX_MS)) return undefined;
    if (id !== undefined && ids < CAP && other.getAttribute('id') === id) ids++;
    if (name !== undefined && names < CAP && named(other, role, content)?.name === name) names++;
    if (paths < CAP && ownKey(other, role, content) === myKey && pathKey(other, content) === myPath) paths++;
    if ((id === undefined || ids >= CAP) && (name === undefined || names >= CAP) && paths >= CAP) break;
  }
  const u: Uniqueness = { path: Math.max(1, paths) };
  if (id !== undefined) u.automationId = Math.max(1, ids);
  if (name !== undefined) u.name = Math.max(1, names);
  return u;
}

/** UI Automation patterns Chromium exposes for a role (the subset `target.patterns` names). */
export function patternsOf(el: Element, role: string): string[] {
  const p: string[] = [];
  const popup = el.hasAttribute('aria-haspopup') && el.getAttribute('aria-haspopup') !== 'false';
  switch (role) {
    case 'button':
    case 'link':
    case 'menuitem':
      p.push('Invoke');
      if (popup || el.hasAttribute('aria-expanded')) p.push('ExpandCollapse');
      break;
    case 'checkbox':
    case 'switch':
    case 'menuitemcheckbox':
      p.push('Toggle');
      break;
    case 'radio':
    case 'menuitemradio':
    case 'option':
    case 'tab':
      p.push('SelectionItem');
      break;
    case 'textbox':
    case 'searchbox':
      p.push('Value');
      break;
    case 'combobox':
      p.push('Value', 'ExpandCollapse');
      break;
    case 'treeitem':
      p.push('SelectionItem');
      if (el.hasAttribute('aria-expanded')) p.push('ExpandCollapse');
      break;
    default:
      if (el.hasAttribute('aria-expanded')) p.push('ExpandCollapse');
  }
  return p;
}

/** Disabled: the `disabled` state (also from a disabled fieldset) or aria-disabled on it or an ancestor. */
export function isDisabled(el: Element): boolean {
  try {
    if (el.matches(':disabled')) return true;
  } catch {
    // an engine without :disabled
  }
  return el.closest('[aria-disabled="true"]') !== null;
}

/** Off screen: hidden, no layout box, or a box entirely outside the viewport. */
export function isOffscreen(el: Element): boolean {
  if (el.closest('[hidden],[aria-hidden="true"]') !== null) return true;
  const view = el.ownerDocument.defaultView;
  const r = (el as HTMLElement).getBoundingClientRect?.();
  if (!r || !view) return false;
  if (r.width === 0 && r.height === 0) return true;
  return r.bottom <= 0 || r.right <= 0 || r.top >= view.innerHeight || r.left >= view.innerWidth;
}

/** W2 target state of `el` when it was clicked. */
export function targetOf(el: Element): TargetState {
  const role = roleOf(el);
  const t: TargetState = { enabled: !isDisabled(el), offscreen: isOffscreen(el), patterns: patternsOf(el, role) };
  if (t.patterns.includes('Value')) {
    t.readOnly = (el as Element & { readOnly?: boolean }).readOnly === true || el.getAttribute('aria-readonly') === 'true';
  }
  return t;
}

/** The facts sent with a click: uniqueness (when the page is small enough to count) and the target's state. */
export function clickFacts(el: Element, content: boolean): { uniq?: Uniqueness; target: TargetState } {
  const uniq = uniquenessOf(el, content);
  return uniq ? { uniq, target: targetOf(el) } : { target: targetOf(el) };
}
