// The probe observes; it never acts on a page. This checks the sources for calls that would click, type, focus,
// navigate, submit or change the DOM. dialogs-main.ts (opt-in) wraps window.alert / confirm / prompt and dispatches
// one CustomEvent on document: that is the only allowed exception, and it is checked separately.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';

const src = new URL('../src/', import.meta.url);
const files = readdirSync(src).filter((f) => f.endsWith('.ts'));

const FORBIDDEN: [RegExp, string][] = [
  [/\.click\(/, 'click()'],
  [/\.focus\(/, 'focus()'],
  [/\.blur\(/, 'blur()'],
  [/\.submit\(|requestSubmit/, 'submit'],
  [/\.(innerHTML|outerHTML|textContent|innerText|value|checked|selectedIndex|href|src)\s*=[^=]/, 'property write'],
  [/setAttribute|removeAttribute|toggleAttribute|classList\.|\.style\./, 'attribute / style write'],
  [/appendChild|insertBefore|replaceChild|\.remove\(\)|insertAdjacent|\.append\(|\.prepend\(|\.before\(|\.after\(|replaceWith/, 'DOM insertion'],
  [/execCommand|document\.write/, 'execCommand / document.write'],
  [/location\.(assign|replace|reload)|location\.href\s*=|history\.(push|replace)State|window\.open/, 'navigation'],
  [/eval\(|new Function|import\(\s*['"`]http/, 'remote / dynamic code'],
  [/fetch\(|XMLHttpRequest|WebSocket|sendBeacon/, 'network'],
];

for (const f of files) {
  test(`${f} does not act on the page`, () => {
    let text = readFileSync(new URL(f, src), 'utf8');
    if (f === 'options.ts') return; // the extension's own page: builds its own list
    if (f === 'dialogs-main.ts') text = text.replace("document.dispatchEvent(new CustomEvent(EVENT, { detail: JSON.stringify(detail) }))", '');
    for (const [re, what] of FORBIDDEN) assert.ok(!re.test(text), `${f}: ${what} (${re})`);
    if (f !== 'dialogs-main.ts') assert.ok(!/dispatchEvent/.test(text), `${f}: dispatchEvent`);
  });
}
