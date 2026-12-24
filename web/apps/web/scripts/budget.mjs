#!/usr/bin/env node
// Performance budgets of spec 13 section 22 (FR-UX-PRF-01; slice S1.12a): the shell script (every script index.html
// loads at start) under 300 KB compressed, every other script chunk (a route loaded on demand) under 200 KB compressed,
// and (S1.78d) an allowance per feature module inside that, from ../budget.json. Run after `vite build`; fails the build
// when a budget is exceeded. Usage: node budget.mjs [dist] [--base <size-report.json of the base build>]
import { appendFileSync, existsSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { gzipSync } from 'node:zlib';
import { attribute, check, round } from '../../../../build/feature-budget.mjs';

const app = join(import.meta.dirname, '..');
const baseAt = process.argv.indexOf('--base');
const basePath = baseAt > 0 ? process.argv[baseAt + 1] : process.env.SIZE_BASE;
const dist = process.argv[2] && !process.argv[2].startsWith('--') ? process.argv[2] : join(app, 'dist');
const budget = JSON.parse(readFileSync(join(app, 'budget.json'), 'utf8'));
const SHELL_KB = budget.shellKb;
const ROUTE_KB = budget.routeKb;
const kb = (file) => gzipSync(readFileSync(join(dist, file)), { level: 9 }).length / 1024;

const scriptsOf = (page) => [...readFileSync(join(dist, page), 'utf8').matchAll(/(?:src|href)="\/(assets\/[^"]+\.js)"/g)].map((m) => m[1]);
const shell = scriptsOf('index.html');
// Slice S1.17a: the vendor console is a page of its own (platform.html); its start-up scripts get the same budget.
const consoleShell = scriptsOf('platform.html');
// Slice S1.72e: the anonymous-report page is a page of its own too, opened on a reporter's own phone.
const reportShell = scriptsOf('report.html');
const chunks = readdirSync(join(dist, 'assets')).filter((f) => f.endsWith('.js')).map((f) => `assets/${f}`);
const shellKb = shell.reduce((sum, f) => sum + kb(f), 0);
const consoleKb = consoleShell.reduce((sum, f) => sum + kb(f), 0);
const reportKb = reportShell.reduce((sum, f) => sum + kb(f), 0);
const failures = [];
if (shell.length === 0) failures.push('index.html loads no script (build broken?)');
if (shellKb > SHELL_KB) failures.push(`shell scripts ${shellKb.toFixed(1)} KB compressed, budget ${SHELL_KB} KB`);
if (consoleShell.length === 0) failures.push('platform.html loads no script (build broken?)');
if (consoleKb > SHELL_KB) failures.push(`console start-up scripts ${consoleKb.toFixed(1)} KB compressed, budget ${SHELL_KB} KB`);
if (reportShell.length === 0) failures.push('report.html loads no script (build broken?)');
if (reportKb > SHELL_KB) failures.push(`report page start-up scripts ${reportKb.toFixed(1)} KB compressed, budget ${SHELL_KB} KB`);
for (const chunk of chunks.filter((c) => !shell.includes(c) && !consoleShell.includes(c) && !reportShell.includes(c))) {
  const size = kb(chunk);
  if (size > ROUTE_KB) failures.push(`${chunk} ${size.toFixed(1)} KB compressed, budget ${ROUTE_KB} KB`);
}
// S1.78d item 9: what each feature module adds, against its allowance (vite.config writes size-stats.json beside the build).
const stats = JSON.parse(readFileSync(join(app, 'size-stats.json'), 'utf8'));
const result = attribute(budget.features, Object.entries(stats).map(([path, bytes]) => [path, { gz: bytes / 1024 }]));
const base = basePath && existsSync(basePath) ? JSON.parse(readFileSync(basePath, 'utf8')) : null;
const features = check(budget.features, [{ key: 'gz', allowance: 'allowanceKb', measured: 'measuredKb', unit: 'KB', round: 1 }], result, base?.features);
failures.push(...features.failures);
writeFileSync(join(app, 'size-report.json'), JSON.stringify({ shellKb: round(shellKb, 1), features: result.sizes }, null, 2) + '\n');
const shellChange = base ? ` (${shellKb - base.shellKb >= 0 ? '+' : ''}${round(shellKb - base.shellKb, 1)} KB against the base build)` : '';
const report = [...features.lines, `shell: ${shellKb.toFixed(1)} KB${shellChange}`].join('\n');
console.log(report);
if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `### Web size\n\n\`\`\`\n${report}\n\`\`\`\n`);

console.log(`Shell: ${shell.length} script(s), ${shellKb.toFixed(1)} KB compressed (budget ${SHELL_KB} KB); console: ${consoleShell.length} script(s), ${consoleKb.toFixed(1)} KB; report page: ${reportShell.length} script(s), ${reportKb.toFixed(1)} KB; ${chunks.length - shell.length} other chunk(s) (budget ${ROUTE_KB} KB each).`);
if (failures.length > 0) {
  console.error('Performance budget FAILED (spec 13 FR-UX-PRF-01):');
  for (const f of failures) console.error('  - ' + f);
  process.exit(1);
}
console.log('Performance budgets passed.');
