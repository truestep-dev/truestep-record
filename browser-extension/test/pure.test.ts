import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { reduceUrl, reduceUrlsIn } from '../src/url.ts';
import { allowsHost, matchPatterns, observing, OFF, sanitizePolicy, valuesActive } from '../src/policy.ts';
import { redact } from '../src/redact.ts';
import { Batcher, RateLimiter, TokenBucket } from '../src/flow.ts';
import { prepareEvent, revokedPatterns, senderKind, tabTitleFor } from '../src/relay.ts';
import { clickVerb, cooldownDelay, pageShownAt } from '../src/protocol.ts';

const vectors = JSON.parse(readFileSync(new URL('./vectors/url.json', import.meta.url), 'utf8')) as { in: string; out: string | null }[];

test('URL reduction: shared vectors (the recorder runs the same ones)', () => {
  for (const v of vectors) assert.equal(reduceUrl(v.in), v.out, v.in);
});

const labelVectors = JSON.parse(readFileSync(new URL('./vectors/labels.json', import.meta.url), 'utf8')) as { in: string; out: string }[];

test('label redaction: URLs inside labels are reduced (shared vectors, the recorder runs the same ones)', () => {
  for (const v of labelVectors) assert.equal(redact(v.in), v.out, v.in);
  // idempotent: a recorded label redacted again does not change
  for (const v of labelVectors) assert.equal(redact(v.out), v.out, v.out);
  assert.equal(reduceUrlsIn('no url here'), 'no url here');
});

const fuzz = JSON.parse(readFileSync(new URL('./vectors/label-fuzz.json', import.meta.url), 'utf8')) as { in: string; out: string }[];

test('URLs in labels: the generated corpus (the recorder checks the same outputs), idempotent, fast', () => {
  for (const v of fuzz) {
    const t = performance.now();
    const once = reduceUrlsIn(v.in);
    assert.ok(performance.now() - t < 50, `slow: ${JSON.stringify(v.in)}`);
    assert.equal(once, v.out, JSON.stringify(v.in));
    assert.equal(reduceUrlsIn(once), once, `not idempotent: ${JSON.stringify(v.in)}`);
  }
});

test('URLs in labels: long input is cut before the scan and stays fast', () => {
  const long = ('https://x.example/a b?token=SECRET ' + '@a.b:'.repeat(20) + '𠮷 ').repeat(800).slice(0, 80_000);
  reduceUrlsIn(long); // warm up
  const t = performance.now();
  const r = reduceUrlsIn(long);
  assert.ok(performance.now() - t < 50);
  assert.ok(r.length <= 512);
  assert.ok(!r.includes('SECRET'));
  // never ends inside a surrogate pair
  const astral = 'a'.repeat(511) + '𠮷' + 'b'.repeat(10);
  assert.equal(reduceUrlsIn(astral + '/x?t=1'), 'a'.repeat(511));
});

test('URL reduction is idempotent', () => {
  for (const v of vectors) {
    const once = reduceUrl(v.in);
    if (once !== null) assert.equal(reduceUrl(once), once);
  }
});

test('policy: only well-formed fields, values need an end time', () => {
  const p = sanitizePolicy({ type: 'policy', recorder: true, domains: ['a.example', '*.b.example', '*', 'x y', 3], values: true, dialogs: true, act: 'click' });
  assert.deepEqual(p.domains, ['a.example', '*.b.example']);
  assert.equal(p.values, false);
  assert.equal((p as unknown as Record<string, unknown>).act, undefined);
  assert.deepEqual(sanitizePolicy({ type: 'command' }), OFF);
  assert.deepEqual(sanitizePolicy(null), OFF);
});

test('domain matching mirrors DomainList.cs', () => {
  const p = sanitizePolicy({ type: 'policy', recorder: true, domains: ['orders.example.com', '*.intra.example'] });
  assert.ok(allowsHost(p, 'orders.example.com'));
  assert.ok(allowsHost(p, 'ORDERS.example.com.'));
  assert.ok(!allowsHost(p, 'www.orders.example.com'));
  assert.ok(allowsHost(p, 'intra.example'));
  assert.ok(allowsHost(p, 'a.b.intra.example'));
  assert.ok(!allowsHost(p, 'evilintra.example'));
  assert.ok(!allowsHost(p, null));
  assert.deepEqual(matchPatterns(p.domains), ['*://orders.example.com/*', '*://*.intra.example/*']);
});

test('nothing is observed without a recorder, while paused, or without domains', () => {
  const p = sanitizePolicy({ type: 'policy', recorder: true, domains: ['a.example'] });
  assert.ok(observing(p, false));
  assert.ok(!observing(p, true));
  assert.ok(!observing({ ...p, paused: true }, false));
  assert.ok(!observing({ ...p, recorder: false }, false));
  assert.ok(!observing({ ...p, domains: [] }, false));
});

test('the value window ends by itself', () => {
  const p = sanitizePolicy({ type: 'policy', recorder: true, domains: ['a.example'], values: true, valuesUntil: 1000 });
  assert.ok(valuesActive(p, 999));
  assert.ok(!valuesActive(p, 1000));
});

test('redaction matches the recorder', () => {
  assert.equal(redact('Order 0312345678 for bob@example.com'), 'Order [number] for [email]');
  assert.equal(redact('x'.repeat(250)).length, 201);
});

test('token bucket and rate limiter', () => {
  const b = new TokenBucket(2, 2, 0);
  assert.ok(b.take(0) && b.take(0));
  assert.ok(!b.take(0));
  assert.ok(b.take(500));
  const r = new RateLimiter(0);
  let ok = 0;
  for (let i = 0; i < 100; i++) if (r.allow(1, 0)) ok++;
  assert.equal(ok, 40); // per-tab burst
  assert.equal(r.dropped, 60);
});

test('batcher: the first event after a quiet period goes out at once, bursts are batched', async () => {
  const out: number[][] = [];
  const b = new Batcher<number>((xs) => out.push(xs), 20, 3);
  b.push(1); // leading edge: immediately
  assert.deepEqual(out, [[1]]);
  b.push(2); b.push(3); b.push(4); // within 20 ms: the size limit flushes 2..4
  assert.deepEqual(out, [[1], [2, 3, 4]]);
  b.push(5);
  assert.deepEqual(out, [[1], [2, 3, 4]]); // still within the interval: waits
  await new Promise((r) => setTimeout(r, 50));
  assert.deepEqual(out, [[1], [2, 3, 4], [5]]);
  await new Promise((r) => setTimeout(r, 30));
  b.push(6); // quiet again: immediately
  assert.deepEqual(out.at(-1), [6]);
});

test('the first navigate is dated when the page was shown, not when the script attached', () => {
  const now = 1_000_000;
  assert.equal(pageShownAt(now, 3_600, 120), now - 3_600 + 120); // attached 3.5 s after the page arrived
  assert.equal(pageShownAt(now, 60_000, 120), now);              // a page from before observation: attach time
  assert.equal(pageShownAt(now, 100, 500), now);                 // never in the future
});

test('click verbs follow the press count like the input hook', () => {
  assert.deepEqual([0, 1, 2, 3, 4].map(clickVerb), ['invoke', 'click', 'double_click', 'click', 'double_click']);
});

test('cooldown', () => {
  assert.equal(cooldownDelay(1000, undefined, 500), 0);
  assert.equal(cooldownDelay(1000, 800, 500), 300);
  assert.equal(cooldownDelay(1000, 500, 500), 0);
});

const allowed = sanitizePolicy({ type: 'policy', recorder: true, domains: ['orders.example.com'], values: false });
const sender = { tabId: 7, frameId: 0, url: 'https://orders.example.com/orders/48213?x=1', tabTitle: 'Order 48213456 - bob@example.com' };

test('relay: tab, frame, URL and title come from the browser and are reduced', () => {
  const e = prepareEvent({ verb: 'click', t: 5, doc: 'd1', url: 'https://evil.example/', tab: 99, el: { key: 1, role: 'button', tag: 'button', name: '請求書発行', path: [] } }, sender, allowed, false, 0)!;
  assert.equal(e.url, 'https://orders.example.com/orders/:id');
  assert.equal(e.tab, 7);
  assert.equal(e.title, 'Order [number] - [email]');
  assert.equal(e.el?.name, '請求書発行');
  assert.equal(e.el?.nameSource, 'content'); // no source given: treated as page data
});

test('relay: other origins, unknown verbs and no-recorder are dropped', () => {
  assert.equal(prepareEvent({ verb: 'click', t: 1 }, { ...sender, url: 'https://other.example/' }, allowed, false, 0), null);
  assert.equal(prepareEvent({ verb: 'type_text', t: 1 }, sender, allowed, false, 0), null);
  assert.equal(prepareEvent({ verb: 'click', t: 1 }, sender, OFF, false, 0), null);
  assert.equal(prepareEvent({ verb: 'click', t: 1 }, sender, allowed, true, 0), null);
});

test('relay: page text only inside the value window, never for sensitive fields', () => {
  const raw = { verb: 'value_change', t: 1, el: { key: 1, role: 'textbox', tag: 'input', path: [] }, value: 'ACME', text: 'x' };
  assert.equal(prepareEvent(raw, sender, allowed, false, 0)!.value, undefined);
  const withValues = { ...allowed, values: true, valuesUntil: 10_000 };
  assert.equal(prepareEvent(raw, sender, withValues, false, 0)!.value, 'ACME');
  assert.equal(prepareEvent(raw, sender, withValues, false, 10_000)!.value, undefined); // expired
  const pw = { ...raw, el: { ...raw.el, sensitive: true } };
  assert.equal(prepareEvent(pw, sender, withValues, false, 0)!.value, undefined);
  const dlg = { verb: 'dialog_open', t: 1, dialog: { type: 'confirm', message: 'Delete order?' } };
  assert.equal(prepareEvent(dlg, sender, allowed, false, 0)!.dialog!.message, undefined);
  assert.equal(prepareEvent(dlg, sender, withValues, false, 0)!.dialog!.message, 'Delete order?');
});

test('the options page open in a tab is the extension, not a content script', () => {
  const base = 'chrome-extension://abc/';
  assert.equal(senderKind({ id: 'abc', url: base + 'options.html', tab: { id: 3 } }, 'abc', base), 'extension');
  assert.equal(senderKind({ id: 'abc', url: base + 'options.html' }, 'abc', base), 'extension');
  assert.equal(senderKind({ id: 'abc', url: 'https://orders.example.com/', tab: { id: 3 } }, 'abc', base), 'content');
  assert.equal(senderKind({ id: 'other', url: base, tab: { id: 3 } }, 'abc', base), 'other');
});

test('a frame never gets the title of a tab whose own origin is not allowed', () => {
  assert.equal(tabTitleFor(allowed, { url: 'https://orders.example.com/x', title: 'T' }), 'T');
  assert.equal(tabTitleFor(allowed, { url: 'https://mail.example.net/', title: 'Inbox (3) - bob' }), undefined);
  assert.equal(tabTitleFor(allowed, { title: 'no url: no access' }), undefined);
});

/** Chromium grants an optional host permission only when the requested pattern lies within ONE pattern the manifest
 * lists (`http://*\/*` + `https://*\/*` do not together cover `*://localhost/*`). */
function within(outer: string, inner: string): boolean {
  const p = (s: string) => /^(\*|https?):\/\/([^/]+)(\/.*)$/.exec(s);
  const o = p(outer), i = p(inner);
  if (!o || !i) return false;
  const scheme = o[1] === '*' || o[1] === i[1];
  const host = o[2] === '*' || o[2] === i[2] || (o[2].startsWith('*.') && (i[2] === o[2].slice(2) || i[2].endsWith(o[2].slice(1))));
  const path = o[3] === '/*' || o[3] === i[3];
  return scheme && host && path;
}

test('every host pattern the extension requests lies within one optional_host_permissions pattern', () => {
  const manifest = JSON.parse(readFileSync(new URL('../manifest.json', import.meta.url), 'utf8')) as { optional_host_permissions: string[] };
  const requested = matchPatterns(['localhost', 'orders.example.com', '*.intra.example', 'xn--uor469c.example']);
  for (const r of requested) assert.ok(manifest.optional_host_permissions.some((m) => within(m, r)), `${r} is not within one of ${manifest.optional_host_permissions}`);
  assert.ok(!within('http://*/*', '*://localhost/*')); // the bug this guards against
});

test('host permissions are given back only for domains a recorder dropped', () => {
  assert.deepEqual(revokedPatterns(['*://a.example/*', '*://b.example/*'], ['*://a.example/*'], ['*://a.example/*', '*://b.example/*']), ['*://b.example/*']);
  assert.deepEqual(revokedPatterns(['*://b.example/*'], [], []), []); // not granted: nothing to give back
});
