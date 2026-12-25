// Runs one row of the offline matrix (started by tests/Erp.IntegrationTests/OfflineMatrix): `node --experimental-transform-types run.ts <kind> [fault]`. Every cell runs, also after one failed, and says
// how it ended on a `@@CELL` line; the last line is `@@OK` or `@@FAIL`.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { ask } from '../contract/harness.ts';
import { Cell, faults } from './faults.ts';
import { kinds } from './kinds.ts';
import { FaultProxy } from './proxy.ts';
import { fromHere } from './texts.ts';

interface Table {
  kinds: Record<string, { title: string; expect: Record<string, string> }>;
  faults: Record<string, { title: string; expect: string; only?: string[] }>;
}

const table = JSON.parse(readFileSync(fromHere('matrix.json'), 'utf8')) as Table;
const [code, only] = process.argv.slice(2);
const row = table.kinds[code ?? ''];
const say = (line: string) => process.stdout.write(`${line}\n`);
const missing = [...Object.keys(table.kinds).filter((k) => !kinds[k]), ...Object.keys(table.faults).filter((f) => !faults[f]), ...Object.keys(kinds).filter((k) => !table.kinds[k]), ...Object.keys(faults).filter((f) => !table.faults[f])];
if (!row || !code || missing.length > 0) {
  say(`@@FAIL ${row ? `the table and the suite differ: ${missing.join(', ')}` : `no row for ${code}`}`);
  process.exit(2);
}
const client = await import(pathToFileURL(`${process.env.CLIENT_ROOT}/index.ts`).href);
const proxy = await FaultProxy.start(Number(process.env.CONTRACT_PORT));
let failed = 0;
for (const [fault, spec] of Object.entries(table.faults)) {
  if ((only && only !== fault) || (spec.only && !spec.only.includes(code))) continue;
  const expected = row.expect[fault] ?? spec.expect;
  const cell = new Cell(client, proxy, process.env.CONTRACT_HOST as string, code, expected, ask);
  const started = performance.now();
  let detail = '';
  try {
    await cell.open();
    await (faults[fault] as (c: Cell) => Promise<void>)(cell);
  } catch (error) {
    failed += 1;
    detail = (error as Error).stack?.split('\n').filter((l) => !l.includes('node:')).slice(0, 7).join(' | ') ?? String(error);
  }
  cell.close();
  say(`@@CELL ${JSON.stringify({ kind: code, fault, expected, ok: detail === '', ms: Math.round(performance.now() - started), detail })}`);
}
proxy.stop();
say(failed === 0 ? '@@OK' : `@@FAIL ${failed} cells`);
process.exit(failed === 0 ? 0 : 1);
