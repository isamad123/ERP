// Per-feature size budgets inside the totals (S1.78d item 9, CR-192): shared by web/apps/web/scripts/budget.mjs and mobile/scripts/budget.mjs.
// A budget file names each feature, the source paths that belong to it (regular expressions, first match wins) and its allowance. A source file that
// matches no feature fails the build, so a new module cannot ship without a budget line. Raising an allowance or a total is the product owner's decision.
// Usage: node build/feature-budget.mjs --self-test
import { pathToFileURL } from 'node:url';

export function featureOf(features, path) {
  for (const [name, f] of Object.entries(features)) if (f.match.some((m) => new RegExp(m).test(path))) return name;
  return null;
}

/** sources: [[path, { <measure>: number }]]. Returns the sum of each measure per feature and the paths no feature claims. */
export function attribute(features, sources) {
  const sizes = {};
  const unassigned = [];
  for (const [path, measures] of sources) {
    const name = featureOf(features, path);
    if (!name) { unassigned.push(path); continue; }
    sizes[name] ??= {};
    for (const [k, v] of Object.entries(measures)) sizes[name][k] = (sizes[name][k] ?? 0) + v;
  }
  return { sizes, unassigned };
}

/**
 * measures: [{ key, allowance, measured, unit, round }]. base: the sizes of the base build ({ <feature>: { <key>: n } }) or null, in which case the
 * committed "measured" figures are the comparison. Returns the printed table lines and the failures.
 */
export function check(features, measures, result, base) {
  const failures = [];
  if (result.unassigned.length) {
    failures.push(`${result.unassigned.length} source file(s) belong to no feature in the budget file (add them to a feature): ${result.unassigned.slice(0, 5).join(', ')}${result.unassigned.length > 5 ? ', …' : ''}`);
  }
  const lines = [`feature sizes (change against ${base ? 'the base build' : 'the figures committed in the budget file'}):`];
  const changed = [];
  for (const [name, f] of Object.entries(features)) {
    const cells = [];
    for (const m of measures) {
      const size = round(result.sizes[name]?.[m.key] ?? 0, m.round);
      const before = base ? round(base[name]?.[m.key] ?? 0, m.round) : f[m.measured] ?? 0;
      const delta = round(size - before, m.round);
      const allowance = f[m.allowance];
      if (allowance === undefined) failures.push(`feature ${name} has no ${m.allowance} in the budget file`);
      else if (size > allowance) failures.push(`feature ${name}: ${size} ${m.unit}, over its allowance of ${allowance} ${m.unit} (${m.key}; added ${round(size - allowance, m.round)} ${m.unit} too many)`);
      cells.push(`${m.key} ${String(size).padStart(8)} / ${String(allowance).padStart(8)} ${m.unit} (${delta >= 0 ? '+' : ''}${delta})`);
      if (delta !== 0) changed.push(`${name} ${delta > 0 ? '+' : ''}${delta} ${m.unit} ${m.key}`);
    }
    lines.push(`  ${name.padEnd(22)} ${cells.join('   ')}`);
  }
  lines.push(changed.length ? `this change adds: ${changed.join(', ')}` : 'this change adds: nothing (no feature changed size)');
  return { lines, failures };
}

export function round(n, digits = 0) { const f = 10 ** digits; return Math.round(n * f) / f; }

function selfTest() {
  const assert = (ok, what) => { if (!ok) { console.error(`feature-budget self-test FAILED: ${what}`); process.exit(1); } };
  const features = { pay: { match: ['^pay/'], allowanceKb: 10, measuredKb: 9 }, shared: { match: ['^lib/'], allowanceKb: 5, measuredKb: 4 } };
  const measures = [{ key: 'gz', allowance: 'allowanceKb', measured: 'measuredKb', unit: 'KB', round: 1 }];
  const ok = check(features, measures, attribute(features, [['pay/a', { gz: 9.5 }], ['lib/b', { gz: 4 }]]), null);
  assert(ok.failures.length === 0, 'a build inside its allowances passes');
  assert(ok.lines.at(-1) === 'this change adds: pay +0.5 KB gz', 'what a change added is printed');
  const over = check(features, measures, attribute(features, [['pay/a', { gz: 10.4 }]]), null);
  assert(over.failures.length === 1 && over.failures[0].includes('pay: 10.4 KB'), 'a feature over its allowance fails with the number');
  const unknown = check(features, measures, attribute(features, [['new/x', { gz: 1 }]]), null);
  assert(unknown.failures.some((f) => f.includes('new/x')), 'a file of no feature fails');
  const based = check(features, measures, attribute(features, [['pay/a', { gz: 9 }]]), { pay: { gz: 8 } });
  assert(based.lines.at(-1).includes('pay +1 KB'), 'the base build is the comparison when given');
  console.log('feature-budget self-test passed');
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href && process.argv.includes('--self-test')) selfTest();
