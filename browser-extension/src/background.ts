// Service worker: holds the native-messaging port, applies the recorder's policy (which origins get the content
// script), filters, rate-limits and batches events. Nothing it receives from the host makes it act on a page.

import { Batcher, RateLimiter } from './flow.ts';
import { allowsHost, existingTabInjections, matchPatterns, observing, OFF, sanitizePolicy, valuesActive, type Policy } from './policy.ts';
import type { ContentPolicy, PageEvent } from './protocol.ts';
import { prepareEvent, revokedPatterns, senderKind, tabTitleFor } from './relay.ts';
import { redact } from './redact.ts';
import { hostOf, reduceUrl } from './url.ts';
import { adapterFor } from './ai/adapters.ts';

const HOST = 'com.truestep.record.browser';
const CONTENT_ID = 'truestep-record-content';
const DIALOGS_ID = 'truestep-record-dialogs';

let port: chrome.runtime.Port | null = null;
let policy: Policy = OFF;
let localPause = false;
let hostStatus: { recorder: boolean; dropped: number; host?: string } = { recorder: false, dropped: 0 };
let lastError: string | null = null;
let retryMs = 2000;
let sent = 0;
let noPort = 0;
let granted: string[] = [];
/** AI-chat adapter health per host, as the content scripts report it (decided by the sender's URL, not the page). */
const aiHealth = new Map<string, 'ok' | 'unrecognised' | 'partial'>();
const limiter = new RateLimiter(Date.now());
const batcher = new Batcher<PageEvent>((events) => {
  if (port) {
    port.postMessage({ type: 'events', events });
    sent += events.length;
  } else noPort += events.length;
});

const browserExe = () => (navigator.userAgent.includes(' Edg/') ? 'msedge.exe' : 'chrome.exe');

function connect(): void {
  if (port) return;
  try {
    port = chrome.runtime.connectNative(HOST);
  } catch (e) {
    lastError = String(e);
    port = null;
    setTimeout(connect, retryMs);
    return;
  }
  port.onMessage.addListener(onHostMessage);
  port.onDisconnect.addListener(() => {
    lastError = chrome.runtime.lastError?.message ?? 'disconnected';
    port = null;
    hostStatus = { recorder: false, dropped: hostStatus.dropped };
    void setPolicy(OFF);
    setTimeout(connect, retryMs);
    retryMs = Math.min(retryMs * 2, 60_000);
  });
  port.postMessage({ type: 'hello', version: chrome.runtime.getManifest().version, browser: browserExe() });
}

function onHostMessage(m: unknown): void {
  if (typeof m !== 'object' || m === null) return;
  const o = m as Record<string, unknown>;
  if (o.type === 'policy') {
    retryMs = 2000;
    lastError = null;
    void setPolicy(sanitizePolicy(o));
    if (aiHealth.size > 0) postStatus(); // a (re)connected recorder learns the adapter health
  } else if (o.type === 'status') {
    hostStatus = { recorder: o.recorder === true, dropped: typeof o.dropped === 'number' ? o.dropped : 0, host: typeof o.host === 'string' ? o.host : undefined };
  }
  // anything else is ignored: the host cannot command the extension
}

/** Patterns of the last policy that came from a running recorder. */
let recorderPatterns: string[] = [];

async function setPolicy(p: Policy): Promise<void> {
  policy = p;
  if (p.recorder) {
    // a domain the recorder no longer allows: give its host permission back
    const current = matchPatterns(p.domains);
    const all = (await chrome.permissions.getAll().catch(() => ({ origins: [] as string[] }))).origins ?? [];
    const revoke = revokedPatterns(recorderPatterns, current, all);
    recorderPatterns = current;
    // kept across service-worker restarts (and browser restarts): a later recorder policy still revokes what this one allowed
    await chrome.storage.local.set({ recorderPatterns: current }).catch(() => {});
    if (revoke.length > 0) await chrome.permissions.remove({ origins: revoke }).catch(() => false);
  }
  await apply();
}

let applying: Promise<void> = Promise.resolve();

/** apply() calls run one after the other (policy, permission and storage events can come in bursts): never two
 * registerContentScripts with the same id at once. */
function apply(): Promise<void> {
  applying = applying.then(applyNow, applyNow);
  return applying;
}

/** Registers the content script for the allowed origins the user granted, injects it into open tabs, and tells every
 * running copy to ask for its policy again (each frame is decided by its own URL). */
async function applyNow(): Promise<void> {
  const patterns = matchPatterns(policy.domains);
  granted = [];
  for (const pattern of patterns) {
    if (await chrome.permissions.contains({ origins: [pattern] }).catch(() => false)) granted.push(pattern);
  }
  const on = observing(policy, localPause) && granted.length > 0;
  await chrome.scripting.unregisterContentScripts({ ids: [CONTENT_ID, DIALOGS_ID] }).catch(() => {});
  if (on) {
    const scripts: chrome.scripting.RegisteredContentScript[] = [
      { id: CONTENT_ID, matches: granted, js: ['content.js'], runAt: 'document_idle', allFrames: true, persistAcrossSessions: false },
    ];
    if (policy.dialogs) scripts.push({ id: DIALOGS_ID, matches: granted, js: ['dialogs-main.js'], runAt: 'document_start', allFrames: true, world: 'MAIN', persistAcrossSessions: false });
    await chrome.scripting.registerContentScripts(scripts).catch((e) => (lastError = String(e)));
    const tabs = await chrome.tabs.query({ url: granted }).catch(() => [] as chrome.tabs.Tab[]);
    // tabs already open: a registered script only runs on the next load. The dialog wrapper must be injected too —
    // pages loaded before the policy arrived would otherwise never report a JS dialog.
    for (const tab of tabs) {
      if (tab.id === undefined || tab.incognito) continue;
      for (const inj of existingTabInjections(policy.dialogs))
        await chrome.scripting.executeScript({ target: { tabId: tab.id, allFrames: true }, files: [inj.file], world: inj.world }).catch(() => {});
    }
  }
  const all = await chrome.tabs.query({}).catch(() => [] as chrome.tabs.Tab[]);
  for (const tab of all) if (tab.id !== undefined) chrome.tabs.sendMessage(tab.id, { type: 'policy-changed' }).catch(() => {});
  await chrome.storage.session.set({ status: status() }).catch(() => {});
}

/** The policy for one frame. The AI-chat hash key goes only to the top frame of a page on an AI chat site with an
 * adapter (docs/browser.md#ai-chats): no other page or frame ever receives it. */
function contentPolicyFor(url: string | undefined, frameId: number | undefined): ContentPolicy {
  const host = url ? hostOf(url) : null;
  const observe = observing(policy, localPause) && allowsHost(policy, host);
  const aiPage = observe && frameId === 0 && host !== null && adapterFor(host) !== null;
  return {
    type: 'content-policy', observe, values: observe && valuesActive(policy, Date.now()), valuesUntil: observe ? policy.valuesUntil : null,
    dialogs: observe && policy.dialogs, hashKey: aiPage ? policy.hashKey : null,
  };
}

/** Tells the host (and through it the recorder's source health) the drop count and the AI adapter health. */
function postStatus(): void {
  if (!port) return;
  const ai: Record<string, string> = {};
  for (const [host, state] of aiHealth) ai[host] = state;
  try {
    port.postMessage({ type: 'status', dropped: limiter.dropped, ai });
  } catch {
    // the port closed: onDisconnect reconnects
  }
}

function status() {
  return {
    connected: port !== null,
    recorder: hostStatus.recorder,
    host: hostStatus.host ?? null,
    // the hash key itself is never part of the status (shown in the options page, kept in storage.session)
    policy: { ...policy, hashKey: null },
    hashKeySet: policy.hashKey !== null,
    granted,
    missing: matchPatterns(policy.domains).filter((p) => !granted.includes(p)),
    localPause,
    sent,
    dropped: { rateLimit: limiter.dropped, noHost: noPort, host: hostStatus.dropped },
    ai: Object.fromEntries(aiHealth),
    lastError,
  };
}

chrome.runtime.onMessage.addListener((m: unknown, sender, sendResponse) => {
  const o = (typeof m === 'object' && m !== null ? m : {}) as Record<string, unknown>;
  const kind = senderKind(sender, chrome.runtime.id, chrome.runtime.getURL(''));
  // messages from pages' content scripts (decided by the frame's own URL)
  if (kind === 'content' && sender.tab) {
    if (o.type === 'content-hello') {
      sendResponse(contentPolicyFor(sender.url, sender.frameId));
      return false;
    }
    if (o.type === 'ai-health') {
      const host = sender.url ? hostOf(sender.url) : null;
      const state = o.state === 'ok' || o.state === 'unrecognised' || o.state === 'partial' ? o.state : null;
      if (host && state && sender.frameId === 0 && allowsHost(policy, host) && aiHealth.get(host) !== state) {
        if (aiHealth.size >= 8 && !aiHealth.has(host)) aiHealth.clear();
        aiHealth.set(host, state);
        postStatus();
      }
      return false;
    }
    if (o.type === 'event') {

      const tabId = sender.tab.id ?? -1;
      const e = prepareEvent(o.event, { tabId, frameId: sender.frameId, url: sender.url, tabTitle: tabTitleFor(policy, sender.tab) }, policy, localPause, Date.now());
      if (e && limiter.allow(tabId, Date.now())) {
        // A fused click can link the window before onActivated has ever reported this tab (e.g. the page was open
        // when recording began). Remember it so the next switch can invalidate that link.
        if (sender.tab.active && sender.frameId === 0) noteFrontTab(sender.tab.windowId, tabId);
        batcher.push(e);
      }
    }
    return false;
  }
  // messages from the extension's own options page (also when it is open in a tab)
  if (kind === 'extension') {
    if (o.type === 'status') {
      sendResponse(status());
    } else if (o.type === 'apply') {
      void apply().then(() => sendResponse(status()));
      return true;
    }
  }
  return false;
});

/** A reported tab is no longer in front of its window (a tab the probe does not report came to the front, or it
 * started loading a site that is not allowed): only that tab's id and the time go to the recorder, which drops every
 * window it had linked to that tab. Not rate-limited (rare, and it must not be lost). */
function tabLeft(tabId: number): void {
  batcher.push({ verb: 'tab_leave', t: Date.now(), doc: '', tab: tabId, frame: 0 });
}

/** Per browser window: the reported tab last in front (so a switch to an unreported tab can name the tab it left). */
const frontTab = new Map<number, number>();

function noteFrontTab(windowId: number, tabId?: number, sendLeave = true): void {
  const before = frontTab.get(windowId);
  if (before !== undefined && before !== tabId && sendLeave && observing(policy, localPause)) tabLeft(before);
  if (tabId === undefined) frontTab.delete(windowId);
  else frontTab.set(windowId, tabId);
}

async function tabActivated(tabId: number, windowId: number): Promise<void> {
  const wasObserving = observing(policy, localPause);
  // Invalidate the old tab immediately, even if the new tab has no accessible URL or disappears during lookup.
  if (frontTab.get(windowId) !== tabId) noteFrontTab(windowId);
  const tab = await chrome.tabs.get(tabId).catch(() => null);
  if (!tab?.active || tab.windowId !== windowId) return;
  if (!tab.url || tab.incognito || !allowsHost(policy, hostOf(tab.url))) {
    if (frontTab.get(windowId) === tabId) noteFrontTab(windowId, undefined, wasObserving);
    return;
  }
  const url = reduceUrl(tab.url);
  if (!url) return;
  noteFrontTab(windowId, tabId, wasObserving);
  if (!wasObserving || !observing(policy, localPause)) return;
  const e: PageEvent = { verb: 'tab_activate', t: Date.now(), doc: '', url, tab: tabId, frame: 0 };
  if (tab.title) e.title = redact(tab.title, 300);
  // Activations are bounded by user tab switching.
  batcher.push(e);
}

chrome.tabs.onActivated.addListener(({ tabId, windowId }) => void tabActivated(tabId, windowId));
chrome.tabs.onRemoved.addListener((tabId, info) => {
  limiter.forget(tabId);
  if (frontTab.get(info.windowId) === tabId) noteFrontTab(info.windowId);
});
// the active tab starts loading something else: if it is not an allowed site any more, its window shows no known tab
chrome.tabs.onUpdated.addListener((tabId, change, tab) => {
  if (change.status !== 'loading' || !tab.active || !observing(policy, localPause)) return;
  if ((!tab.url || tab.incognito || !allowsHost(policy, hostOf(tab.url))) && frontTab.get(tab.windowId) === tabId) {
    noteFrontTab(tab.windowId);
  }
});
chrome.windows.onFocusChanged.addListener(async (windowId) => {
  if (windowId === chrome.windows.WINDOW_ID_NONE) return;
  const [tab] = await chrome.tabs.query({ active: true, windowId }).catch(() => [] as chrome.tabs.Tab[]);
  if (tab?.id !== undefined) await tabActivated(tab.id, windowId);
});
chrome.permissions.onAdded.addListener(() => void apply());
chrome.permissions.onRemoved.addListener(() => void apply());
chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && 'paused' in changes) {
    localPause = changes.paused.newValue === true;
    void apply();
  }
});
chrome.action.onClicked.addListener(() => void chrome.runtime.openOptionsPage());

// The value window ends by itself: re-tell the content scripts when it does.
setInterval(() => {
  if (policy.valuesUntil !== null && policy.values && Date.now() >= policy.valuesUntil) {
    policy = { ...policy, values: false };
    void apply();
  }
}, 5000);

void chrome.storage.local.get(['paused', 'recorderPatterns']).then((v) => {
  if (Array.isArray(v.recorderPatterns)) recorderPatterns = v.recorderPatterns.filter((p): p is string => typeof p === 'string');
  localPause = v.paused === true;
  connect();
});
