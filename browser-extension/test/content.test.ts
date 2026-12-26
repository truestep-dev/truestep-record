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
let hello: ContentPolicy = { type: 'content-policy', observe: true, values: false, valuesUntil: null, dialogs: false, hashKey: null };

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
  hello = { type: 'content-policy', observe: true, values: true, valuesUntil: Date.now() + 60_000, dialogs: true, hashKey: null };
  listener!({ type: 'policy-changed' });
  await wait(10);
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

test('a live region reports at most once per 500 ms', async () => {
  sent.length = 0;
  const region = d.createElement('div');
  region.setAttribute('aria-live', 'polite');
  region.textContent = 'saved';
  d.getElementById('slot')!.appendChild(region);
  await wait(50);
  region.textContent = 'saved again';
  await wait(50);
  region.textContent = 'and again';
  await wait(350);
  assert.equal(sent.filter((e) => e.verb === 'alert_show').length, 1);
  region.textContent = 'later news';
  await wait(700);
  const alerts = sent.filter((e) => e.verb === 'alert_show');
  assert.equal(alerts.length, 2);
  assert.equal(alerts[1].text, 'later news'); // value window is on in this test
});

test('a region shown by un-hiding its wrapper is reported', async () => {
  sent.length = 0;
  const wrapper = d.createElement('div');
  wrapper.setAttribute('hidden', '');
  const region = d.createElement('div');
  region.setAttribute('role', 'alert');
  region.textContent = '入力内容を確認してください';
  wrapper.appendChild(region);
  d.getElementById('slot')!.appendChild(wrapper);
  await wait(400);
  assert.equal(sent.filter((e) => e.verb === 'alert_show').length, 0); // hidden: no news
  wrapper.removeAttribute('hidden');
  await wait(400);
  assert.equal(sent.filter((e) => e.verb === 'alert_show').length, 1);
});

test('JS dialog notifications are throttled (the page can forge them)', async () => {
  sent.length = 0;
  const fire = (detail: object) => d.dispatchEvent(new dom.window.CustomEvent('truestep-record-dialog', { detail: JSON.stringify(detail) }));
  for (let i = 0; i < 5; i++) {
    fire({ type: 'confirm', phase: 'open', message: 'Delete?' });
    fire({ type: 'confirm', phase: 'close', result: false });
  }
  await wait(10);
  assert.deepEqual(sent.map((e) => e.verb), ['dialog_open', 'dialog_close']);
  assert.equal(sent[0].dialog?.message, 'Delete?');
  fire({ type: 'nonsense', phase: 'open' });
  assert.equal(sent.length, 2);
});

test('a policy that no longer allows the origin detaches every listener', async () => {
  hello = { ...hello, observe: false };
  listener!({ type: 'policy-changed' });
  await wait(10);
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
