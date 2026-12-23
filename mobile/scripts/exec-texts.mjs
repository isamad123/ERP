#!/usr/bin/env node
// The executive indicators' names and definitions on the phone (slice S1.69d item 21; FR-HRM-WSP-31): the phone shows the very words the server's catalogue gives each indicator, so the explanation of a
// figure cannot drift from the calculation. This writes `packages/i18n/messages/execDefinitions.{en,ur}.json` (`ws.exec.<code>.name|definition`) from the HR module's `reports.{en,ur}.json`
// (`reports.exec.<code>.name|definition`); `--check` fails when the written files differ. Usage: node scripts/exec-texts.mjs [--check]
import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const server = join(root, '..', 'src', 'Modules', 'Hrm', 'Erp.Hrm.Contracts', 'Reports', 'Localization');
let drift = false;
for (const lang of ['en', 'ur']) {
  const source = JSON.parse(readFileSync(join(server, `reports.${lang}.json`), 'utf8'));
  const out = {};
  for (const [key, text] of Object.entries(source)) {
    const m = /^reports\.exec\.([a-z_]+)\.(name|definition)$/.exec(key);
    if (m) out[`ws.exec.${m[1]}.${m[2]}`] = text;
  }
  const target = join(root, 'packages', 'i18n', 'messages', `execDefinitions.${lang}.json`);
  const text = `${JSON.stringify(out, null, 2)}\n`;
  let current = '';
  try { current = readFileSync(target, 'utf8'); } catch { /* first run */ }
  if (current !== text) {
    if (process.argv.includes('--check')) drift = true;
    else writeFileSync(target, text);
  }
}
if (drift) {
  console.error('exec-texts: the phone texts of the executive indicators differ from the server catalogue; run node scripts/exec-texts.mjs');
  process.exit(1);
}
