// The main-world dialog wrapper: reports open / close around the page's alert / confirm / prompt, once even when it
// is injected twice, and what the service worker injects into tabs that were open before observation started.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';
import { existingTabInjections } from '../src/policy.ts';

const dom = new JSDOM('<!doctype html><html><body></body></html>');
const win = dom.window as unknown as Record<string, unknown>;
const calls: string[] = [];
win.alert = (m: string) => { calls.push('alert:' + m); };
win.confirm = (m: string) => { calls.push('confirm:' + m); return false; };
win.prompt = () => 'typed secret';
const g = globalThis as Record<string, unknown>;
g.window = dom.window;
g.document = dom.window.document;
g.CustomEvent = dom.window.CustomEvent;

const seen: { type: string; phase: string; message?: string; result?: boolean }[] = [];
dom.window.document.addEventListener('truestep-record-dialog', (e) => seen.push(JSON.parse(String((e as CustomEvent).detail))));

await import('../src/dialogs-main.ts');
const again: string = '../src/dialogs-main.ts?injected-again'; // registration + executeScript on an open page
await import(again);

test('alert and confirm are reported around the original call, once', () => {
  (win.alert as (m: string) => void)('登録しました');
  (win.confirm as (m: string) => boolean)('Delete?');
  assert.deepEqual(calls, ['alert:登録しました', 'confirm:Delete?']); // the page's call behaves as before
  assert.deepEqual(seen, [
    { type: 'alert', phase: 'open', message: '登録しました' },
    { type: 'alert', phase: 'close', result: true },
    { type: 'confirm', phase: 'open', message: 'Delete?' },
    { type: 'confirm', phase: 'close', result: false },
  ]);
});

test("prompt's input is never reported", () => {
  seen.length = 0;
  assert.equal((win.prompt as (m: string) => string)('Name?'), 'typed secret');
  assert.ok(!JSON.stringify(seen).includes('typed secret'));
  assert.deepEqual(seen.at(-1), { type: 'prompt', phase: 'close', result: true });
});

test('tabs open before observation get the dialog wrapper (main world) and the content script', () => {
  assert.deepEqual(existingTabInjections(true), [{ file: 'dialogs-main.js', world: 'MAIN' }, { file: 'content.js', world: 'ISOLATED' }]);
  assert.deepEqual(existingTabInjections(false), [{ file: 'content.js', world: 'ISOLATED' }]);
});
