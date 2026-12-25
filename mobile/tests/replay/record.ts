// Records the calls a contract scenario makes (slice S1.76a Build item 3). The scenarios' harness hands it every question to the test and every request that reached the server; at the end it writes
// the scenario's fixture. `pnpm contract:record` records everything twice and freezes what the two runs have in common.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { gzipSync } from 'node:zlib';
import { answerHeaders, Referrer, SENT } from './fixture.ts';
import type { Step } from './fixture.ts';
import { shapeOf } from './shape.ts';

export class Recorder {
  private readonly steps: Step[] = [];
  private readonly referrer = new Referrer();

  constructor(private readonly folder: string, environment: Record<string, string>) {
    this.referrer.source('env', environment, true);
  }

  ask(question: Record<string, unknown>, reply: unknown): void {
    this.steps.push({ ask: this.referrer.value(question, Date.now()) as Record<string, unknown> });
    this.referrer.source(`s${this.steps.length - 1}`, reply, true);
  }

  /** The place of a call is where it was sent; its answer comes later. */
  call(console: boolean, request: { method: string; path: string; headers: Record<string, string>; body?: Uint8Array | string }): (answer: { status: number; headers: Record<string, string>; body: Uint8Array }) => void {
    const at = this.steps.length;
    const now = Date.now();
    const headers: Record<string, string> = {};
    for (const name of SENT) {
      const value = request.headers[name];
      if (value !== undefined) headers[name] = name === 'idempotency-key' ? this.referrer.key(value) : this.referrer.text(value, now);
    }
    const body = request.body === undefined ? undefined : typeof request.body === 'string' ? this.referrer.value(JSON.parse(request.body), now) : { gzip: gzipSync(request.body).toString('base64') };
    const step: any = { ...(console ? { host: 'console' } : {}), method: request.method, path: this.referrer.text(request.path, now), headers, ...(body === undefined ? {} : { body }), answer: { status: 0, headers: {} } };
    this.steps.push(step);
    return (answer) => {
      const json = /json/.test(answer.headers['content-type'] ?? '') && answer.body.length > 0 ? (JSON.parse(new TextDecoder().decode(answer.body)) as unknown) : undefined;
      step.answer = { status: answer.status, headers: answerHeaders(answer.headers), ...(json === undefined ? {} : { body: shapeOf(json) }) };
      if (json !== undefined) this.referrer.source(`s${at}`, json);
    };
  }

  write(scenario: string): void {
    mkdirSync(this.folder, { recursive: true });
    writeFileSync(join(this.folder, `${scenario}.json`), JSON.stringify({ scenario, apiVersion: '1', steps: this.steps }));
  }
}
