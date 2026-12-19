#!/usr/bin/env node
// Size budget gate (S1.65a item 5; FR-UX-PRF-01 "budgets are enforced in CI by bundle size checks"). Fails when the production bundle, or a release
// package named with --package, is larger than mobile/budget.json allows. Usage: node scripts/budget.mjs [--package <file.apk>]
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const budget = JSON.parse(readFileSync(join(root, 'budget.json'), 'utf8'));
const failures = [];

const js = join(root, 'apps', 'app', 'dist', '_expo', 'static', 'js', 'android');
const bundles = readdirSync(js).filter((f) => f.endsWith('.hbc'));
if (bundles.length !== 1) failures.push(`expected one Hermes bundle in ${js}, found ${bundles.length}; run "pnpm bundle" first`);
else {
  const size = statSync(join(js, bundles[0])).size;
  console.log(`Hermes bundle: ${size} bytes (budget ${budget.hermesBundleBytes})`);
  if (size > budget.hermesBundleBytes) failures.push(`the Hermes bundle is ${size} bytes, over the budget of ${budget.hermesBundleBytes}`);
  // S1.78c item 6 (CR-171): the texts are asset files read at start; none may be compiled back into the bundle (English stored as Latin-1, Urdu as UTF-16 by Hermes).
  const hbc = readFileSync(join(js, bundles[0]));
  const generated = join(root, 'packages', 'i18n', 'src', 'generated');
  const compiledIn = [];
  for (const [language, encoding, min] of [['en', 'latin1', 40], ['ur', 'utf16le', 20]]) {
    const texts = Object.values(JSON.parse(readFileSync(join(generated, `${language}.catalog`), 'utf8'))).filter((t) => t.length >= min && (language !== 'en' || /^[\x20-\x7e]*$/.test(t)));
    const found = texts.filter((t) => hbc.includes(Buffer.from(t, encoding)));
    if (found.length) compiledIn.push(`${found.length} ${language} texts, for example "${found[0].slice(0, 40)}"`);
  }
  if (compiledIn.length) failures.push(`catalogue texts are compiled into the Hermes bundle (they must stay asset files, S1.78c): ${compiledIn.join('; ')}`);
  else console.log('catalogue texts: none in the Hermes bundle (asset files)');
}

const at = process.argv.indexOf('--package');
if (at > 0) {
  const size = statSync(process.argv[at + 1]).size;
  console.log(`release package: ${size} bytes (budget ${budget.releaseApkBytesPerAbi} per ABI)`);
  if (size > budget.releaseApkBytesPerAbi) failures.push(`the release package is ${size} bytes, over the budget of ${budget.releaseApkBytesPerAbi}`);
}

if (failures.length) { console.error('size budget FAILED:\n  ' + failures.join('\n  ')); process.exit(1); }
console.log('size budget passed');
