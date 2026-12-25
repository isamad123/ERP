// Replays the frozen calls of a release against the current server (slice S1.76a Build item 3; FR-HRM-ROA-02, API-01): `node --experimental-transform-types run.ts <fixture file>`. No client code of
// today takes part: the requests are the ones the released app sent, the test only answers the questions the recording asked (make the records, revoke the phone). Every step runs until one
// cannot be made; all problems are listed.
import { randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import { gunzipSync } from 'node:zlib';
import { ask } from '../contract/harness.ts';
import { answerHeaders, isAsk, resolve } from './fixture.ts';
import type { Call, Fixture } from './fixture.ts';
import { breaks } from './shape.ts';

const env = process.env;
const fixture = JSON.parse(readFileSync(process.argv[2] as string, 'utf8')) as Fixture;
const sources: Record<string, unknown> = {
  env: {
    host: env.CONTRACT_HOST, code: env.CONTRACT_CODE, console: env.CONTRACT_CONSOLE, login: env.CONTRACT_LOGIN, password: env.CONTRACT_PASSWORD, record: env.CONTRACT_RECORD,
    installId: `inst-${randomUUID().replaceAll('-', '')}`,
  },
};

function send(call: Call, now: number): Promise<{ status: number; headers: Record<string, string>; body: Buffer }> {
  const headers = resolve(call.headers, sources, now, randomUUID) as Record<string, string>;
  const path = resolve(call.path, sources, now, randomUUID) as string;
  const body = call.body as { gzip?: string } | undefined;
  const bytes = body === undefined ? undefined : typeof body.gzip === 'string' ? gunzipSync(Buffer.from(body.gzip, 'base64')) : Buffer.from(JSON.stringify(resolve(body, sources, now, randomUUID)));
  return new Promise((done, reject) => {
    const host = (call.host === 'console' ? env.CONTRACT_CONSOLE : env.CONTRACT_HOST) as string;
    const req = http.request({ host: '127.0.0.1', port: Number(env.CONTRACT_PORT), method: call.method, path, headers: { ...headers, host }, agent: false }, (res) => {
      const parts: Buffer[] = [];
      res.on('data', (c: Buffer) => parts.push(c));
      res.on('error', reject);
      res.on('end', () => {
        const out = Object.fromEntries(Object.entries(res.headers).map(([k, v]) => [k, Array.isArray(v) ? v.join(',') : String(v ?? '')]));
        const raw = Buffer.concat(parts);
        done({ status: res.statusCode ?? 0, headers: out, body: out['content-encoding'] === 'gzip' ? gunzipSync(raw) : raw });
      });
    });
    req.on('error', reject);
    req.end(bytes);
  });
}

const problems: string[] = [];
try {
  for (const [i, step] of fixture.steps.entries()) {
    const now = Date.now();
    if (isAsk(step)) {
      const { kind, ...rest } = resolve(step.ask, sources, now, randomUUID) as Record<string, unknown>;
      sources[`s${i}`] = await ask(kind as string, rest);
      continue;
    }
    const name = `step ${i} ${step.method} ${step.path}`;
    const got = await send(step, now);
    const json = /json/.test(got.headers['content-type'] ?? '') && got.body.length > 0 ? (JSON.parse(got.body.toString('utf8')) as unknown) : undefined;
    if (json !== undefined) sources[`s${i}`] = json;
    if (got.status !== step.answer.status) problems.push(`${name}: ${step.answer.status} before, now ${got.status} ${got.body.toString('utf8').slice(0, 300)}`);
    const headers = answerHeaders(got.headers);
    for (const [k, v] of Object.entries(step.answer.headers)) if (headers[k] !== v) problems.push(`${name}: header ${k} was "${v}", now ${headers[k] === undefined ? 'gone' : `"${headers[k]}"`}`);
    if (step.answer.body !== undefined) problems.push(...breaks(step.answer.body, json).map((p) => `${name}: ${p}`));
  }
} catch (error) {
  problems.push((error as Error).message);
}
process.stdout.write(problems.length === 0 ? '@@OK\n' : `@@FAIL ${problems.length} broken: ${problems.slice(0, 25).join(' | ')}\n`);
process.exit(problems.length === 0 ? 0 : 1);
