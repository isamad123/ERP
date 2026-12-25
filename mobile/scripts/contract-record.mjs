#!/usr/bin/env node
// Freezes the calls of a mobile release (slice S1.76a Build item 3; tests/Contracts/mobile/README.md): `pnpm contract:record [--release 1.1] [scenario …]`. Runs the contract scenarios twice against the real
// server, the second time on a test calendar nine days later, and writes what the two runs have in common to tests/Contracts/mobile/<release>. Needs the solution built and PostgreSQL (CLAUDE.md, Commands).
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const mobile = join(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
const at = args.indexOf('--release');
const release = at >= 0 ? args.splice(at, 2)[1] : '1.1';
if (!/^\d+\.\d+$/.test(release ?? '')) throw new Error('--release names a release, for example 1.2');
const work = mkdtempSync(join(tmpdir(), 'contract-'));
try {
  for (const [folder, days] of [['first', '0'], ['second', '9']]) {
    const run = spawnSync('dotnet', ['test', '--project', 'tests/Erp.IntegrationTests', '--no-build', '--filter-namespace', 'Erp.IntegrationTests.Mobile', '--filter-not-trait', 'Suite=MobileAssurance'],
      { cwd: join(mobile, '..'), stdio: 'inherit', env: { ...process.env, CONTRACT_FREEZE_TO: join(work, folder), ERP_TEST_CLOCK_SHIFT_DAYS: days } });
    if (run.status !== 0) process.exit(run.status ?? 1);
  }
  execFileSync('node', ['--experimental-transform-types', '--no-warnings', 'tests/replay/merge.ts', join(work, 'first'), join(work, 'second'), join('..', 'tests', 'Contracts', 'mobile', release), ...args],
    { cwd: mobile, stdio: 'inherit' });
} finally {
  rmSync(work, { recursive: true, force: true });
}
