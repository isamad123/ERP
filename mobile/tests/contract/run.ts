// Entry of one contract scenario (started by tests/Erp.IntegrationTests/Mobile). `node --experimental-transform-types run.ts <scenario>`
// with CLIENT_ROOT (the folder holding the client layer's index.ts) and CONTRACT_* settings of the host.
import { pathToFileURL } from 'node:url';
import { createWorld, recorder } from './harness.ts';
import { currentOnly, scenarios } from './scenarios.ts';

const name = process.argv[2] ?? '';
const scenario = scenarios[name];
if (!scenario) {
  process.stdout.write(`@@FAIL unknown scenario ${name}\n`);
  process.exit(2);
}
if (currentOnly.has(name) && !process.env.CLIENT_ROOT?.includes('mobile/packages/api-client')) {
  process.stdout.write(`@@FAIL ${name} needs the current client layer\n`);
  process.exit(2);
}
const client = await import(pathToFileURL(`${process.env.CLIENT_ROOT}/index.ts`).href);
const world = await createWorld(client);
try {
  await scenario(world);
  if (process.env.CLIENT_ROOT?.includes('mobile/packages/api-client')) recorder?.write(name);
  process.stdout.write('@@OK\n');
  process.exit(0);
} catch (error) {
  process.stdout.write(`@@FAIL ${(error as Error).stack?.split('\n').slice(0, 6).join(' | ')}\n`);
  process.exit(1);
}
