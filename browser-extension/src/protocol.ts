// Wire format between the content script, the service worker and (through the native host) the recorder.
// The recorder's BrowserEventMap.cs validates every field again.

export type Verb =
  | 'navigate'
  | 'tab_activate'
  | 'title_change'
  | 'click'
  | 'invoke'
  | 'submit'
  | 'value_change'
  | 'toggle_change'
  | 'focus'
  | 'itemstatus_change'
  | 'alert_show'
  | 'dialog_open'
  | 'dialog_close';

export interface PathStep {
  role: string;
  name?: string;
  id?: string;
}

/** A DOM element as the probe describes it: no values, no CSS classes, no sibling indexes. */
export interface ElementDesc {
  /** Per-document element number (stable while the page lives). */
  key: number;
  role: string;
  name?: string;
  tag: string;
  type?: string;
  /** The DOM id, only when it looks stable. */
  id?: string;
  /** Structural ancestors (landmarks, dialogs, tables, …), outermost first; at most 6. */
  path: PathStep[];
  /** Password / card / OTP-like field: its value is never sent. */
  sensitive?: boolean;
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
}

/** Page-text fields: dropped by the service worker outside the value window (defence in depth). */
export function stripText(e: PageEvent): PageEvent {
  const { value: _v, text: _t, ...rest } = e;
  return rest.dialog ? { ...rest, dialog: { type: rest.dialog.type, result: rest.dialog.result } } : rest;
}

/** Content script → service worker. */
export type ContentMessage = { type: 'content-hello' } | { type: 'event'; event: PageEvent };

/** Service worker → content script: what this frame may do. */
export interface ContentPolicy {
  type: 'content-policy';
  observe: boolean;
  values: boolean;
  valuesUntil: number | null;
  dialogs: boolean;
}

export const DIALOG_EVENT = 'wintrail-dialog';
