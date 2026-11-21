// Runs the content script in jsdom with a fake chrome.runtime and checks what it reports. jsdom marks script-made
// events untrusted, so input events are covered by dom.test.ts; this covers attach / detach, navigation, alerts,
// validation errors and the value window.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';
import type { ContentPolicy, PageEvent } from '../src/protocol.ts';

const dom = new JSDOM(`<!doctype html><html><head><title>受注管理</title></head><body><main>
  <form aria-label="Invoice"><label for="amount">Amount</label><input id="amount" aria-describedby="err-amount">
  <span id="err-amount">Amount must be greater than 0</span></form>
  <div id="slot"></div></main></body></html>`, { url: 'https://orders.example.com/orders/48213/edit?x=1' });

const sent: PageEvent[] = [];
let listener: ((m: unknown) => unknown) | null = null;
let hello: ContentPolicy = { type: 'content-policy', observe: true, values: false, valuesUntil: null, dialogs: false };

const g = globalThis as Record<string, unknown>;
for (const k of ['window', 'document', 'location', 'MutationObserver', 'CustomEvent', 'Node']) g[k] = (dom.window as unknown as Record<string, unknown>)[k];
g.chrome = {
  runtime: {
    sendMessage: (m: { type: string; event?: PageEvent }) => {
      if (m.type === 'content-hello') return Promise.resolve(hello);
      if (m.type === 'event' && m.event) sent.push(m.event);
      return Promise.resolve();
    },
    onMessage: { addListener: (f: (m: unknown) => unknown) => (listener = f) },
  },
};

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));
const d = dom.window.document;

await import('../src/content.ts');
await wait(20);

test('attaching reports the page with a reduced URL (the service worker sets it from the browser)', () => {
  const nav = sent.find((e) => e.verb === 'navigate');
  assert.ok(nav);
  assert.equal(nav!.title, '受注管理');
  assert.equal(nav!.url, undefined); // the content script never sends the URL; the service worker takes the browser's
});

test('an alert appearing is reported as a fact, without text outside the value window', async () => {
  sent.length = 0;
  const alert = d.createElement('div');
  alert.setAttribute('role', 'alert');
  alert.textContent = '請求書を発行できません: 金額が未入力です';
  d.getElementById('slot')!.appendChild(alert);
  await wait(400);
  const a = sent.find((e) => e.verb === 'alert_show');
  assert.ok(a, JSON.stringify(sent));
  assert.equal(a!.role, 'alert');
  assert.equal(a!.text, undefined);
});

test('validation errors: aria-invalid on and off; the message only inside the value window', async () => {
  listener!({ type: 'content-policy', observe: true, values: true, valuesUntil: Date.now() + 60_000, dialogs: false });
  sent.length = 0;
  const input = d.getElementById('amount')!;
  input.setAttribute('aria-invalid', 'true');
  await wait(20);
  input.setAttribute('aria-invalid', 'false');
  await wait(20);
  const changes = sent.filter((e) => e.verb === 'itemstatus_change');
  assert.equal(changes.length, 2);
  assert.equal(changes[0].state, 'invalid');
  assert.equal(changes[0].text, 'Amount must be greater than 0');
  assert.equal(changes[0].el?.name, 'Amount');
  assert.equal(changes[1].state, '');
});

test('a title change is reported once (debounced)', async () => {
  sent.length = 0;
  d.title = '受注 編集';
  d.title = '受注 編集 *';
  await wait(1100);
  const titles = sent.filter((e) => e.verb === 'title_change');
  assert.equal(titles.length, 1);
  assert.equal(titles[0].title, '受注 編集 *');
});

test('a policy that no longer allows the origin detaches every listener', async () => {
  listener!({ type: 'content-policy', observe: false, values: false, valuesUntil: null, dialogs: false });
  sent.length = 0;
  const alert = d.createElement('div');
  alert.setAttribute('role', 'alert');
  alert.textContent = 'later';
  d.getElementById('slot')!.appendChild(alert);
  await wait(400);
  assert.equal(sent.length, 0);
  hello = { ...hello, observe: false };
  dom.window.close();
});
