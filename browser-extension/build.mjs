// Bundles the extension into dist/ (load it as an unpacked extension). No network, no remote code.
import { build } from 'esbuild';
import { cpSync, mkdirSync, rmSync } from 'node:fs';

rmSync('dist', { recursive: true, force: true });
mkdirSync('dist');
await build({
  entryPoints: {
    background: 'src/background.ts',
    content: 'src/content.ts',
    'dialogs-main': 'src/dialogs-main.ts',
    options: 'src/options.ts',
  },
  bundle: true,
  format: 'iife',
  target: 'chrome111',
  outdir: 'dist',
  legalComments: 'none',
  logLevel: 'info',
});
cpSync('manifest.json', 'dist/manifest.json');
cpSync('options.html', 'dist/options.html');
