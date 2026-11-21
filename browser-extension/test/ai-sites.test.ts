// The AI-chat observer on minimal DOM snapshots of each site (test/fixtures/*.html, written to mimic the sites'
// structure — they drift from the real sites, which need checking by hand: docs/browser.md#ai-chats). jsdom marks
// script-made events untrusted, so the observer's trust check is replaced here; everything else is the real code.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { JSDOM } from 'jsdom';
import { adapterFor } from '../src/ai/adapters.ts';
import { importHashKey, conversationHash, promptHash, nameHash } from '../src/ai/hash.ts';
import { AiObserver, type AiHealth, type AiTimings } from '../src/ai/observer.ts';
import { describe, elementKeys } from '../src/describe.ts';
import type { PageEvent, Verb } from '../src/protocol.ts';

const KEY = 'qrvM3e7/ABEiM0RVZneImaq7zN3u/wARIjNEVWZ3iJk=';
const FAST: AiTimings = { answerQuiet: 80, answerMax: 3000, promptWait: 400, sendDebounce: 50, copyDedup: 200, settle: 50 };
const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));

interface Site {
  file: string;
  url: string;
  /** What the site does after a send: shows the user's message, clears the composer, starts streaming. */
  showUser(d: Document, text: string): void;
  /** Adds the (empty) answer element and marks streaming. */
  startAnswer(d: Document): Element;
  /** Ends streaming. */
  endAnswer(d: Document, answer: Element): void;
  setComposer(d: Document, text: string): void;
  clearComposer(d: Document): void;
}

const el = (d: Document, html: string): Element => {
  const t = d.createElement('template');
  t.innerHTML = html.trim();
  return t.content.firstElementChild!;
};

const editable = {
  set: (sel: string) => (d: Document, text: string) => (d.querySelector(sel)!.textContent = text),
  clear: (sel: string) => (d: Document) => (d.querySelector(sel)!.textContent = ''),
};

const SITES: Record<string, Site> = {
  chatgpt: {
    file: 'chatgpt.html',
    url: 'https://chatgpt.com/c/6743a1b2-0c4d-8000-9e5f-123456789abc',
    setComposer: editable.set('#prompt-textarea'),
    clearComposer: editable.clear('#prompt-textarea'),
    showUser(d, text) {
      d.getElementById('thread')!.append(el(d, `<article data-testid="conversation-turn-3"><div data-message-author-role="user"><div>${text}</div></div></article>`));
      d.querySelector('[data-testid="send-button"]')!.replaceWith(el(d, '<button data-testid="stop-button" aria-label="Stop streaming">■</button>'));
    },
    startAnswer(d) {
      const turn = el(d, '<article data-testid="conversation-turn-4"><div data-message-author-role="assistant"><div class="markdown"></div></div><div class="actions"><button data-testid="copy-turn-action-button" aria-label="Copy">⧉</button></div></article>');
      d.getElementById('thread')!.append(turn);
      return turn.querySelector('.markdown')!;
    },
    endAnswer(d) {
      d.querySelector('[data-testid="stop-button"]')!.replaceWith(el(d, '<button data-testid="send-button" aria-label="Send prompt">↑</button>'));
    },
  },
  claude: {
    file: 'claude.html',
    url: 'https://claude.ai/chat/0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0',
    setComposer: editable.set('[data-testid="chat-input"] [contenteditable]'),
    clearComposer: editable.clear('[data-testid="chat-input"] [contenteditable]'),
    showUser(d, text) {
      d.getElementById('thread')!.append(el(d, `<div data-test-render-count="1"><div data-testid="user-message"><p>${text}</p></div></div>`));
    },
    startAnswer(d) {
      const turn = el(d, '<div data-test-render-count="1"><div data-is-streaming="true"><div class="font-claude-response"></div><div role="group"><button data-testid="action-bar-copy" aria-label="Copy">⧉</button></div></div></div>');
      d.getElementById('thread')!.append(turn);
      return turn.querySelector('.font-claude-response')!;
    },
    endAnswer(_d, answer) {
      answer.closest('[data-is-streaming]')!.setAttribute('data-is-streaming', 'false');
    },
  },
  gemini: {
    file: 'gemini.html',
    url: 'https://gemini.google.com/app/1a2b3c4d5e6f7a8b',
    setComposer: editable.set('.ql-editor'),
    clearComposer: editable.clear('.ql-editor'),
    showUser(d, text) {
      d.getElementById('chat-history')!.append(el(d, `<div class="conversation-container"><user-query><div class="query-text"><p>${text}</p></div></user-query></div>`));
      const b = d.querySelector('.send-button')!;
      b.classList.add('stop');
      b.setAttribute('aria-label', 'Stop response');
    },
    startAnswer(d) {
      const containers = d.querySelectorAll('.conversation-container');
      const r = el(d, '<model-response><message-content><div class="markdown"></div></message-content><div class="response-footer"><copy-button><button aria-label="Copy">⧉</button></copy-button></div></model-response>');
      containers[containers.length - 1].append(r);
      return r.querySelector('.markdown')!;
    },
    endAnswer(d) {
      const b = d.querySelector('.send-button')!;
      b.classList.remove('stop');
      b.setAttribute('aria-label', 'Send message');
    },
  },
  copilot: {
    file: 'copilot.html',
    url: 'https://copilot.microsoft.com/chats/Xy12AbCdEfGh34Ij',
    setComposer: (d, text) => ((d.getElementById('userInput') as HTMLTextAreaElement).value = text),
    clearComposer: (d) => ((d.getElementById('userInput') as HTMLTextAreaElement).value = ''),
    showUser(d, text) {
      d.getElementById('thread')!.append(el(d, `<div data-content="user-message"><div>${text}</div></div>`));
      d.querySelector('[data-testid="submit-button"]')!.replaceWith(el(d, '<button data-testid="stop-button" aria-label="Interrupt message">■</button>'));
    },
    startAnswer(d) {
      const m = el(d, '<div data-content="ai-message"><div><p></p></div><div><button data-testid="copy-message-button" aria-label="Copy">⧉</button></div></div>');
      d.getElementById('thread')!.append(m);
      return m.querySelector('p')!;
    },
    endAnswer(d) {
      d.querySelector('[data-testid="stop-button"]')!.replaceWith(el(d, '<button data-testid="submit-button" aria-label="Submit message">↑</button>'));
    },
  },
};

interface Harness {
  dom: JSDOM;
  d: Document;
  sent: { verb: Verb; t: number; extra: Partial<PageEvent> }[];
  health: AiHealth[];
  ai: AiObserver;
  values: { on: boolean };
}

async function open(html: string, url: string, keyed = true): Promise<Harness> {
  const dom = new JSDOM(html, { url });
  const g = globalThis as Record<string, unknown>;
  g.MutationObserver = dom.window.MutationObserver; // captured by the observer's constructor
  const d = dom.window.document;
  const adapter = adapterFor(new URL(url).hostname);
  assert.ok(adapter, url);
  const key = keyed ? await importHashKey(KEY) : null;
  const keyOf = elementKeys();
  const h: Harness = { dom, d, sent: [], health: [], ai: null as unknown as AiObserver, values: { on: false } };
  h.ai = new AiObserver(adapter!, d, {
    send: (verb, t, extra) => h.sent.push({ verb, t, extra }),
    values: () => h.values.on,
    describe: (x) => describe(x, keyOf, h.values.on),
    key: () => key,
    health: (s) => h.health.push(s),
    now: () => Date.now(),
    trusted: () => true,
  }, FAST);
  h.ai.attach();
  return h;
}

const fixture = (f: string) => readFileSync(new URL(`./fixtures/${f}`, import.meta.url), 'utf8');

function press(h: Harness, target: Element, init: Record<string, unknown> = {}): void {
  target.dispatchEvent(new h.dom.window.KeyboardEvent('keydown', { key: 'Enter', bubbles: true, ...init }));
}

function click(h: Harness, target: Element): void {
  target.dispatchEvent(new h.dom.window.MouseEvent('click', { bubbles: true, detail: 1 }));
}

function fileEvent(h: Harness, type: string, target: Element, prop: string, files: File[]): void {
  const e = new h.dom.window.Event(type, { bubbles: true });
  Object.defineProperty(prop === 'files' ? target : e, prop, { value: prop === 'files' ? files : { files } });
  target.dispatchEvent(e);
}

const composerOf = (h: Harness) => h.d.querySelector('#prompt-textarea, [data-testid="chat-input"] [contenteditable], .ql-editor, #userInput')!;

const SITE_USER: Record<string, string> = {
  chatgpt: '[data-message-author-role="user"]',
  claude: '[data-testid="user-message"]',
  gemini: 'user-query',
  copilot: '[data-content="user-message"]',
};

for (const [name, site] of Object.entries(SITES)) {
  test(`${name}: a prompt with an attachment, its answer once streaming ended, copies from the answer`, async () => {
    const h = await open(fixture(site.file), site.url);
    assert.deepEqual(h.health, ['ok']);
    const file = new h.dom.window.File(['never read'], '請求書.png', { type: 'image/png', lastModified: 1764547200000 });
    fileEvent(h, 'change', h.d.querySelector('input[type=file]')!, 'files', [file as unknown as File]);
    const pasted = new h.dom.window.File(['x'], 'image.png', { type: 'image/png', lastModified: 1764547300000 });
    fileEvent(h, 'paste', composerOf(h), 'clipboardData', [pasted as unknown as File]);

    const prompt = 'この請求書の画像の文字を読み取って表にして';
    site.setComposer(h.d, prompt);
    press(h, composerOf(h));
    site.clearComposer(h.d);
    site.showUser(h.d, prompt);
    await wait(30);
    // streaming: several chunks, each sooner than the quiet period
    const answer = site.startAnswer(h.d);
    for (const chunk of ['| 品目 |', ' 金額 |\n', '| 用紙 | 1200 |']) {
      answer.append(h.d.createTextNode(chunk));
      await wait(30);
    }
    assert.equal(h.sent.filter((s) => s.verb === 'ai_answer').length, 0, 'no answer while streaming');
    site.endAnswer(h.d, answer);
    await wait(250);

    const p = h.sent.find((s) => s.verb === 'ai_prompt');
    assert.ok(p, JSON.stringify(h.sent));
    const key = (await importHashKey(KEY))!;
    const site0 = new URL(site.url).origin;
    const id = new URL(site.url).pathname.split('/').pop()!;
    assert.equal(p!.extra.ai?.turn, 2);
    assert.equal(p!.extra.ai?.kind, 'ocr');
    assert.equal(p!.extra.ai?.conv, await conversationHash(key, site0, id));
    assert.equal(p!.extra.ai?.hash, await promptHash(key, prompt));
    assert.equal(p!.extra.ai?.text, undefined, 'no prompt text outside the value window');
    assert.deepEqual(p!.extra.ai?.attachments, [
      { kind: 'image', nameHash: await nameHash(key, '請求書.png'), size: 10, mtime: 1764547200000 },
      { kind: 'clipboard_image', nameHash: await nameHash(key, 'image.png'), size: 1, mtime: 1764547300000 },
    ]);
    assert.ok(!JSON.stringify(h.sent).includes('請求書.png'), 'no file name leaves the page');
    assert.ok(!JSON.stringify(h.sent).includes('読み取って'), 'no prompt text leaves the page');

    const answers = h.sent.filter((s) => s.verb === 'ai_answer');
    assert.equal(answers.length, 1, JSON.stringify(h.sent.map((s) => s.verb)));
    assert.deepEqual(answers[0].extra.ai, { turn: 2, conv: p!.extra.ai?.conv });

    // the copy button of the new answer, then a selection copy inside the first answer
    h.sent.length = 0;
    const buttons = h.d.querySelectorAll('[aria-label="Copy"]');
    click(h, buttons[buttons.length - 1]);
    await wait(20);
    const c = h.sent.find((s) => s.verb === 'copy');
    assert.ok(c, JSON.stringify(h.sent));
    assert.equal(c!.extra.ai?.turn, 2);
    assert.equal(c!.extra.el?.role, 'button');
    await wait(FAST.copyDedup + 10);
    h.sent.length = 0;
    const text = h.d.getElementById('a1text')!.firstChild!;
    const range = h.d.createRange();
    range.setStart(text, 0);
    range.setEnd(text, 4);
    h.d.getSelection()!.removeAllRanges();
    h.d.getSelection()!.addRange(range);
    h.d.getElementById('a1text')!.dispatchEvent(new h.dom.window.Event('copy', { bubbles: true }));
    await wait(20);
    assert.equal(h.sent.length, 1, JSON.stringify(h.sent));
    assert.equal(h.sent[0].verb, 'copy');
    assert.equal(h.sent[0].extra.ai?.turn, 1);
    assert.equal(h.sent[0].extra.ai?.conv, p!.extra.ai?.conv);

    // a selection in a user message is not an answer
    h.sent.length = 0;
    await wait(FAST.copyDedup + 10);
    const q = h.d.querySelector(SITE_USER[name])!;
    const r2 = h.d.createRange();
    r2.selectNodeContents(q);
    h.d.getSelection()!.removeAllRanges();
    h.d.getSelection()!.addRange(r2);
    q.dispatchEvent(new h.dom.window.Event('copy', { bubbles: true }));
    await wait(20);
    assert.equal(h.sent.length, 0);
    h.ai.detach();
    h.dom.window.close();
  });
}

test('chatgpt: the send button sends; inside the value window the prompt text goes along', async () => {
  const site = SITES.chatgpt;
  const h = await open(fixture(site.file), site.url);
  h.values.on = true;
  site.setComposer(h.d, 'Translate this into English');
  click(h, h.d.querySelector('[data-testid="send-button"]')!);
  site.clearComposer(h.d);
  site.showUser(h.d, 'Translate this into English');
  await wait(50);
  const p = h.sent.find((s) => s.verb === 'ai_prompt');
  assert.ok(p);
  assert.equal(p!.extra.ai?.kind, 'translate');
  assert.equal(p!.extra.ai?.text, 'Translate this into English');
  h.ai.detach();
});

test('a new chat: the prompt waits for the conversation id the site puts in the URL', async () => {
  const site = SITES.chatgpt;
  const html = fixture(site.file).replace(/<div id="thread">[\s\S]*?<\/div>\s*<form/, '<div id="thread"></div>\n  <form');
  const h = await open(html, 'https://chatgpt.com/');
  site.setComposer(h.d, 'Summarize this');
  press(h, composerOf(h));
  site.clearComposer(h.d);
  site.showUser(h.d, 'Summarize this');
  await wait(50);
  assert.equal(h.sent.length, 0, 'held for the id');
  h.dom.window.history.pushState({}, '', '/c/6743a1b2-0c4d-8000-9e5f-000000000001');
  h.ai.urlChanged();
  await wait(20);
  const p = h.sent.find((s) => s.verb === 'ai_prompt');
  assert.ok(p);
  assert.equal(p!.extra.ai?.turn, 1);
  const key = (await importHashKey(KEY))!;
  assert.equal(p!.extra.ai?.conv, await conversationHash(key, 'https://chatgpt.com', '6743a1b2-0c4d-8000-9e5f-000000000001'));
  h.ai.detach();
});

test('without a hash key: kinds and turns, but no hash of any kind', async () => {
  const site = SITES.claude;
  const h = await open(fixture(site.file), site.url, false);
  const file = new h.dom.window.File(['x'], 'scan.pdf', { type: 'application/pdf', lastModified: 1764547200000 });
  fileEvent(h, 'drop', composerOf(h), 'dataTransfer', [file as unknown as File]);
  site.setComposer(h.d, 'この文章を要約して');
  press(h, composerOf(h));
  site.clearComposer(h.d);
  site.showUser(h.d, 'この文章を要約して');
  await wait(50);
  const p = h.sent.find((s) => s.verb === 'ai_prompt');
  assert.ok(p);
  assert.deepEqual(p!.extra.ai, { turn: 2, kind: 'summarize', attachments: [{ kind: 'file', size: 1, mtime: 1764547200000 }] });
  h.ai.detach();
});

test('Shift+Enter, an IME Enter and an empty composer are not sends; an unconfirmed send is dropped', async () => {
  const site = SITES.copilot;
  const h = await open(fixture(site.file), site.url);
  site.setComposer(h.d, 'line one');
  press(h, composerOf(h), { shiftKey: true });
  press(h, composerOf(h), { isComposing: true });
  site.clearComposer(h.d);
  press(h, composerOf(h));
  site.setComposer(h.d, 'blocked');
  press(h, composerOf(h)); // the site does not send (e.g. still answering): nothing changes
  await wait(FAST.promptWait + 100);
  assert.deepEqual(h.sent, []);
  h.ai.detach();
});

test('a page the adapter does not understand is unrecognised and reports nothing AI-specific', async () => {
  const h = await open('<!doctype html><html><body><main><h1>Log in</h1><input type="email"><button>Continue</button></main></body></html>', 'https://chatgpt.com/auth/login');
  assert.deepEqual(h.health, ['unrecognised']);
  press(h, h.d.querySelector('input')!);
  click(h, h.d.querySelector('button')!);
  await wait(FAST.promptWait + 100);
  assert.deepEqual(h.sent, []);
  h.ai.detach();
});

test('turns the adapter cannot find: partial, the prompt is still reported with a page-local turn', async () => {
  const site = SITES.copilot;
  const html = fixture(site.file).replaceAll('data-content=', 'data-x=');
  const h = await open(html, site.url);
  site.setComposer(h.d, 'Write a SQL query');
  press(h, composerOf(h));
  site.clearComposer(h.d); // a textarea's value: no mutation, so the prompt is confirmed when its wait ends
  await wait(FAST.promptWait + 100);
  const p = h.sent.find((s) => s.verb === 'ai_prompt');
  assert.ok(p, JSON.stringify(h.sent));
  assert.equal(p!.extra.ai?.turn, 1);
  assert.equal(p!.extra.ai?.kind, 'code');
  assert.deepEqual(h.health, ['ok', 'partial']);
  h.ai.detach();
});

test('detached: no listeners, no reports', async () => {
  const site = SITES.gemini;
  const h = await open(fixture(site.file), site.url);
  h.ai.detach();
  site.setComposer(h.d, 'OCRして');
  press(h, composerOf(h));
  site.showUser(h.d, 'OCRして');
  click(h, h.d.querySelector('[aria-label="Copy"]')!);
  await wait(FAST.promptWait + 100);
  assert.deepEqual(h.sent, []);
});
