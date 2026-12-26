// Content script: observes an allowed page and reports facts to the service worker. It only listens and reads:
// no clicks, no typing, no focus changes, no DOM modification (test/no-actions.test.ts checks the sources).

import type { ContentPolicy, PageEvent, Verb } from './protocol.ts';
import { clickVerb, cooldownDelay, DIALOG_EVENT, pageShownAt } from './protocol.ts';
import { actionable, describe, elementKeys, errorMessage, isHidden, isSensitive, LIVE_SELECTOR, liveRole, valueOf } from './describe.ts';
import { clean } from './redact.ts';
import { clickFacts } from './replay.ts';
import { reduceUrl } from './url.ts';
import { adapterFor } from './ai/adapters.ts';
import { importHashKey } from './ai/hash.ts';
import { AiObserver, type AiHealth } from './ai/observer.ts';

declare global {
  // eslint-disable-next-line no-var
  var __truestepRecordProbe: boolean | undefined; // isolated world: invisible to the page
}

(() => {
  if (globalThis.__truestepRecordProbe) return; // injected again (registration + executeScript)
  globalThis.__truestepRecordProbe = true;

  const doc = Math.random().toString(36).slice(2, 10);
  const keyOf = elementKeys();
  let policy: ContentPolicy = { type: 'content-policy', observe: false, values: false, valuesUntil: null, dialogs: false, hashKey: null };
  let attached = false;
  let lastUrl: string | null = null;
  let lastFocus = 0;
  let lastDown: { el: EventTarget | null; t: number } = { el: null, t: 0 };
  const liveTimers = new Map<Element, ReturnType<typeof setTimeout>>();
  const liveLast = new WeakMap<Element, number>();
  /** A live region was seen on this page: only then are text changes (characterData) observed at all. */
  let liveKnown = false;
  const invalid = new WeakMap<Element, boolean>();
  let titleTimer: ReturnType<typeof setTimeout> | null = null;
  const dialogLast = { open: 0, close: 0 };

  const values = () => policy.values && policy.valuesUntil !== null && Date.now() < policy.valuesUntil;
  /** Element names use page text only inside the value window. */
  const desc = (x: Element) => describe(x, keyOf, values());

  /** Wall-clock time of a DOM event (not performance.timeOrigin, which drifts in long-lived tabs). */
  const stamp = (e: Event) => Date.now() - (performance.now() - e.timeStamp);

  function send(verb: Verb, t: number, extra: Partial<PageEvent> = {}): void {
    if (!attached) return;
    const event: PageEvent = { verb, t, doc, ...extra };
    try {
      chrome.runtime.sendMessage({ type: 'event', event }).catch(() => {});
    } catch {
      detach(); // the extension was reloaded or removed: this copy is orphaned
    }
  }

  // --- AI chats (src/ai/): only on a known chat site, only in the top frame, only while the page is observed ---

  let hashKey: CryptoKey | null = null;
  const adapter = window.top === window ? adapterFor(location.hostname) : null;
  const ai = adapter
    ? new AiObserver(adapter, document, {
        send,
        values,
        describe: desc,
        key: () => hashKey,
        health: (state: AiHealth) => {
          try {
            chrome.runtime.sendMessage({ type: 'ai-health', state }).catch(() => {});
          } catch {
            // orphaned copy
          }
        },
        now: () => Date.now(),
      })
    : null;

  /** The hash key comes with the policy (only on an AI chat page's top frame): it is imported as a non-extractable
   * CryptoKey right away and the base64 text is not kept anywhere in the page. */
  async function useKey(text: string | null): Promise<void> {
    hashKey = await importHashKey(text);
  }

  const el = (target: EventTarget | null): Element | null =>
    target && (target as Node).nodeType === 1 ? (target as Element) : null;

  // --- listeners (capture phase, passive) ---

  function onPointerDown(e: PointerEvent): void {
    if (e.isTrusted) lastDown = { el: e.target, t: stamp(e) };
  }

  function onClick(e: MouseEvent): void {
    const target = el(e.target);
    if (!e.isTrusted || !target) return;
    const a = actionable(target);
    const verb = clickVerb(e.detail);
    if (verb === 'invoke') {
      send('invoke', stamp(e), { el: desc(a) }); // Enter / Space on a control
      return;
    }
    const down = lastDown.el === e.target && stamp(e) - lastDown.t < 2000 ? lastDown.t : stamp(e);
    send(verb, down, { el: desc(a), ...clickFacts(a, values()) }); // replay facts: counts and states only
  }

  function onSubmit(e: Event): void {
    const form = el(e.target);
    if (e.isTrusted && form) send('submit', stamp(e), { el: desc(form) });
  }

  function onChange(e: Event): void {
    const target = el(e.target);
    if (!e.isTrusted || !target) return;
    const type = (target.getAttribute('type') ?? '').toLowerCase();
    if (target.localName === 'input' && (type === 'checkbox' || type === 'radio')) {
      const checked = (target as Element & { checked?: boolean }).checked === true;
      send('toggle_change', stamp(e), { el: desc(target), state: checked ? 'on' : 'off' });
      return;
    }
    if (!['input', 'select', 'textarea'].includes(target.localName)) return;
    const extra: Partial<PageEvent> = { el: desc(target) };
    if (values() && !isSensitive(target)) {
      const v = valueOf(target);
      if (v !== undefined) Object.assign(extra, { value: v });
    }
    send('value_change', stamp(e), extra);
  }

  function onFocusIn(e: FocusEvent): void {
    const target = el(e.target);
    if (!e.isTrusted || !target || target === document.body || target === document.documentElement) return;
    const t = stamp(e);
    if (t - lastFocus < 250) return;
    lastFocus = t;
    send('focus', t, { el: desc(target) });
  }

  function checkUrl(at: number = Date.now()): void {
    const u = reduceUrl(location.href);
    if (u !== null && u !== lastUrl) {
      lastUrl = u;
      send('navigate', at, { title: clean(document.title, 300) });
    }
    ai?.urlChanged();
  }

  /** The first navigate: when the page was shown, not when this script attached. */
  function firstNavigate(): void {
    const nav = performance.getEntriesByType?.('navigation')[0] as PerformanceNavigationTiming | undefined;
    checkUrl(pageShownAt(Date.now(), performance.now(), nav?.responseEnd));
  }

  const onUrlChange = () => checkUrl();

  function onPageShow(e: PageTransitionEvent): void {
    if (e.persisted) {
      lastUrl = null; // back / forward cache: a page shown again
      checkUrl(stamp(e));
    }
  }

  // --- alerts, live regions, validation errors, title ---

  function knowLive(): void {
    if (liveKnown) return;
    liveKnown = true;
    if (attached) observe(); // now also text changes
  }

  /** At most one alert_show per region per 500 ms; the text is read once it settled (300 ms). */
  function reportLive(region: Element): void {
    knowLive();
    if (liveTimers.has(region)) return;
    const wait = Math.max(300, cooldownDelay(Date.now(), liveLast.get(region), 500));
    liveTimers.set(region, setTimeout(() => {
      liveTimers.delete(region);
      if (!attached || !region.isConnected || isHidden(region)) return;
      const text = clean(region.textContent, 1000);
      if (!text) return; // an empty (cleared) region is no news
      liveLast.set(region, Date.now());
      const extra: Partial<PageEvent> = { el: desc(region), role: liveRole(region) ?? 'alert' };
      if (values()) extra.text = text;
      send('alert_show', Date.now(), extra);
    }, wait));
  }

  function scanLive(root: Element): void {
    if (liveRole(root)) reportLive(root);
    else {
      const inner = root.querySelectorAll(LIVE_SELECTOR);
      for (let i = 0; i < inner.length && i < 5; i++) reportLive(inner[i]);
    }
  }

  function reportInvalid(field: Element): void {
    const now = field.getAttribute('aria-invalid');
    const isInvalid = now !== null && now !== 'false';
    if ((invalid.get(field) ?? false) === isInvalid) return;
    invalid.set(field, isInvalid);
    const extra: Partial<PageEvent> = { el: desc(field), state: isInvalid ? 'invalid' : '' };
    if (isInvalid && values()) {
      const msg = errorMessage(field);
      if (msg) extra.text = msg;
    }
    send('itemstatus_change', Date.now(), extra);
  }

  function scanAdded(node: Element): void {
    scanLive(node);
    if (node.matches('[aria-invalid]')) reportInvalid(node);
    const fields = node.querySelectorAll('[aria-invalid]');
    for (let i = 0; i < fields.length && i < 10; i++) reportInvalid(fields[i]);
  }

  function onMutations(records: MutationRecord[]): void {
    for (const r of records) {
      const target = r.target.nodeType === 1 ? (r.target as Element) : r.target.parentElement;
      if (!target) continue;
      if (target.localName === 'title' || target.closest('title')) {
        if (titleTimer === null) titleTimer = setTimeout(() => {
          titleTimer = null;
          send('title_change', Date.now(), { title: clean(document.title, 300) });
        }, 1000);
        continue;
      }
      if (r.type === 'attributes') {
        if (r.attributeName === 'aria-invalid') reportInvalid(target);
        else if (r.attributeName === 'hidden' || r.attributeName === 'aria-hidden') {
          // a wrapper un-hidden: the regions inside it appear
          if (!isHidden(target)) scanLive(target);
        } else if (liveRole(target) && !isHidden(target)) reportLive(target);
        continue;
      }
      if (r.type === 'childList') for (const n of Array.from(r.addedNodes)) if (n.nodeType === 1) scanAdded(n as Element);
      if (!liveKnown) continue; // cheap pre-filter: no live region on this page, no closest() per mutation
      const region = target.closest(LIVE_SELECTOR);
      if (region) reportLive(region);
    }
  }

  const observer = new MutationObserver(onMutations);

  /** Text changes (characterData) are observed only once a live region is known. */
  function observe(): void {
    observer.observe(document.documentElement, {
      subtree: true, childList: true, characterData: liveKnown, attributes: true,
      attributeFilter: ['role', 'aria-invalid', 'aria-live', 'hidden', 'aria-hidden'],
    });
  }

  function onDialog(e: Event): void {
    if (!policy.dialogs) return;
    const now = Date.now();
    let d: { type?: unknown; phase?: unknown; message?: unknown; result?: unknown };
    try {
      d = JSON.parse(String((e as CustomEvent).detail));
    } catch {
      return;
    }
    if (d.type !== 'alert' && d.type !== 'confirm' && d.type !== 'prompt') return;
    // at most one open and one close per 500 ms: the page can forge these notifications
    if (d.phase === 'open') {
      if (cooldownDelay(now, dialogLast.open, 500) > 0) return;
      dialogLast.open = now;
      const dialog: PageEvent['dialog'] = { type: d.type };
      if (values() && typeof d.message === 'string') dialog.message = d.message.slice(0, 1000);
      send('dialog_open', now, { dialog });
    } else if (d.phase === 'close') {
      if (cooldownDelay(now, dialogLast.close, 500) > 0) return;
      dialogLast.close = now;
      send('dialog_close', now, { dialog: { type: d.type, result: d.result === true } });
    }
  }

  // --- attach / detach ---

  const opts = { capture: true, passive: true } as const;

  function attach(): void {
    if (attached) return;
    attached = true;
    document.addEventListener('pointerdown', onPointerDown, opts);
    document.addEventListener('click', onClick, opts);
    document.addEventListener('submit', onSubmit, opts);
    document.addEventListener('change', onChange, opts);
    document.addEventListener('focusin', onFocusIn, opts);
    document.addEventListener(DIALOG_EVENT, onDialog, opts);
    window.addEventListener('pageshow', onPageShow, opts);
    window.addEventListener('popstate', onUrlChange, opts);
    window.addEventListener('hashchange', onUrlChange, opts);
    (globalThis as { navigation?: EventTarget }).navigation?.addEventListener('navigatesuccess', onUrlChange);
    if (document.querySelector(LIVE_SELECTOR)) liveKnown = true;
    observe();
    lastUrl = null;
    firstNavigate();
    for (const f of Array.from(document.querySelectorAll('[aria-invalid]')).slice(0, 10)) invalid.set(f, f.getAttribute('aria-invalid') !== 'false');
    ai?.attach();
  }

  function detach(): void {
    if (!attached) return;
    attached = false;
    document.removeEventListener('pointerdown', onPointerDown, opts);
    document.removeEventListener('click', onClick, opts);
    document.removeEventListener('submit', onSubmit, opts);
    document.removeEventListener('change', onChange, opts);
    document.removeEventListener('focusin', onFocusIn, opts);
    document.removeEventListener(DIALOG_EVENT, onDialog, opts);
    window.removeEventListener('pageshow', onPageShow, opts);
    window.removeEventListener('popstate', onUrlChange, opts);
    window.removeEventListener('hashchange', onUrlChange, opts);
    (globalThis as { navigation?: EventTarget }).navigation?.removeEventListener('navigatesuccess', onUrlChange);
    observer.disconnect();
    for (const t of liveTimers.values()) clearTimeout(t);
    liveTimers.clear();
    ai?.detach();
  }

  function apply(p: unknown): void {
    if (typeof p !== 'object' || p === null || (p as ContentPolicy).type !== 'content-policy') return;
    const c = p as ContentPolicy;
    policy = {
      type: 'content-policy',
      observe: c.observe === true,
      values: c.values === true,
      valuesUntil: typeof c.valuesUntil === 'number' ? c.valuesUntil : null,
      dialogs: c.dialogs === true,
      hashKey: null, // never kept as text: imported below
    };
    const keyText = typeof c.hashKey === 'string' ? c.hashKey : null;
    if (policy.observe) void useKey(keyText).then(() => { if (policy.observe) attach(); });
    else {
      detach();
      void useKey(null);
    }
  }


  /** Asks the service worker what this frame may do (it decides by this frame's own URL). */
  function hello(): void {
    chrome.runtime.sendMessage({ type: 'content-hello' }).then(apply, () => {});
  }

  chrome.runtime.onMessage.addListener((m: unknown) => {
    if (typeof m === 'object' && m !== null && (m as { type?: unknown }).type === 'policy-changed') hello();
    return false;
  });

  // a prerendered page is not shown yet: observe it only once it is activated
  const d = document as Document & { prerendering?: boolean };
  if (d.prerendering) d.addEventListener('prerenderingchange', hello, { once: true });
  else hello();
})();
