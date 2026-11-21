// AI chats, the pure parts: the shared classifier vectors, the shared hash vectors (the recorder runs both too), and
// what the service worker lets through.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { classifyPrompt } from '../src/ai/classify.ts';
import { conversationHash, importHashKey, nameHash, normalizePrompt, promptHash } from '../src/ai/hash.ts';
import { adapterFor, ChatPage } from '../src/ai/adapters.ts';
import { OFF, sanitizePolicy, sanitizeKey, type Policy } from '../src/policy.ts';
import { prepareEvent } from '../src/relay.ts';

const kindVectors = JSON.parse(readFileSync(new URL('../../tests/shared/prompt-kind-vectors.json', import.meta.url), 'utf8')) as { text: string; kind: string }[];
const hashVectors = JSON.parse(readFileSync(new URL('./vectors/ai-hash.json', import.meta.url), 'utf8')) as {
  key: string;
  cases: { fn: 'prompt' | 'conversation' | 'name'; text?: string; site?: string; id?: string; name?: string; hash: string }[];
};

test('prompt kinds: shared vectors', () => {
  for (const v of kindVectors) assert.equal(classifyPrompt(v.text), v.kind, v.text);
});

test('keyed hashes: shared vectors (the recorder computes the same)', async () => {
  const key = (await importHashKey(hashVectors.key))!;
  assert.ok(key);
  for (const c of hashVectors.cases) {
    const h = c.fn === 'prompt' ? await promptHash(key, c.text!) : c.fn === 'conversation' ? await conversationHash(key, c.site!, c.id!) : await nameHash(key, c.name!);
    assert.equal(h, c.hash, JSON.stringify(c));
    assert.match(h, /^[0-9a-f]{32}$/);
  }
  assert.equal(normalizePrompt('  a \n\t b　c  '), 'a b c');
});

test('hash keys: base64 of 16–64 bytes only; anything else means no hashes', async () => {
  assert.equal(await importHashKey(null), null);
  assert.equal(await importHashKey(''), null);
  assert.equal(await importHashKey('c2hvcnQ='), null); // 5 bytes
  assert.equal(await importHashKey('not base64!'), null);
  assert.equal(sanitizeKey('c2hvcnQ='), null);
  assert.equal(sanitizeKey(hashVectors.key), hashVectors.key);
  assert.equal(sanitizeKey(42), null);
  assert.equal(sanitizePolicy({ type: 'policy', recorder: true, domains: [] }).hashKey, null);
  assert.equal(sanitizePolicy({ type: 'policy', recorder: true, domains: [], hashKey: hashVectors.key }).hashKey, hashVectors.key);
});

test('adapters: known chat hosts and conversation ids from the URL path', () => {
  const ids: [string, string | null][] = [
    ['https://chatgpt.com/c/6743a1b2-0c4d-8000-9e5f-123456789abc', '6743a1b2-0c4d-8000-9e5f-123456789abc'],
    ['https://chatgpt.com/g/g-abc-helper/c/6743a1b2-0c4d-8000-9e5f-123456789abc', '6743a1b2-0c4d-8000-9e5f-123456789abc'],
    ['https://chat.openai.com/c/6743a1b2-0c4d-8000-9e5f-123456789abc', '6743a1b2-0c4d-8000-9e5f-123456789abc'],
    ['https://chatgpt.com/', null],
    ['https://claude.ai/chat/0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0', '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0'],
    ['https://claude.ai/new', null],
    ['https://gemini.google.com/app/1a2b3c4d5e6f7a8b', '1a2b3c4d5e6f7a8b'],
    ['https://gemini.google.com/u/1/app/1a2b3c4d5e6f7a8b', '1a2b3c4d5e6f7a8b'],
    ['https://gemini.google.com/app', null],
    ['https://copilot.microsoft.com/chats/Xy12AbCdEfGh34Ij', 'Xy12AbCdEfGh34Ij'],
  ];
  for (const [u, id] of ids) {
    const url = new URL(u);
    const a = adapterFor(url.hostname);
    assert.ok(a, u);
    assert.equal(new ChatPage(a!, {} as Document).conversationId(url.pathname), id, u);
  }
  assert.equal(adapterFor('orders.example.com'), null);
  assert.equal(adapterFor('evil-chatgpt.com'), null);
});

const POLICY: Policy = { ...OFF, recorder: true, domains: ['chatgpt.com'], hashKey: hashVectors.key };
const SENDER = { tabId: 3, frameId: 0, url: 'https://chatgpt.com/c/6743a1b2-0c4d-8000-9e5f-123456789abc', tabTitle: 'ChatGPT' };
const H = '0123456789abcdef0123456789abcdef';
const prompt = (ai: unknown) => ({ verb: 'ai_prompt', t: 1000, doc: 'd1', ai });

test('relay: AI facts from known fields only; a copy needs them', () => {
  const e = prepareEvent(prompt({
    turn: 3, kind: 'ocr', conv: H, hash: H, text: '読み取って', name: '請求書.png',
    attachments: [{ kind: 'image', nameHash: H, size: 10, mtime: 1764547200000, name: '請求書.png' }, { kind: 'exe' }, 'x'],
  }), SENDER, POLICY, false, 2000)!;
  assert.deepEqual(e.ai, { turn: 3, kind: 'ocr', conv: H, hash: H, attachments: [{ kind: 'image', nameHash: H, size: 10, mtime: 1764547200000 }] });
  assert.ok(!JSON.stringify(e).includes('請求書'));
  assert.equal(prepareEvent(prompt({ turn: 0 }), SENDER, POLICY, false, 2000), null);
  assert.equal(prepareEvent({ verb: 'copy', t: 1000, doc: 'd1' }, SENDER, POLICY, false, 2000), null);
  assert.equal(prepareEvent(prompt({ turn: 1, kind: 'rm -rf' }), SENDER, POLICY, false, 2000)!.ai?.kind, 'other');
});

test('relay: the prompt text only inside the value window', () => {
  const inWindow = { ...POLICY, values: true, valuesUntil: 5000 };
  assert.equal(prepareEvent(prompt({ turn: 1, text: 'secret prompt' }), SENDER, inWindow, false, 2000)!.ai?.text, 'secret prompt');
  assert.equal(prepareEvent(prompt({ turn: 1, text: 'secret prompt' }), SENDER, inWindow, false, 6000)!.ai?.text, undefined);
  assert.equal(prepareEvent(prompt({ turn: 1, text: 'secret prompt' }), SENDER, POLICY, false, 2000)!.ai?.text, undefined);
});

test('relay: without a hash key in the policy no hash passes (never an unkeyed hash)', () => {
  const e = prepareEvent(prompt({ turn: 1, conv: H, hash: H, attachments: [{ kind: 'file', nameHash: H }] }), SENDER, { ...POLICY, hashKey: null }, false, 2000)!;
  assert.deepEqual(e.ai, { turn: 1, attachments: [{ kind: 'file' }] });
  // a malformed hash is dropped even with a key
  assert.equal(prepareEvent(prompt({ turn: 1, hash: 'ABC' }), SENDER, POLICY, false, 2000)!.ai?.hash, undefined);
});

test('relay: AI facts only from allowed origins, like every event', () => {
  assert.equal(prepareEvent(prompt({ turn: 1 }), { ...SENDER, url: 'https://claude.ai/chat/x' }, POLICY, false, 2000), null);
});
