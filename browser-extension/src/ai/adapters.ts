// Site adapters for AI chats: where a site keeps its composer, send / stop / copy buttons and its user and assistant
// messages. The sites change their markup often, so every adapter lists several selectors (stable attributes first:
// data-testid, data-message-author-role, aria-label, custom element names) and the generic fallbacks below follow.
// When an adapter cannot find the composer, the page is "unrecognised" and nothing AI-specific is reported.
// Read-only: adapters only query the DOM.

export interface SiteAdapter {
  /** Short site name for health reports. */
  id: string;
  hosts: string[];
  /** Path patterns whose first group is the conversation id. */
  conversation: RegExp[];
  composer: string[];
  send: string[];
  stop: string[];
  user: string[];
  assistant: string[];
  copy: string[];
  /** Containers of one turn (a prompt and / or its answer), when the copy button lives outside the message. */
  turn: string[];
  /** Site-specific "still streaming" signal of an answer: true / false, or null when the site has none. */
  streaming?: (answer: Element) => boolean | null;
}

export const ADAPTERS: SiteAdapter[] = [
  {
    id: 'chatgpt',
    hosts: ['chatgpt.com', 'chat.openai.com'],
    conversation: [/^\/(?:g\/[^/]+\/)?c\/([A-Za-z0-9-]{8,})/],
    composer: ['#prompt-textarea', 'form [contenteditable="true"]', 'form textarea'],
    send: ['button[data-testid="send-button"]', '#composer-submit-button'],
    stop: ['button[data-testid="stop-button"]'],
    user: ['[data-message-author-role="user"]'],
    assistant: ['[data-message-author-role="assistant"]'],
    copy: ['button[data-testid="copy-turn-action-button"]'],
    turn: ['article[data-testid^="conversation-turn-"]', '[data-testid^="conversation-turn-"]'],
  },
  {
    id: 'claude',
    hosts: ['claude.ai'],
    conversation: [/^\/chat\/([A-Za-z0-9-]{8,})/],
    composer: ['[data-testid="chat-input"] [contenteditable="true"]', '[data-testid="chat-input"]', 'div.ProseMirror[contenteditable="true"]', 'fieldset [contenteditable="true"]'],
    send: ['button[aria-label="Send message"]', 'button[aria-label="Send Message"]', 'button[aria-label="メッセージを送信"]'],
    stop: ['button[aria-label="Stop response"]', 'button[aria-label="Stop Response"]', 'button[aria-label="応答を停止"]'],
    user: ['[data-testid="user-message"]'],
    assistant: ['[data-is-streaming]', '.font-claude-message', '.font-claude-response'],
    copy: ['button[data-testid="action-bar-copy"]'],
    turn: ['[data-test-render-count]'],
    streaming: (answer) => {
      const s = answer.closest('[data-is-streaming]')?.getAttribute('data-is-streaming');
      return s === 'true' ? true : s === 'false' ? false : null;
    },
  },
  {
    id: 'gemini',
    hosts: ['gemini.google.com'],
    conversation: [/^\/(?:u\/\d+\/)?app\/([A-Za-z0-9_-]{8,})/, /^\/(?:u\/\d+\/)?gem\/[^/]+\/([A-Za-z0-9_-]{8,})/],
    composer: ['rich-textarea [contenteditable="true"]', '.ql-editor[contenteditable="true"]'],
    send: ['button.send-button', 'button[aria-label="Send message"]', 'button[aria-label="プロンプトを送信"]'],
    stop: ['button.send-button.stop', 'button[aria-label="Stop response"]', 'button[aria-label="回答を停止"]'],
    user: ['user-query'],
    assistant: ['model-response'],
    copy: ['copy-button button', 'button[data-test-id="copy-button"]'],
    turn: ['.conversation-container'],
  },
  {
    id: 'copilot',
    hosts: ['copilot.microsoft.com'],
    conversation: [/^\/chats\/([A-Za-z0-9_-]{8,})/],
    composer: ['textarea#userInput', 'textarea[data-testid="composer-input"]'],
    send: ['button[data-testid="submit-button"]', 'button[aria-label="Submit message"]', 'button[aria-label="メッセージを送信"]'],
    stop: ['button[data-testid="stop-button"]', 'button[aria-label="Interrupt message"]', 'button[aria-label="Stop responding"]'],
    user: ['[data-content="user-message"]'],
    assistant: ['[data-content="ai-message"]'],
    copy: ['button[data-testid="copy-message-button"]', 'button[data-testid="copy-ai-message-button"]'],
    turn: [],
  },
];

/** The adapter for a host name, or null (not an AI chat the probe knows). */
export function adapterFor(host: string): SiteAdapter | null {
  const h = host.toLowerCase().replace(/\.$/, '');
  return ADAPTERS.find((a) => a.hosts.includes(h)) ?? null;
}

// generic fallbacks, tried after the site's own selectors
const GENERIC_COMPOSER = ['[contenteditable="true"][role="textbox"]', 'textarea[aria-label]', 'main textarea'];
const SEND_LABEL = /^(send|submit)\b|送信/i;
const STOP_LABEL = /^(stop|interrupt)\b|停止|中断/i;
const COPY_LABEL = /^copy\b|コピー/i;

const label = (el: Element) => (el.getAttribute('aria-label') ?? el.getAttribute('title') ?? '').trim();

function first(root: ParentNode, selectors: string[]): Element | null {
  for (const s of selectors) {
    try {
      const el = root.querySelector(s);
      if (el) return el;
    } catch {
      // a selector this engine does not support: skip it
    }
  }
  return null;
}

function all(root: ParentNode, selectors: string[]): Element[] {
  for (const s of selectors) {
    try {
      const list = root.querySelectorAll(s);
      if (list.length > 0) return Array.from(list);
    } catch {
      // skip
    }
  }
  return [];
}

function closestOf(el: Element, selectors: string[]): Element | null {
  for (const s of selectors) {
    try {
      const c = el.closest(s);
      if (c) return c;
    } catch {
      // skip
    }
  }
  return null;
}

/** A read-only view of one chat page through its adapter. */
export class ChatPage {
  readonly adapter: SiteAdapter;
  readonly doc: Document;

  constructor(adapter: SiteAdapter, doc: Document) {
    this.adapter = adapter;
    this.doc = doc;
  }

  composer(): Element | null {
    return first(this.doc, this.adapter.composer) ?? first(this.doc, GENERIC_COMPOSER);
  }

  /** The composer that contains `el` (the event target), or null. */
  composerOf(el: Element): Element | null {
    const c = this.composer();
    return c && (c === el || c.contains(el)) ? c : null;
  }

  /** The composer's text, read only to classify and hash (and inside the value window, to send). */
  composerText(c: Element | null = this.composer()): string {
    if (!c) return '';
    if (c.localName === 'textarea' || c.localName === 'input') return (c as HTMLTextAreaElement).value ?? '';
    const inner = (c as HTMLElement).innerText;
    return typeof inner === 'string' ? inner : (c.textContent ?? '');
  }

  /** The send button `el` is in (a click target), or null; a stop button is never a send button. */
  sendButtonOf(el: Element): Element | null {
    const own = closestOf(el, this.adapter.send);
    if (own && !this.isStop(own)) return own;
    const b = el.closest('button, [role="button"]');
    return b && SEND_LABEL.test(label(b)) && !this.isStop(b) ? b : null;
  }

  isStop(b: Element): boolean {
    return this.adapter.stop.some((s) => {
      try {
        return b.matches(s);
      } catch {
        return false;
      }
    }) || STOP_LABEL.test(label(b));
  }

  /** A stop button is shown: an answer is streaming. */
  stopShown(): boolean {
    if (first(this.doc, this.adapter.stop)) return true;
    const buttons = this.doc.querySelectorAll('button[aria-label]');
    for (let i = 0; i < buttons.length && i < 200; i++) if (STOP_LABEL.test(label(buttons[i]))) return true;
    return false;
  }

  userMessages(): Element[] {
    return all(this.doc, this.adapter.user);
  }

  assistantMessages(): Element[] {
    return all(this.doc, this.adapter.assistant);
  }

  /** The copy button `el` is in, when it is one (site selector, or a button labelled "Copy" / "コピー"). */
  copyButtonOf(el: Element): Element | null {
    const own = closestOf(el, this.adapter.copy);
    if (own) return own;
    const b = el.closest('button, [role="button"]');
    return b && COPY_LABEL.test(label(b)) ? b : null;
  }

  /** The assistant message `el` belongs to: the message around it, else the assistant message of its turn
   * container, else (a copy button below its answer) the last assistant message before it — unless a user message
   * comes in between. */
  answerOf(el: Element): Element | null {
    const own = closestOf(el, this.adapter.assistant);
    if (own) return own;
    if (closestOf(el, this.adapter.user)) return null;
    const turn = closestOf(el, this.adapter.turn);
    if (turn) {
      const inner = first(turn, this.adapter.assistant);
      if (inner) return inner;
    }
    const before = (n: Element) => (n.compareDocumentPosition(el) & 4) !== 0; // el follows n
    const answers = this.assistantMessages().filter(before);
    const last = answers[answers.length - 1];
    if (!last) return null;
    const userBetween = this.userMessages().some((u) => before(u) && (last.compareDocumentPosition(u) & 4) !== 0);
    return userBetween ? null : last;
  }

  /** 1-based turn of an answer: the number of user messages before it (else its position among the answers). */
  turnOf(answer: Element): number {
    const users = this.userMessages().filter((u) => (u.compareDocumentPosition(answer) & 4) !== 0).length;
    if (users > 0) return users;
    const idx = this.assistantMessages().indexOf(answer);
    return idx >= 0 ? idx + 1 : 0;
  }

  /** The conversation id in a path, or null (a new chat before the site assigned one). */
  conversationId(pathname: string): string | null {
    for (const re of this.adapter.conversation) {
      const m = re.exec(pathname);
      if (m) return m[1];
    }
    return null;
  }

  /** The answer is still being written (site signal, else the stop button). */
  streaming(answer: Element | null): boolean {
    const s = answer && this.adapter.streaming ? this.adapter.streaming(answer) : null;
    return s ?? this.stopShown();
  }
}
