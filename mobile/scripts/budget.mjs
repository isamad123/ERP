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
}

const at = process.argv.indexOf('--package');
if (at > 0) {
  const size = statSync(process.argv[at + 1]).size;
  console.log(`release package: ${size} bytes (budget ${budget.releaseApkBytesPerAbi} per ABI)`);
  if (size > budget.releaseApkBytesPerAbi) failures.push(`the release package is ${size} bytes, over the budget of ${budget.releaseApkBytesPerAbi}`);
}

if (failures.length) { console.error('size budget FAILED:\n  ' + failures.join('\n  ')); process.exit(1); }
console.log('size budget passed');
