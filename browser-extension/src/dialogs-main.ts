// Main-world script (opt-in, docs/browser.md#js-dialogs-main-world-trade-off): wraps alert / confirm / prompt so
// the isolated content script learns that a dialog opened and how it was answered. This is the only place where the
// probe touches the page's JavaScript environment; it never changes the DOM, and the page's call behaves as before.
// prompt's input is never reported.

(() => {
  const EVENT = 'truestep-record-dialog';
  // injected twice when a page is open both at registration and through executeScript: wrap once
  const marker = Symbol.for('truestep-record.dialogs');
  const flagged = window as unknown as Record<symbol, boolean>;
  if (flagged[marker]) return;
  flagged[marker] = true;
  const w = window as unknown as Record<'alert' | 'confirm' | 'prompt', (...args: unknown[]) => unknown>;
  const fire = (detail: object) => document.dispatchEvent(new CustomEvent(EVENT, { detail: JSON.stringify(detail) }));
  for (const type of ['alert', 'confirm', 'prompt'] as const) {
    const original = w[type];
    if (typeof original !== 'function') continue;
    w[type] = function (this: unknown, ...args: unknown[]) {
      fire({ type, phase: 'open', message: String(args[0] ?? '') });
      const result = original.apply(this, args);
      fire({ type, phase: 'close', result: type === 'alert' ? true : type === 'confirm' ? result === true : result !== null });
      return result;
    };
  }
})();
