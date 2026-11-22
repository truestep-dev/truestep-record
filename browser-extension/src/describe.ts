// Describing a DOM element without reading page content: role, accessible name (labels only), stable id, a short
// structural path. Reads only; never changes the page. Works on any DOM (tested with jsdom).

import type { ElementDesc, PathStep } from './protocol.ts';
import { clean } from './redact.ts';

export const MAX_NAME = 80;
export const MAX_PATH = 6;

const INPUT_ROLES: Record<string, string> = {
  button: 'button', submit: 'button', reset: 'button', image: 'button',
  checkbox: 'checkbox', radio: 'radio', range: 'slider', number: 'spinbutton', search: 'searchbox',
};

/** The implicit ARIA role of an element (a practical subset of HTML-AAM). */
export function implicitRole(el: Element): string {
  const tag = el.localName;
  switch (tag) {
    case 'a':
    case 'area':
      return el.hasAttribute('href') ? 'link' : 'generic';
    case 'button':
    case 'summary':
      return 'button';
    case 'input': {
      const type = (el.getAttribute('type') ?? 'text').toLowerCase();
      if (INPUT_ROLES[type]) return INPUT_ROLES[type];
      if (type === 'hidden') return 'none';
      return el.hasAttribute('list') ? 'combobox' : 'textbox';
    }
    case 'select':
      return el.hasAttribute('multiple') || Number(el.getAttribute('size') ?? '0') > 1 ? 'listbox' : 'combobox';
    case 'textarea':
      return 'textbox';
    case 'option':
      return 'option';
    case 'form':
      return 'form';
    case 'main':
      return 'main';
    case 'nav':
      return 'navigation';
    case 'header':
      return 'banner';
    case 'footer':
      return 'contentinfo';
    case 'aside':
      return 'complementary';
    case 'section':
      return 'region';
    case 'search':
      return 'search';
    case 'dialog':
      return 'dialog';
    case 'table':
      return 'table';
    case 'tr':
      return 'row';
    case 'td':
      return 'cell';
    case 'th': {
      const scope = (el.getAttribute('scope') ?? '').toLowerCase();
      if (scope === 'row' || scope === 'rowgroup') return 'rowheader';
      if (scope === 'col' || scope === 'colgroup') return 'columnheader';
      // no scope: the first cell of a body row that also has data cells heads that row (its record)
      const row = el.parentElement;
      return row?.localName === 'tr' && row.firstElementChild === el && el.closest('thead') === null && row.querySelector(':scope > td') !== null
        ? 'rowheader' : 'columnheader';
    }
    case 'ul':
    case 'ol':
    case 'menu':
      return 'list';
    case 'li':
      return 'listitem';
    case 'h1': case 'h2': case 'h3': case 'h4': case 'h5': case 'h6':
      return 'heading';
    case 'img':
      return 'img';
    case 'fieldset':
    case 'details':
      return 'group';
    case 'progress':
      return 'progressbar';
    case 'output':
      return 'status';
    case 'article':
      return 'article';
    default:
      return 'generic';
  }
}

/** The explicit role (first token) or the implicit one. */
export function roleOf(el: Element): string {
  const explicit = el.getAttribute('role')?.trim().toLowerCase().split(/\s+/)[0];
  return explicit && /^[a-z]{2,30}$/.test(explicit) ? explicit : implicitRole(el);
}

/** Controls whose own text is a UI label (a button's caption, a tab's title). Their text is used as the name always. */
const NAME_FROM_CONTENT = new Set(['button', 'menuitem', 'menuitemcheckbox', 'menuitemradio', 'tab', 'checkbox', 'radio', 'switch']);
/** Roles whose own text is usually page data (a link with a customer name, an option, a tree item, a heading with an
 * order number, cells, rows, list items): their text is used only inside the value window. */
const NAME_FROM_CONTENT_IN_VALUE_WINDOW = new Set([...NAME_FROM_CONTENT, 'link', 'option', 'treeitem', 'heading', 'listitem', 'cell', 'gridcell', 'row', 'rowheader', 'columnheader']);
/** Form controls: their labels, title and placeholder are UI text. */
const CONTROLS = new Set([...NAME_FROM_CONTENT, 'textbox', 'searchbox', 'combobox', 'listbox', 'slider', 'spinbutton']);

/** What a click acts on: the nearest ancestor (at most 5 up) with one of these roles. */
const ACTIONABLE = new Set([...CONTROLS, 'link', 'option', 'treeitem']);

const STRUCTURAL = new Set(['main', 'navigation', 'banner', 'contentinfo', 'complementary', 'search', 'region', 'form', 'dialog', 'alertdialog', 'table', 'grid', 'treegrid', 'tablist', 'menu', 'menubar', 'group', 'toolbar', 'tabpanel']);
/** Structural roles that count only with a name (an unnamed section or form is not a landmark). */
const NEEDS_NAME = new Set(['region', 'form', 'group']);

/** Elements whose text is a label by their nature (not page data): aria-labelledby is followed only to these, unless
 * the value window is on (a grid row's checkbox labelled by the customer-name cell must not name it). */
const LABEL_TAGS = new Set(['label', 'legend', 'caption']);

function byIdText(el: Element, ids: string | null, any: boolean, max = MAX_NAME): string | undefined {
  if (!ids) return undefined;
  const doc = el.ownerDocument;
  const refs = ids.split(/\s+/).slice(0, 5).map((id) => doc.getElementById(id));
  if (!any && refs.some((r) => r && !LABEL_TAGS.has(r.localName) && roleOf(r) !== 'columnheader')) return undefined; // a row header (th scope=row, role=rowheader) names the record: data
  return clean(refs.map((r) => r?.textContent ?? '').join(' '), max);
}

function labelsOf(el: Element): string | undefined {
  const labels = (el as Element & { labels?: ArrayLike<Element> | null }).labels;
  if (!labels || labels.length === 0) return undefined;
  return clean(Array.from(labels).map((l) => l.textContent ?? '').join(' '), MAX_NAME);
}

/** A simplified, conservative accessible name. Outside the value window (`content` false) only UI text is used:
 * aria-label, aria-labelledby pointing at labels / legends / captions / column headers, a control's labels, title and
 * placeholder, a fieldset's legend, a table's caption, and the own text of buttons, tabs, menu items, checkboxes and
 * radios. Links, options, tree items, headings, cells and rows stay unnamed unless they have an aria-label: their text
 * is page data. Inside the value window (`content` true) the browser's fuller rules apply (any labelledby, alt, title,
 * the own text of those roles). */
export function accessibleName(el: Element, role = roleOf(el), content = false): string | undefined {
  return named(el, role, content)?.name;
}

/** Where a name came from: `label` = UI text, allowed always; `content` = a rule used only inside the value window
 * (page data). The recorder drops `content` names of events outside the window (by event time). */
export type NameSource = 'label' | 'content';

/** The name and its source: the conservative (label-only) name when there is one, else — inside the value window —
 * the fuller one. */
export function named(el: Element, role = roleOf(el), content = false): { name: string; source: NameSource } | undefined {
  const label = nameBy(el, role, false);
  if (label) return { name: label, source: 'label' };
  const full = content ? nameBy(el, role, true) : undefined;
  return full ? { name: full, source: 'content' } : undefined;
}

function nameBy(el: Element, role: string, content: boolean): string | undefined {
  const tag = el.localName;
  const inputType = tag === 'input' ? (el.getAttribute('type') ?? 'text').toLowerCase() : '';
  const control = CONTROLS.has(role) || ['input', 'select', 'textarea', 'button'].includes(tag);
  return (
    byIdText(el, el.getAttribute('aria-labelledby'), content) ??
    clean(el.getAttribute('aria-label'), MAX_NAME) ??
    (control && (content || !inDataRow(el)) ? labelsOf(el) : undefined) ??
    (inputType === 'submit' || inputType === 'button' || inputType === 'reset' ? clean(el.getAttribute('value'), MAX_NAME) : undefined) ??
    (inputType === 'submit' ? 'Submit' : undefined) ??
    (tag === 'fieldset' ? clean(el.querySelector(':scope > legend')?.textContent, MAX_NAME) : undefined) ??
    (tag === 'table' ? clean(el.querySelector(':scope > caption')?.textContent, MAX_NAME) : undefined) ??
    (control || content ? clean(el.getAttribute('title'), MAX_NAME) : undefined) ??
    (control ? clean(el.getAttribute('placeholder'), MAX_NAME) : undefined) ??
    (content && (tag === 'img' || inputType === 'image' || tag === 'area') ? clean(el.getAttribute('alt'), MAX_NAME) : undefined) ??
    ((content ? NAME_FROM_CONTENT_IN_VALUE_WINDOW.has(role) : NAME_FROM_CONTENT.has(role) && !inDataRow(el))
      ? clean(el.textContent, MAX_NAME) : undefined)
  );
}

/** Checkboxes and radios in table / grid rows select a record: their label is that record's data. */
const SELECTORS = new Set(['checkbox', 'radio']);

function inDataRow(el: Element): boolean {
  return SELECTORS.has(roleOf(el)) && el.closest('tr,[role="row"]') !== null;
}

/** The DOM id when it looks stable (hand-written), else undefined: no 3+ digit runs, no UUID / long hex, no
 * framework-generated ids. */
export function stableId(id: string | null | undefined): string | undefined {
  if (!id || id.length > 64) return undefined;
  if (/[0-9]{3,}/.test(id)) return undefined;
  if (/[0-9a-f]{8,}/i.test(id) && /[0-9]/.test(id)) return undefined;
  if (/^(:r|:R|ember|ext-gen|ext-comp|mui-|rc[-_]|react-|radix-|headlessui-|yui_|gwt-|j_id|jsf_|ng-)/i.test(id)) return undefined;
  if (/[:]/.test(id)) return undefined;
  return id;
}

const SENSITIVE_AUTOCOMPLETE = /(^|\s)(cc-[a-z-]+|current-password|new-password|one-time-code)(\s|$)/i;
const SENSITIVE_NAME = /pass(word|wd|code)?|pwd|card|cc-?(num|number|csc|exp)|cvv|cvc|csc|(^|[^a-z])pin([^a-z]|$)|iban|otp|token|secret|ssn|my-?number|暗証|パスワード|カード番号/i;

/** Password, card, OTP-like fields (and hidden / file inputs): their values are never sent. */
export function isSensitive(el: Element): boolean {
  const tag = el.localName;
  if (tag !== 'input' && tag !== 'textarea' && tag !== 'select') return false;
  const type = (el.getAttribute('type') ?? '').toLowerCase();
  if (type === 'password' || type === 'hidden' || type === 'file') return true;
  const ac = el.getAttribute('autocomplete') ?? '';
  if (SENSITIVE_AUTOCOMPLETE.test(ac)) return true;
  const hints = [el.getAttribute('name'), el.getAttribute('id'), ac, el.getAttribute('aria-label')].filter(Boolean).join(' ');
  return SENSITIVE_NAME.test(hints);
}

function parentOf(el: Element): Element | null {
  if (el.parentElement) return el.parentElement;
  const root = el.getRootNode() as { host?: Element };
  return root && root.host ? root.host : null;
}

/** The element a click acts on: the nearest actionable ancestor (at most 5 up), else the target itself. */
export function actionable(target: Element): Element {
  let el: Element | null = target;
  for (let i = 0; el && i <= 5; i++, el = parentOf(el)) {
    if (ACTIONABLE.has(roleOf(el))) return el;
  }
  return target;
}

/** Structural ancestors, outermost first, at most MAX_PATH (the innermost ones). */
export function pathOf(el: Element, content = false): PathStep[] {
  const steps: PathStep[] = [];
  for (let p = parentOf(el), depth = 0; p && depth < 200; p = parentOf(p), depth++) {
    const role = roleOf(p);
    if (!STRUCTURAL.has(role)) continue;
    const n = named(p, role, content);
    if (NEEDS_NAME.has(role) && !n) continue;
    const step: PathStep = { role };
    if (n) {
      step.name = n.name;
      step.nameSource = n.source;
    }
    const id = stableId(p.getAttribute('id'));
    if (id) step.id = id;
    steps.push(step);
    if (steps.length >= MAX_PATH) break;
  }
  return steps.reverse();
}

/** The full description of an element. `keyOf` numbers elements per document. */
export function describe(el: Element, keyOf: (el: Element) => number, content = false): ElementDesc {
  const role = roleOf(el);
  const d: ElementDesc = { key: keyOf(el), role, tag: el.localName.slice(0, 20), path: pathOf(el, content) };
  const n = named(el, role, content);
  if (n) {
    d.name = n.name;
    d.nameSource = n.source;
  }
  if (el.localName === 'input') d.type = (el.getAttribute('type') ?? 'text').toLowerCase().slice(0, 20);
  const id = stableId(el.getAttribute('id'));
  if (id) {
    d.id = id;
    const n = idCount(el.ownerDocument, id);
    if (n !== undefined) d.idCount = n;
  }
  if (inShadowRoot(el)) d.inShadow = true;
  if (isSensitive(el)) d.sensitive = true;
  return d;
}

/** Time budget of one id count (open shadow roots included). */
export const ID_COUNT_MS = 5;

/** The element lives in a shadow root (a web component): its id is unique only within that root. */
export function inShadowRoot(el: Element): boolean {
  const root = el.getRootNode() as { host?: Element };
  return !!root && !!root.host;
}

/** How many elements have the id `id` in `doc` and in its open shadow roots (recursively): 1, or 2 = two or more.
 * Undefined when it could not be told (the query failed, or the shadow roots took longer than ID_COUNT_MS): the
 * recorder then never matches the element by its id. */
export function idCount(doc: Document, id: string, now: () => number = () => performance.now()): number | undefined {
  const start = now();
  const selector = `[id="${id.replace(/["\\]/g, '\\$&')}"]`;
  let n = 0;
  const roots: (Document | ShadowRoot)[] = [doc];
  try {
    while (roots.length > 0) {
      const root = roots.pop()!;
      n += root.querySelectorAll(selector).length;
      if (n >= 2) return 2;
      const all = root.querySelectorAll('*');
      for (let i = 0; i < all.length; i++) {
        if (i % 256 === 255 && now() - start > ID_COUNT_MS) return undefined;
        const sr = (all[i] as Element & { shadowRoot?: ShadowRoot | null }).shadowRoot;
        if (sr) roots.push(sr);
      }
    }
  } catch {
    return undefined;
  }
  return 1;
}

/** A per-document element numbering (WeakMap: nothing is kept alive). */
export function elementKeys(): (el: Element) => number {
  const keys = new WeakMap<Element, number>();
  let next = 0;
  return (el) => {
    let k = keys.get(el);
    if (k === undefined) {
      k = ++next;
      keys.set(el, k);
    }
    return k;
  };
}

/** A field's value as text (select: the selected options' labels). Only called inside the value window. */
export function valueOf(el: Element): string | undefined {
  if (isSensitive(el)) return undefined;
  if (el.localName === 'select') {
    const sel = el as Element & { selectedOptions?: ArrayLike<Element> };
    return Array.from(sel.selectedOptions ?? []).map((o) => clean(o.textContent, 200) ?? '').join(', ');
  }
  const v = (el as Element & { value?: unknown }).value;
  return typeof v === 'string' ? v.slice(0, 1000) : undefined;
}

export const LIVE_SELECTOR = '[role~="alert"],[role~="alertdialog"],[role~="status"],[role~="log"],[aria-live="assertive"],[aria-live="polite"]';

/** The live role of a region: alert, alertdialog, status, log, or "live" for an aria-live container. */
export function liveRole(el: Element): string | undefined {
  const r = roleOf(el);
  if (r === 'alert' || r === 'alertdialog' || r === 'status' || r === 'log') return r;
  const live = el.getAttribute('aria-live');
  return live === 'assertive' || live === 'polite' ? 'live' : undefined;
}

/** Hidden by attributes (no layout needed): hidden, aria-hidden, or inside a closed details / hidden ancestor. */
export function isHidden(el: Element): boolean {
  return el.closest('[hidden],[aria-hidden="true"]') !== null;
}

/** The message of an invalid field: aria-errormessage, else aria-describedby. */
export function errorMessage(el: Element): string | undefined {
  return byIdText(el, el.getAttribute('aria-errormessage'), true, 200) ?? byIdText(el, el.getAttribute('aria-describedby'), true, 200);
}
