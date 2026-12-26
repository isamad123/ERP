#!/usr/bin/env node
// Size budget gate (S1.65a item 5; FR-UX-PRF-01 "budgets are enforced in CI by bundle size checks"). Fails when the production bundle, or a release
// package named with --package, is larger than mobile/budget.json allows; with --features (S1.78d) also when a feature is over its own allowance.
// Usage: node scripts/budget.mjs [--package <file.apk>] [--features [--base <size-report.json of the base build>]]
import { appendFileSync, existsSync, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { attribute, check } from '../../build/feature-budget.mjs';
import { REPORT, sources } from './feature-sizes.mjs';
import { bundleProblems } from './left-out-check.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const budget = JSON.parse(readFileSync(join(root, 'budget.json'), 'utf8'));
const failures = [];
// R-1411: 3.3 MB is the hard stop of Release 1.1; the budget of the Hermes bundle may never pass it.
if (budget.hermesBundleBytes > budget.ceilingBytes) failures.push(`the budget of ${budget.hermesBundleBytes} bytes is over the ceiling of ${budget.ceilingBytes} (R-1411)`);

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

if (process.argv.includes('--features')) {
  const baseAt = process.argv.indexOf('--base');
  const basePath = baseAt > 0 ? process.argv[baseAt + 1] : process.env.SIZE_BASE;
  const base = basePath && existsSync(basePath) ? JSON.parse(readFileSync(basePath, 'utf8')) : null;
  const result = attribute(budget.features, sources());
  const hermes = bundles.length === 1 ? statSync(join(js, bundles[0])).size : 0;
  const features = check(budget.features, [
    { key: 'js', allowance: 'allowanceJs', measured: 'measuredJs', unit: 'B', round: 0 },
    { key: 'texts', allowance: 'allowanceTexts', measured: 'measuredTexts', unit: 'B', round: 0 },
  ], result, base?.features);
  failures.push(...features.failures);
  // S1.81e (R-2261): nothing in the bundle asks for a component of React Native that a release leaves out.
  const modules = Object.keys(JSON.parse(readFileSync(REPORT, 'utf8')).sources).map((p) => join(root, p.replace(/^.*?\/(?=(node_modules|apps|packages)\/)/, ''))).filter(existsSync);
  const missing = bundleProblems(modules);
  failures.push(...missing);
  if (!missing.length) console.log(`components left out of React Native: none is asked for by the ${modules.length} modules of the bundle`);
  writeFileSync(join(root, 'apps', 'app', 'dist', 'size-features.json'), JSON.stringify({ hermesBytes: hermes, features: result.sizes }, null, 2) + '\n');
  const change = base ? ` (${hermes - base.hermesBytes >= 0 ? '+' : ''}${hermes - base.hermesBytes} B against the base build)` : '';
  const report = [...features.lines, `Hermes bundle: ${hermes} B of ${budget.hermesBundleBytes}${change}, ceiling ${budget.ceilingBytes}`].join('\n');
  console.log(report);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `### App size\n\n\`\`\`\n${report}\n\`\`\`\n`);
}

if (failures.length) { console.error('size budget FAILED:\n  ' + failures.join('\n  ')); process.exit(1); }
console.log('size budget passed');
