// Replay facts of a click (src/replay.ts): uniqueness counted with describe()'s rules, the target's state, and the
// service worker's validation of both.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';
import { isDisabled, isOffscreen, patternsOf, targetOf, uniquenessOf, MAX_SCAN } from '../src/replay.ts';
import { targetState, uniqueness } from '../src/relay.ts';
import { describe, elementKeys, idCount } from '../src/describe.ts';

const page = `<!doctype html><html><body><main>
  <form aria-label="Invoice" id="invoiceForm">
    <button type="submit" id="issue">請求書発行</button>
    <input id="amount" aria-label="Amount" readonly>
    <fieldset disabled><legend>Shipping</legend><button id="ship">Ship</button></fieldset>
    <div role="button" aria-disabled="true" id="later">Later</div>
  </form>
  <table aria-label="Lines">
    <tr><td>A-1</td><td><button>削除</button></td></tr>
    <tr><td>A-2</td><td><button>削除</button></td></tr>
  </table>
  <a href="/a" id="link1">Customer Sato</a>
  <button id="dup">Copy</button><button id="dup">Copy</button>
  <section hidden><button id="hiddenBtn">Hidden</button></section>
  <select id="pick"><option>a</option></select>
  <input type="checkbox" id="agree" aria-label="Agree">
  <button id="far">Below the fold</button>
</main></body></html>`;

const dom = new JSDOM(page);
const d = dom.window.document;
// jsdom has no layout: a laid-out box inside the viewport, except for the off-screen fixture
dom.window.HTMLElement.prototype.getBoundingClientRect = function (this: HTMLElement) {
  const r = this.id === 'far' ? { top: 5000, left: 10, width: 80, height: 20 } : { top: 10, left: 10, width: 80, height: 20 };
  return { ...r, x: r.left, y: r.top, right: r.left + r.width, bottom: r.top + r.height, toJSON: () => r } as DOMRect;
};
const $ = (s: string) => d.querySelector(s)!;

test('a button with a stable id is unique by id, name and path', () => {
  assert.deepEqual(uniquenessOf($('#issue')), { automationId: 1, name: 1, path: 1 });
});

test('repeated row buttons share name and path: 2 means two or more', () => {
  const [first] = Array.from(d.querySelectorAll('table button'));
  assert.deepEqual(uniquenessOf(first), { name: 2, path: 2 }); // no id: no automationId count
});

test('a duplicated id is not unique', () => {
  const u = uniquenessOf($('#dup'))!;
  assert.equal(u.automationId, 2);
  assert.equal(u.name, 2);
});

test('names follow describe(): a link is unnamed outside the value window, named inside', () => {
  assert.deepEqual(uniquenessOf($('#link1')), { automationId: 1, path: 1 });
  assert.deepEqual(uniquenessOf($('#link1'), true), { automationId: 1, name: 1, path: 1 });
});

test('a page too large to count cheaply gets no uniqueness', () => {
  const big = new JSDOM(`<body>${Array.from({ length: MAX_SCAN + 1 }, (_, i) => `<button>b${i}</button>`).join('')}</body>`).window.document;
  assert.equal(uniquenessOf(big.querySelector('button')!, false, () => 0), undefined); // by count
  let t = 0;
  assert.equal(uniquenessOf(big.querySelector("button")!, false, () => (t += 30)), undefined); // by time (the first check, after 100 elements)
  assert.ok(t <= 60);
});

test('the time budget covers elements of other roles too', () => {
  const many = new JSDOM(`<body><button>only</button>${'<span>x</span>'.repeat(600)}</body>`).window.document;
  let t = 0;
  assert.equal(uniquenessOf(many.querySelector('button')!, false, () => (t += 30)), undefined);
  assert.deepEqual(uniquenessOf(many.querySelector('button')!, false, () => 0), { name: 1, path: 1 });
});

test('target: disabled (also by a disabled fieldset or aria-disabled), read-only, patterns by role', () => {
  assert.equal(isDisabled($('#ship')), true);
  assert.equal(isDisabled($('#later')), true);
  assert.equal(isDisabled($('#issue')), false);
  assert.deepEqual(targetOf($('#issue')), { enabled: true, offscreen: false, patterns: ['Invoke'] });
  assert.deepEqual(targetOf($('#amount')), { enabled: true, offscreen: false, patterns: ['Value'], readOnly: true });
  assert.deepEqual(patternsOf($('#pick'), 'combobox'), ['Value', 'ExpandCollapse']);
  assert.deepEqual(patternsOf($('#agree'), 'checkbox'), ['Toggle']);
  assert.equal(isOffscreen($('#hiddenBtn')), true);
  assert.equal(isOffscreen($('#far')), true);
});

test('the service worker passes counts 0..2 and known patterns only', () => {
  assert.deepEqual(uniqueness({ automationId: 1, name: 7, path: -1, extra: 'x' }), { automationId: 1, name: 2 });
  assert.equal(uniqueness({ name: 'Sato' }), undefined);
  assert.deepEqual(targetState({ enabled: false, offscreen: true, patterns: ['Invoke', 'Click', 3], readOnly: 'no' }),
    { enabled: false, offscreen: true, patterns: ['Invoke'] });
  assert.equal(targetState({ enabled: true }), undefined);
});

test('every description with an id says whether the id is unique in the document', () => {
  const keys = elementKeys();
  assert.equal(describe($('#issue'), keys).idCount, 1);
  assert.equal(describe($('#dup'), keys).idCount, 2);
  assert.equal(describe(d.querySelector('table button')!, keys).idCount, undefined); // no id
  assert.equal(idCount(d, 'a"b'), 1); // quotes in an id do not break the query
});

test('id counts include open shadow roots, and an element inside one says so', () => {
  const doc = new JSDOM('<body><button id="x">a</button><div id="host"></div></body>').window.document;
  const host = doc.getElementById('host')!;
  const root = host.attachShadow({ mode: 'open' });
  root.innerHTML = '<button id="x">b</button><button id="y">c</button>';
  assert.equal(idCount(doc, 'x'), 2);
  assert.equal(idCount(doc, 'y'), 1);
  const keys = elementKeys();
  assert.equal(describe(root.getElementById('y')!, keys).inShadow, true);
  assert.equal(describe(doc.getElementById('x')!, keys).inShadow, undefined);
  // a failing query or an exhausted budget: no count (the recorder then never matches by id)
  const broken = { querySelectorAll: () => { throw new Error('bad selector'); } } as unknown as Document;
  assert.equal(idCount(broken, 'x'), undefined);
  const many = new JSDOM(`<body>${'<span></span>'.repeat(600)}</body>`).window.document;
  let t = 0;
  assert.equal(idCount(many, 'x', () => (t += 10)), undefined);
});
