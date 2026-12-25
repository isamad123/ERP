// Freezes what two recordings of the same scenarios have in common (slice S1.76a Build item 3): `merge.ts <first> <second> <target> [scenario …]`. The calls must be the same in both once ids, tokens and
// dates are references; the answers' forms are merged. A call that differs, or that holds a value of the day nobody explains, is not frozen: the command fails and names it.
import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { isAsk, unexplained } from './fixture.ts';
import type { Call, Fixture } from './fixture.ts';
import { merge } from './shape.ts';

const [first, second, target, ...only] = process.argv.slice(2) as [string, string, string, ...string[]];
const problems: string[] = [];
const read = (folder: string, file: string) => JSON.parse(readFileSync(join(folder, file), 'utf8')) as Fixture;

/** The same text, where an instant may lie a few seconds apart (how long the run took to get there). */
function same(a: string, b: string): boolean {
  const shifts = (text: string) => [...text.matchAll(/([+-]\d+)\}\}/g)].map((m) => Number(m[1]));
  const bare = (text: string) => text.replace(/[+-]\d+\}\}/g, '±}}');
  const [x, y] = [shifts(a), shifts(b)];
  return bare(a) === bare(b) && x.every((v, i) => Math.abs(v - (y[i] as number)) <= 5000);
}

function common(a: Fixture, b: Fixture): Fixture | null {
  const said = problems.length;
  if (a.steps.length !== b.steps.length) problems.push(`${a.scenario}: ${a.steps.length} steps, then ${b.steps.length}`);
  const steps = a.steps.map((x, i) => {
    const y = b.steps[i];
    if (!y || isAsk(x) || isAsk(y)) {
      if (JSON.stringify(x) !== JSON.stringify(y)) problems.push(`${a.scenario} step ${i}: ${JSON.stringify(x)} / ${JSON.stringify(y)}`);
      return x;
    }
    const sent = (c: Call) => JSON.stringify([c.host, c.method, c.path, c.headers, c.body, c.answer.status]);
    if (!same(sent(x), sent(y))) problems.push(`${a.scenario} step ${i}: ${sent(x).slice(0, 600)} / ${sent(y).slice(0, 600)}`);
    const headers = Object.fromEntries(Object.entries(x.answer.headers).filter(([k, v]) => y.answer.headers[k] === v));
    const body = x.answer.body === undefined || y.answer.body === undefined ? {} : { body: merge(x.answer.body, y.answer.body) };
    return { ...x, answer: { status: x.answer.status, headers, ...body } };
  });
  const fixture = { ...a, steps };
  problems.push(...unexplained(fixture).map((p) => `${a.scenario} ${p} is a value of the day or of one customer`));
  return problems.length === said ? fixture : null;
}

mkdirSync(target, { recursive: true });
for (const file of readdirSync(first).filter((f) => only.length === 0 || only.includes(f.replace('.json', '')))) {
  if (!existsSync(join(second, file))) {
    problems.push(`${file}: only in the first recording`);
    continue;
  }
  const fixture = common(read(first, file), read(second, file));
  if (fixture) {
    // One step per line, so a review shows which call changed.
    const { steps, ...rest } = fixture;
    writeFileSync(join(target, file), `${JSON.stringify(rest).slice(0, -1)},"steps":[\n${steps.map((s) => JSON.stringify(s)).join(',\n')}\n]}\n`);
  }
}
if (problems.length > 0) {
  process.stdout.write(`${problems.join('\n')}\n`);
  process.exit(1);
}
