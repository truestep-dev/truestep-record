// AI-chat provenance on an allowed AI chat page (docs/browser.md#ai-chats): a prompt sent (its kind, a keyed hash,
// attachments by name hash / size / time — never contents, the text only inside the value window), the answer of that
// turn appearing, and a copy out of an answer. Listens and reads only; part of the content script.

import type { AiAttachment, AiFacts, ElementDesc, PageEvent, Verb } from '../protocol.ts';
import { classifyPrompt } from './classify.ts';
import { ChatPage, type SiteAdapter } from './adapters.ts';
import { conversationHash, nameHash, promptHash } from './hash.ts';

export type AiHealth = 'ok' | 'unrecognised' | 'partial';

export interface AiDeps {
  send(verb: Verb, t: number, extra: Partial<PageEvent>): void;
  /** Whether page text may be sent now (the value window). */
  values(): boolean;
  describe(el: Element): ElementDesc;
  /** The current hash key (null: no hashes). */
  key(): CryptoKey | null;
  health(state: AiHealth): void;
  now(): number;
  /** Whether a DOM event is the user's (isTrusted); replaceable only so that tests can drive jsdom. */
  trusted?(e: Event): boolean;
}

/** Timings (ms); tests shorten them. */
export interface AiTimings {
  /** Quiet period after the last change of the answer before it counts as finished. */
  answerQuiet: number;
  /** An answer is given up after this long. */
  answerMax: number;
  /** How long a sent prompt waits for its confirmation (a new user message / an emptied composer) and, in a new chat,
   * for the conversation id in the URL. Must stay well under the recorder's 10 s age limit. */
  promptWait: number;
  /** Two send gestures within this time are one send. */
  sendDebounce: number;
  /** A copy event this soon after a copy-button click is the same copy. */
  copyDedup: number;
  /** Health is (re)checked this long after attaching. */
  settle: number;
}

export const TIMINGS: AiTimings = { answerQuiet: 1500, answerMax: 180_000, promptWait: 5000, sendDebounce: 500, copyDedup: 1000, settle: 4000 };

interface Staged {
  kind: AiAttachment['kind'];
  name?: string;
  size?: number;
  mtime?: number;
}

interface PendingPrompt {
  t: number;
  text: string;
  attachments: Staged[];
  usersBefore: number;
  /** The value window was on when the prompt was sent. */
  values: boolean;
  confirmed: number | null;
  timer: ReturnType<typeof setTimeout>;
}

const MAX_STAGED = 10;

export class AiObserver {
  private readonly page: ChatPage;
  private readonly deps: AiDeps;
  private readonly timings: AiTimings;
  private attached = false;
  private state: AiHealth | null = null;
  private staged: Staged[] = [];
  private prompt: PendingPrompt | null = null;
  private lastSend = -Infinity;
  private lastCopy = -Infinity;
  /** Prompts sent in this document whose user message the adapter could not find (partial mode). */
  private localTurns = 0;
  private answer: { turn: number; conv: string | null; started: number; lastChange: number; quiet: ReturnType<typeof setTimeout> | null; max: ReturnType<typeof setTimeout> } | null = null;
  private readonly observer: MutationObserver;
  private observing = false;
  private settleTimer: ReturnType<typeof setTimeout> | null = null;

  constructor(adapter: SiteAdapter, doc: Document, deps: AiDeps, timings: AiTimings = TIMINGS) {
    this.page = new ChatPage(adapter, doc);
    this.deps = deps;
    this.timings = timings;
    this.observer = new MutationObserver(() => this.onMutations());
  }

  get site(): string {
    return this.page.adapter.id;
  }

  get health(): AiHealth | null {
    return this.state;
  }

  attach(): void {
    if (this.attached) return;
    this.attached = true;
    const d = this.page.doc;
    d.addEventListener('keydown', this.onKeyDown, opts);
    d.addEventListener('click', this.onClick, opts);
    d.addEventListener('copy', this.onCopy, opts);
    d.addEventListener('change', this.onChange, opts);
    d.addEventListener('drop', this.onDrop, opts);
    d.addEventListener('paste', this.onPaste, opts);
    this.checkHealth();
    // single-page apps build the composer after load: look again once the page settled
    this.settleTimer = setTimeout(() => this.checkHealth(), this.timings.settle);
  }

  detach(): void {
    if (!this.attached) return;
    this.attached = false;
    const d = this.page.doc;
    d.removeEventListener('keydown', this.onKeyDown, opts);
    d.removeEventListener('click', this.onClick, opts);
    d.removeEventListener('copy', this.onCopy, opts);
    d.removeEventListener('change', this.onChange, opts);
    d.removeEventListener('drop', this.onDrop, opts);
    d.removeEventListener('paste', this.onPaste, opts);
    if (this.settleTimer) clearTimeout(this.settleTimer);
    if (this.prompt) clearTimeout(this.prompt.timer);
    this.prompt = null;
    this.endAnswer();
    this.staged = [];
  }

  /** The page's URL changed (single-page navigation): a pending prompt of a new chat may now have its id. */
  urlChanged(): void {
    if (this.prompt && this.prompt.confirmed !== null && this.conversationId() !== null) void this.emitPrompt();
  }

  private setHealth(s: AiHealth): void {
    if (s === this.state) return;
    this.state = s;
    this.deps.health(s);
  }

  /** ok: the composer is there; unrecognised: it is not (nothing AI-specific is reported then). A page already
   * marked partial (turns not found) stays partial while the composer is there. */
  private checkHealth(): boolean {
    if (!this.attached) return false;
    const ok = this.page.composer() !== null;
    if (!ok) this.setHealth('unrecognised');
    else if (this.state !== 'partial') this.setHealth('ok');
    return ok;
  }

  private recognised(): boolean {
    return this.state === 'ok' || this.state === 'partial' ? true : this.checkHealth();
  }

  private conversationId(): string | null {
    return this.page.conversationId(this.page.doc.location?.pathname ?? '');
  }

  private origin(): string {
    return this.page.doc.location?.origin ?? '';
  }

  private async conv(): Promise<string | null> {
    const id = this.conversationId();
    const key = this.deps.key();
    return id && key ? conversationHash(key, this.origin(), id) : null;
  }

  private trusted(e: Event): boolean {
    return this.deps.trusted ? this.deps.trusted(e) : e.isTrusted;
  }

  // --- send ---


  private readonly onKeyDown = (e: KeyboardEvent): void => {
    if (!this.trusted(e) || e.key !== 'Enter' || e.shiftKey || e.altKey || e.isComposing || e.keyCode === 229) return;
    const target = elementOf(e.target);
    if (!target || !this.recognised()) return;
    const c = this.page.composerOf(target);
    if (c) this.sent(stampOf(e, this.deps.now), c);
  };

  private readonly onClick = (e: MouseEvent): void => {
    const target = elementOf(e.target);
    if (!this.trusted(e) || !target || !this.recognised()) return;
    if (this.page.sendButtonOf(target)) {
      this.sent(stampOf(e, this.deps.now), this.page.composer());
      return;
    }
    const copy = this.page.copyButtonOf(target);
    if (copy) {
      const answer = this.page.answerOf(copy);
      if (answer) {
        this.lastCopy = this.deps.now();
        void this.reportCopy(stampOf(e, this.deps.now), copy, answer);
      }
    }
  };

  /** A send gesture: the prompt is read now (the site clears the composer right after) and reported once the send
   * is confirmed. */
  private sent(t: number, composer: Element | null): void {
    if (t - this.lastSend < this.timings.sendDebounce) return;
    const text = this.page.composerText(composer);
    if (text.trim() === '' && this.staged.length === 0) return; // nothing to send: the site ignores it too
    this.lastSend = t;
    if (this.prompt) {
      clearTimeout(this.prompt.timer);
      this.prompt = null;
    }
    const usersBefore = this.page.userMessages().length;
    this.prompt = { t, text, attachments: this.staged, usersBefore, values: this.deps.values(), confirmed: null, timer: setTimeout(() => this.promptTimeout(), this.timings.promptWait) };
    this.staged = [];
    this.watch();
  }

  /** The send is confirmed by a new user message (its count is the turn) or, when the adapter cannot find user
   * messages, by the composer emptying (partial: the turn is counted locally). */
  private checkPrompt(): void {
    const p = this.prompt;
    if (!p || p.confirmed !== null) return;
    const users = this.page.userMessages().length;
    if (users > p.usersBefore) {
      p.confirmed = users;
      if (this.state === 'partial') this.setHealth('ok');
    } else if (users === 0 && this.page.composerText().trim() === '') {
      p.confirmed = ++this.localTurns;
      this.setHealth('partial');
    }
    if (p.confirmed !== null) {
      this.startAnswer(p.confirmed);
      // a new chat gets its id in the URL a moment after the first send: wait for it (urlChanged / the timer)
      if (this.conversationId() !== null) void this.emitPrompt();
    }
  }

  private promptTimeout(): void {
    const p = this.prompt;
    if (!p) return;
    this.checkPrompt();
    if (p.confirmed !== null) void this.emitPrompt(); // confirmed, no conversation id after all: report without
    else {
      this.prompt = null; // never confirmed: probably not sent (an IME Enter, a blocked send)
      if (!this.answer) this.unwatch();
    }
  }

  private async emitPrompt(): Promise<void> {
    const p = this.prompt;
    if (!p || p.confirmed === null) return;
    this.prompt = null;
    clearTimeout(p.timer);
    const key = this.deps.key();
    const ai: AiFacts = { turn: p.confirmed, kind: classifyPrompt(p.text) };
    const conv = await this.conv();
    if (conv) ai.conv = conv;
    if (key && p.text.trim() !== '') ai.hash = await promptHash(key, p.text);
    if (p.values && this.deps.values() && p.text.trim() !== '') ai.text = p.text.slice(0, 1000);
    ai.attachments = await Promise.all(p.attachments.map(async (s) => {
      const a: AiAttachment = { kind: s.kind };
      if (key && s.name) a.nameHash = await nameHash(key, s.name);
      if (s.size !== undefined) a.size = s.size;
      if (s.mtime !== undefined) a.mtime = s.mtime;
      return a;
    }));
    if (this.answer && this.answer.turn === p.confirmed) this.answer.conv = conv;
    if (this.attached) this.deps.send('ai_prompt', p.t, { ai });
  }

  // --- answer ---

  private watch(): void {
    if (this.observing) return;
    this.observing = true;
    const root = this.page.doc.body ?? this.page.doc.documentElement;
    this.observer.observe(root, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ['data-is-streaming', 'aria-label', 'data-testid'] });
  }

  private unwatch(): void {
    if (!this.observing) return;
    this.observing = false;
    this.observer.disconnect();
  }

  private startAnswer(turn: number): void {
    this.endAnswer();
    const now = this.deps.now();
    this.answer = { turn, conv: null, started: now, lastChange: now, quiet: null, max: setTimeout(() => this.finishAnswer(true), this.timings.answerMax) };
    this.scheduleQuiet();
  }

  private endAnswer(): void {
    if (this.answer) {
      if (this.answer.quiet) clearTimeout(this.answer.quiet);
      clearTimeout(this.answer.max);
    }
    this.answer = null;
    if (!this.prompt) this.unwatch();
  }

  private lastCheck = 0;

  private onMutations(): void {
    if (!this.attached) return;
    const now = this.deps.now();
    if (this.prompt && this.prompt.confirmed === null && now - this.lastCheck >= 100) {
      this.lastCheck = now;
      this.checkPrompt();
    }
    if (this.answer) {
      this.answer.lastChange = now;
      this.scheduleQuiet();
    }
  }

  /** Streaming: the answer is checked once the page has been quiet for a while — not on every chunk. */
  private scheduleQuiet(): void {
    const a = this.answer;
    if (!a) return;
    if (a.quiet) clearTimeout(a.quiet);
    a.quiet = setTimeout(() => this.finishAnswer(false), this.timings.answerQuiet);
  }

  /** The answer of the pending turn: the last assistant message, when it follows the turn's user message. */
  private currentAnswer(turn: number): Element | null {
    const answers = this.page.assistantMessages();
    const last = answers[answers.length - 1];
    if (!last) return null;
    if (this.state === 'partial') return last;
    return this.page.turnOf(last) >= turn ? last : null;
  }

  private finishAnswer(timedOut: boolean): void {
    const a = this.answer;
    if (!a || !this.attached) return;
    a.quiet = null;
    const answer = this.currentAnswer(a.turn);
    const text = answer ? (answer.textContent ?? '').trim() : '';
    if (!timedOut && (!answer || text === '' || this.page.streaming(answer))) return; // not there or still writing: wait for the next quiet period
    const turn = a.turn;
    const t = a.lastChange;
    this.endAnswer();
    if (!answer || text === '') return;
    void this.conv().then((conv) => {
      const ai: AiFacts = { turn };
      if (conv) ai.conv = conv;
      if (this.attached) this.deps.send('ai_answer', t, { ai });
    });
  }

  // --- copy ---

  private readonly onCopy = (e: ClipboardEvent): void => {
    if (!this.trusted(e) || !this.recognised()) return;
    const now = this.deps.now();
    if (now - this.lastCopy < this.timings.copyDedup) return; // the copy button's own copy
    const sel = this.page.doc.getSelection?.();
    const node = sel && !sel.isCollapsed ? sel.anchorNode : null;
    const anchor = node ? (node.nodeType === 1 ? (node as Element) : node.parentElement) : null;
    if (!anchor) return;
    const answer = this.page.answerOf(anchor);
    // the whole selection must lie in that answer (a selection across turns is not "from turn n")
    const focus = sel?.focusNode ? (sel.focusNode.nodeType === 1 ? (sel.focusNode as Element) : sel.focusNode.parentElement) : null;
    if (!answer || !focus || !answer.contains(focus) || !answer.contains(anchor)) return;
    this.lastCopy = now;
    void this.reportCopy(stampOf(e, this.deps.now), answer, answer);
  };

  private async reportCopy(t: number, el: Element, answer: Element): Promise<void> {
    const turn = this.page.turnOf(answer);
    if (turn < 1) return;
    const ai: AiFacts = { turn };
    const conv = await this.conv();
    if (conv) ai.conv = conv;
    if (this.attached) this.deps.send('copy', t, { el: this.deps.describe(el), ai });
  }

  // --- attachments: names, sizes and times only, never contents ---

  private stage(files: ArrayLike<File> | null | undefined, kind: (f: File) => Staged['kind']): void {
    if (!files) return;
    for (let i = 0; i < files.length && this.staged.length < MAX_STAGED; i++) {
      const f = files[i];
      const s: Staged = { kind: kind(f) };
      if (typeof f.name === 'string' && f.name !== '') s.name = f.name;
      if (typeof f.size === 'number') s.size = f.size;
      if (typeof f.lastModified === 'number' && f.lastModified > 0) s.mtime = f.lastModified;
      this.staged.push(s);
    }
  }

  private readonly onChange = (e: Event): void => {
    const target = elementOf(e.target);
    if (!this.trusted(e) || !target || target.localName !== 'input' || (target.getAttribute('type') ?? '').toLowerCase() !== 'file') return;
    if (!this.recognised()) return;
    this.stage((target as HTMLInputElement).files, (f) => (isImage(f) ? 'image' : 'file'));
  };

  private readonly onDrop = (e: DragEvent): void => {
    if (!this.trusted(e) || !this.recognised()) return;
    this.stage(e.dataTransfer?.files, (f) => (isImage(f) ? 'image' : 'file'));
  };

  private readonly onPaste = (e: ClipboardEvent): void => {
    const target = elementOf(e.target);
    if (!this.trusted(e) || !target || !this.recognised() || !this.page.composerOf(target)) return;
    // a pasted image becomes clipboard_image (the recorder links it to the clipboard through the hook's paste);
    // pasted files (copied in Explorer) keep their kind
    this.stage(e.clipboardData?.files, (f) => (isImage(f) ? 'clipboard_image' : 'file'));
  };
}

const opts = { capture: true, passive: true } as const;

const isImage = (f: File) => typeof f.type === 'string' && f.type.startsWith('image/');

const elementOf = (t: EventTarget | null): Element | null => (t && (t as Node).nodeType === 1 ? (t as Element) : null);

/** Wall-clock time of a DOM event (as content.ts stamps). */
function stampOf(e: Event, now: () => number): number {
  return now() - (performance.now() - e.timeStamp);
}
