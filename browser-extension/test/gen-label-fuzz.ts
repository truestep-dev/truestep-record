// Generates test/vectors/label-fuzz.json: a fixed-seed corpus of label-like strings (URL pieces, Japanese text,
// astral, zero-width and combining characters, full-width forms, whitespace of every kind) with the extension's
// reduction of each. The extension's tests and the recorder's (UrlReducer.ReduceUrlsIn) both check every entry,
// idempotence and time, so the two reducers cannot drift apart. Regenerate after an intended change of the rule:
//   node test/gen-label-fuzz.ts
import { writeFileSync } from 'node:fs';
import { reduceUrlsIn } from '../src/url.ts';

let seed = 0x5eed1234;
function rnd(n: number): number {
  // xorshift32: the same sequence on every machine
  seed ^= seed << 13;
  seed >>>= 0;
  seed ^= seed >>> 17;
  seed ^= seed << 5;
  seed >>>= 0;
  return seed % n;
}

const pieces = [
  'https://', 'http://', 'HTTPS://', 'ｈｔｔｐｓ：／／', 'http:/', 'http:\\\\', '//', 'ftp://', 'file:///C:/', 'edge://', 'mailto:',
  'javascript:', 'data:image/png;base64,', 'blob:', 'view-source:', 'about:', 'x.com', 'example.co.jp', 'bit.ly', 'localhost',
  'LOCALHOST', '10.0.0.1', '192.168.1.0', '[::1]', ':8080', '/', '\\', '/orders', '/48213', '/users/', '/a b', '?', '#', '#/',
  '&', ';', '=', '%3F', '%3D', '%23', '%zz', '%E3%81', 'token=SECRET', 'q=sato taro', '@', 'user:pw@', 'admin:p@ss@',
  ' ', '  ', '\t', '\n', '\r\n', '\u00a0', '\u3000', '\u2028', '\u0085', '\ufeff', '\u200b', '\u200d', '\u00ad', '\u2060',
  ' - ', ' | ', ' – ', ' — ', '"', "'", '<', '>', '(', ')', '）', '」', '、', '。', '…', '受注', '管理', '東京.大阪', '株式会社',
  '例え', 'テスト', '𠮷野家', '😀', 'é', 'e\u0301', '\u0301', 'İ', 'K', 'ß', 'ｃｏｍ', '١٢', 'א', '.', '..', '-', '_',
  'README.md', 'main.py', 'Node.js', 'v1.2', '3/4', 'C:\\Users\\taro', 'Microsoft Edge', 'Profile 1', 'and 1 more page',
  'abcdef0123456789abcdef', 'Zx9kQ2mNpL', '\ufe56', 'Re: ', '10:30', 'admin:hunter2@', 'intranet/', 'server01:8080/', "O'Brien&", '#案件=', 'AbCdEfGhIjKlMnOpQrStUv', 'node_modules/@types/', 'taro:hunter2@', 'taro:hunter 2@', 'Meeting:10:30@', '社内サーバ', '「', '{', '`', 'report final v2.pdf', 'sato@example.com', 'xn--', '.jp', '.example',
];

const inputs: string[] = [];
for (let n = 0; n < 2000; n++) {
  let s = '';
  const parts = 1 + rnd(14);
  for (let k = 0; k < parts; k++) s += pieces[rnd(pieces.length)];
  inputs.push(s);
}
const entries = inputs.map((i) => ({ in: i, out: reduceUrlsIn(i) }));
writeFileSync(new URL('./vectors/label-fuzz.json', import.meta.url), '[\n' + entries.map((e) => '  ' + JSON.stringify(e)).join(',\n') + '\n]\n');
console.log(`${entries.length} entries`);
