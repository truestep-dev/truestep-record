// Wire format between the content script, the service worker and (through the native host) the recorder.
// The recorder's BrowserEventMap.cs validates every field again.

export type Verb =
  | 'navigate'
  | 'tab_activate'
  /** Service worker: this reported tab is no longer in front of its window (an unreported tab came to the front, or it
   * started loading a site that is not allowed). Only the tab id and the time; the recorder drops its window links. */
  | 'tab_leave'
  | 'title_change'
  | 'click'
  | 'double_click'
  | 'invoke'
  | 'submit'
  | 'value_change'
  | 'toggle_change'
  | 'focus'
  | 'itemstatus_change'
  | 'alert_show'
  | 'dialog_open'
  | 'dialog_close'
  | 'ai_prompt'
  | 'ai_answer'
  | 'copy';

/** A file or image attached to an AI prompt: never its name or contents. */
export interface AiAttachment {
  kind: 'image' | 'file' | 'clipboard_image';
  /** Keyed hash of the file name (only with a hash key). */
  nameHash?: string;
  size?: number;
  /** The file's lastModified, Unix ms. */
  mtime?: number;
}

/** AI-chat facts of ai_prompt / ai_answer / copy (src/ai/observer.ts). */
export interface AiFacts {
  /** 1-based turn (the n-th prompt of the conversation). */
  turn: number;
  /** Keyed hash of the conversation id (only with a hash key and an id in the URL). */
  conv?: string;
  /** ai_prompt: the prompt kind (keyword classifier). */
  kind?: string;
  /** ai_prompt: keyed hash of the normalized prompt text. */
  hash?: string;
  /** ai_prompt: the prompt text, only inside the value window. */
  text?: string;
  attachments?: AiAttachment[];
}

export interface PathStep {
  role: string;
  name?: string;
  /** `label`: UI text; `content`: page data, taken only inside the value window (see describe.ts `named`). */
  nameSource?: 'label' | 'content';
  id?: string;
}

/** A DOM element as the probe describes it: no values, no CSS classes, no sibling indexes. */
export interface ElementDesc {
  /** Per-document element number (stable while the page lives). */
  key: number;
  role: string;
  name?: string;
  /** `label`: UI text; `content`: page data, taken only inside the value window (see describe.ts `named`). */
  nameSource?: 'label' | 'content';
  tag: string;
  type?: string;
  /** The DOM id, only when it looks stable. */
  id?: string;
  /** With `id`: how many elements of the document have that id (1, or 2 = two or more). The recorder matches a UI
   * Automation element to this one by id only when it is 1. */
  idCount?: number;
  /** The element is inside a shadow root (a web component): the recorder does not match it by its id. */
  inShadow?: boolean;
  /** Structural ancestors (landmarks, dialogs, tables, …), outermost first; at most 6. */
  path: PathStep[];
  /** Password / card / OTP-like field: its value is never sent. */
  sensitive?: boolean;
}

/** W1: elements of the page with the same role and the same stable id / accessible name / describe() path as the
 * clicked one; 1 = unique, 2 = two or more (counting stops at 2). */
export interface Uniqueness {
  automationId?: number;
  name?: number;
  path?: number;
}

/** W2: the clicked element's state (DOM: disabled / aria-disabled, hidden or outside the viewport, readonly) and the
 * UI Automation patterns Chromium exposes for its role. */
export interface TargetState {
  enabled: boolean;
  offscreen: boolean;
  readOnly?: boolean;
  patterns: string[];
}

/** One observed fact, as the content script reports it (tab, frame, url and title are set by the service worker). */
export interface PageEvent {
  verb: Verb;
  /** Wall-clock time of the DOM event, Unix ms. */
  t: number;
  doc: string;
  url?: string;
  title?: string;
  tab?: number;
  frame?: number;
  el?: ElementDesc;
  /** value_change: the field's value, only inside the value window and never for sensitive fields. */
  value?: string;
  /** toggle_change: on / off; itemstatus_change: invalid / "" (cleared). */
  state?: string;
  /** alert_show / itemstatus_change: the text, only inside the value window. */
  text?: string;
  /** alert_show: the live role (alert, status, …). */
  role?: string;
  dialog?: { type: 'alert' | 'confirm' | 'prompt'; message?: string; result?: boolean };
  /** ai_prompt / ai_answer / copy (from an AI answer). */
  ai?: AiFacts;
  /** click / double_click: replay facts (src/replay.ts). Counts and states only. */
  uniq?: Uniqueness;
  target?: TargetState;
}

/** Page-text fields: dropped by the service worker outside the value window (defence in depth). */
export function stripText(e: PageEvent): PageEvent {
  const { value: _v, text: _t, ...rest } = e;
  if (rest.ai) {
    const { text: _p, ...ai } = rest.ai;
    rest.ai = ai;
  }
  return rest.dialog ? { ...rest, dialog: { type: rest.dialog.type, result: rest.dialog.result } } : rest;
}

/** Content script → service worker. `ai-health`: how the AI-chat adapter understands this page. */
export type ContentMessage = { type: 'content-hello' } | { type: 'event'; event: PageEvent } | { type: 'ai-health'; state: 'ok' | 'unrecognised' | 'partial' };

/** Service worker → content script: what this frame may do. */
export interface ContentPolicy {
  type: 'content-policy';
  observe: boolean;
  values: boolean;
  valuesUntil: number | null;
  dialogs: boolean;
  /** The recorder's key for AI-chat hashes (base64), or null: no hashes. */
  hashKey: string | null;
}

export const DIALOG_EVENT
 = 'truestep-record-dialog';

/** The verb of a DOM `click` by its `detail` (the press count): 0 = keyboard activation (`invoke`), 2, 4, … = the
 * second press of a double click (`double_click`, as the input hook classifies it), otherwise `click`. The `dblclick`
 * event itself is not reported (it would count the double click twice). */
export function clickVerb(detail: number): Verb {
  if (detail === 0) return 'invoke';
  return detail % 2 === 0 ? 'double_click' : 'click';
}

/** At most one report per `cooldown` ms per key: how long to wait before reporting at `now` (0 = now). */
export function cooldownDelay(now: number, last: number | undefined, cooldown: number): number {
  return last === undefined || now - last >= cooldown ? 0 : cooldown - (now - last);
}

/** The wall-clock time a page was shown, for the first `navigate` of a content script that attached later (the
 * script runs at document_idle, or seconds later when injected into an open tab): now minus the page's age plus the
 * time its document arrived (navigation timing `responseEnd`). A page older than `maxAge` was there before observation
 * started: then the attach time is used. */
export function pageShownAt(now: number, perfNow: number, responseEnd: number | undefined, maxAge = 10_000): number {
  const shown = now - perfNow + Math.max(0, responseEnd ?? 0);
  return now - shown > maxAge || shown > now ? now : shown;
}
