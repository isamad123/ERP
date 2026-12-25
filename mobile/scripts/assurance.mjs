#!/usr/bin/env node
// The mobile assurance suites in one command (slice S1.76a; docs/runbooks/mobile-assurance.md): `pnpm assurance` runs the offline matrix and the replay of the frozen contracts against the real API host and
// PostgreSQL with the client layer of this working tree, then writes the matrix's result table. S1.78d runs it on the slimmed build. `--no-build` skips building the tests; `--fault <name>` runs one
// column of the matrix; `--client <folder>` runs the matrix with another client layer; `--report <folder>` keeps the result files.
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readdirSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const args = process.argv.slice(2);
const option = (name) => {
  const at = args.indexOf(name);
  return at >= 0 ? args[at + 1] : undefined;
};
const report = resolve(option('--report') ?? mkdtempSync(join(tmpdir(), 'mobile-assurance-')));
const env = { ...process.env, OFFLINE_MATRIX_REPORT: report };
if (option('--fault')) env.OFFLINE_FAULT = option('--fault');
if (option('--client')) env.OFFLINE_CLIENT_ROOT = resolve(option('--client'));
const project = join('tests', 'Erp.IntegrationTests');
const dotnet = (...rest) => spawnSync('dotnet', rest, { cwd: root, stdio: 'inherit', env }).status ?? 1;
if (!args.includes('--no-build') && dotnet('build', project, '-v', 'q') !== 0) process.exit(1);
const status = dotnet('test', '--project', project, '--no-build', '--filter-trait', 'Suite=MobileAssurance');
if (existsSync(report)) {
  const rows = readdirSync(report).filter((f) => f.endsWith('.md')).flatMap((f) => readFileSync(join(report, f), 'utf8').trimEnd().split('\n'));
  const failed = rows.filter((r) => r.includes('| FAILED'));
  process.stdout.write(`\nOffline matrix: ${rows.length - failed.length} of ${rows.length} cells passed. Tables: ${report}\n${failed.join('\n')}\n`);
}
process.exit(status);
