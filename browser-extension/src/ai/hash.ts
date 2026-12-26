// Keyed hashes of AI-chat facts, exactly as the recorder computes them (src/Truestep.Record.Browser/AiHash.cs; both run the
// vectors in test/vectors/ai-hash.json): HMAC-SHA256 under the key the recorder sends in the policy, first 16 bytes as
// lower-case hex. Without a key there is no hash at all — never an unkeyed one.

/** The white space collapsed in a prompt (the same explicit set as AiHash.cs, not the engine's `\s`). */
const WS = /[\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]+/g;

/** NFC, white-space runs as one space, trimmed (spaces only). */
export function normalizePrompt(text: string): string {
  return text.normalize('NFC').replace(WS, ' ').replace(/^ +| +$/g, '');
}

/** The hash key as a non-extractable WebCrypto key, or null for a missing / malformed key (16–64 bytes, base64). */
export async function importHashKey(base64: string | null | undefined): Promise<CryptoKey | null> {
  if (typeof base64 !== 'string' || base64.length === 0 || base64.length > 128) return null;
  let bin: string;
  try {
    bin = atob(base64);
  } catch {
    return null;
  }
  const raw = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) raw[i] = bin.charCodeAt(i);
  if (raw.length < 16 || raw.length > 64) return null;
  try {
    return await crypto.subtle.importKey('raw', raw, { name: 'HMAC', hash: 'SHA-256' }, false, ['sign']);
  } catch {
    return null;
  }
}

export async function hmacHex(key: CryptoKey, text: string): Promise<string> {
  const mac = new Uint8Array(await crypto.subtle.sign('HMAC', key, new TextEncoder().encode(text)));
  let hex = '';
  for (let i = 0; i < 16; i++) hex += mac[i].toString(16).padStart(2, '0');
  return hex;
}

export const promptHash = (key: CryptoKey, text: string) => hmacHex(key, normalizePrompt(text));
/** `site` is the origin (https://chatgpt.com), `id` the conversation id from the URL. */
export const conversationHash = (key: CryptoKey, site: string, id: string) => hmacHex(key, `${site}|${id}`);
/** The file name only (no folder), NFC. */
export const nameHash = (key: CryptoKey, fileName: string) => hmacHex(key, fileName.normalize('NFC'));
