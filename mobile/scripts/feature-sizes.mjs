#!/usr/bin/env node
// The app's size by feature (S1.78d item 9): [source path, { js | texts: bytes }] pairs. "js" is the minified JavaScript of the export that size-report.mjs
// makes (apps/app/dist/size-report.json); "texts" is the size of each feature's own catalogue files, which ship as assets outside the Hermes bundle.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
export const REPORT = join(root, 'apps', 'app', 'dist', 'size-report.json');

export function sources() {
  if (!existsSync(REPORT)) throw new Error(`no ${REPORT}: run "node scripts/size-report.mjs --json apps/app/dist/size-report.json" first`);
  const js = Object.entries(JSON.parse(readFileSync(REPORT, 'utf8')).sources)
    .map(([path, bytes]) => [path.includes('node_modules/') ? path : path.replace(/^.*?\/(?=(apps|packages)\/)/, '').replace(/^\//, ''), { js: bytes }]);
  const messages = join(root, 'packages', 'i18n', 'messages');
  const texts = readdirSync(messages).filter((f) => f.endsWith('.json'))
    .map((f) => [`packages/i18n/messages/${f}`, { texts: Buffer.byteLength(JSON.stringify(JSON.parse(readFileSync(join(messages, f), 'utf8'))), 'utf8') }]);
  return [...js, ...texts];
}
