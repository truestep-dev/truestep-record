// Prompt classifier: keyword rules (ja / en) from the shared data file (repo-root shared/prompt-kinds.json), so the
// recorder's desktop sources classify the same way. Runs in the content script on the prompt text, which never
// leaves the page outside the value window: only the kind does.

import rules from '../../../shared/prompt-kinds.json' with { type: 'json' };

export type PromptKind = 'ocr' | 'transcribe' | 'translate' | 'summarize' | 'table' | 'extract' | 'code' | 'other';

export const PROMPT_KINDS: readonly PromptKind[] = ['ocr', 'transcribe', 'translate', 'summarize', 'table', 'extract', 'code', 'other'];

interface Rule {
  kind: PromptKind;
  ja: string[];
  en: string[];
}

const byKind = new Map<string, Rule>((rules.kinds as Rule[]).map((r) => [r.kind, r]));
const ordered: Rule[] = rules.order.map((k) => byKind.get(k)).filter((r): r is Rule => r !== undefined);

/** NFKC (full-width letters and digits become ASCII) and lower case. */
export function normalizeForClassify(text: string): string {
  return text.normalize('NFKC').toLowerCase();
}

/** An English term at the start of a word: the character before it is not an ASCII letter or digit (Japanese text
 * around it counts as a boundary: "pythonのコード", "このocrを"). */
function atWordStart(text: string, term: string): boolean {
  for (let i = text.indexOf(term); i >= 0; i = text.indexOf(term, i + 1)) {
    if (i === 0 || !/[a-z0-9]/.test(text[i - 1])) return true;
  }
  return false;
}

/** The kind of a prompt: the first kind (in the shared order) with a matching term, else `other`. */
export function classifyPrompt(text: string): PromptKind {
  const t = normalizeForClassify(text);
  if (t.trim() === '') return 'other';
  for (const r of ordered) {
    if (r.ja.some((term) => t.includes(normalizeForClassify(term)))) return r.kind;
    if (r.en.some((term) => atWordStart(t, normalizeForClassify(term)))) return r.kind;
  }
  return 'other';
}
