#!/usr/bin/env node
// Production bundle of the app (Hermes bytecode) for the size budget (S1.65a item 3 and 5): `expo export` into dist/, then budget.mjs reads it.
import { spawnSync } from 'node:child_process';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const app = join(dirname(fileURLToPath(import.meta.url)), '..', 'apps', 'app');
const run = spawnSync('pnpm', ['exec', 'expo', 'export', '--platform', 'android', '--output-dir', 'dist'], { cwd: app, stdio: 'inherit' });
process.exit(run.status ?? 1);
