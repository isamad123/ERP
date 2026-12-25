// Harness of the contract tests (S1.65a item 4, FR-HRM-API-12). It runs the app's REAL client layer (imported from CLIENT_ROOT: the current
// source, or the pinned previous release for ROA-02) under Node against a real API host started by the .NET test. The network is a Node http
// transport aimed at the test host's loopback port with the customer's host name in the Host header (the server resolves the tenant from the host,
// D-02), which the harness can cut and restore to simulate losing the network (OFF-16). Server-side actions a phone cannot do (an administrator
// revoking a phone) are asked of the .NET test over a line protocol on stdout/stdin.
import { createHash, randomUUID } from 'node:crypto';
import http from 'node:http';
import { gunzipSync } from 'node:zlib';
import { createInterface } from 'node:readline';
import { Recorder } from '../replay/record.ts';

export interface Client {
  /** The user id a token names (since R-1802; the pinned previous client may not have it). */
  subjectOf?: (accessToken: string | undefined) => string | null;
  ApiClient: new (env: unknown) => any;
  ApiError: new (...args: any[]) => Error & { status: number; code: string; extensions: Record<string, unknown>; receipt?: any };
  OfflineError: new (...args: any[]) => Error;
  SyncEngine: new (...args: any[]) => any;
  Uploader: new (...args: any[]) => any;
  /** S1.65b additions (absent from the 1.1.0 client; only the current-only scenarios use them). */
  lookupTenantEndpoint?: any;
  readPolicy?: any;
  needsApproval?: any;
  wipeDevice?: any;
  /** S1.65c additions (the outbox, offline store and sync coordinator). */
  OfflineStore?: any;
  Outbox?: any;
  outboxStoreOf?: any;
  SyncCoordinator?: any;
}

export interface World {
  client: Client;
  baseHost: string;
  /** The customer's code and the control-plane host of the lookup (S1.65b). */
  code: string;
  consoleHost: string;
  lookup: (request: { method: string; path: string; headers: Record<string, string>; body?: Uint8Array | string }) => Promise<{ status: number; headers: Record<string, string>; body: Uint8Array }>;
  port: number;
  login: string;
  password: string;
  /** The customer-owned record the test attaches uploads to. */
  recordId: string;
  clock: { now(): Date; offsetMs: number };
  network: { cut(): void; restore(): void; cutAfter(requests: number): void; sent: number };
  device: { installId: string; platform: 'android'; appVersion: string; osVersion: string; model: string };
  tokens: { read(): Promise<any>; write(s: any): Promise<void>; clear(): Promise<void>; current: any };
  kv: { get(k: string): Promise<string | null>; set(k: string, v: string): Promise<void>; remove(k: string): Promise<void>; map: Map<string, string> };
  wiped: number;
  updateRequired: string[];
  env(overrides?: Record<string, unknown>): any;
  newApi(overrides?: Record<string, unknown>): any;
  ask(kind: string, payload?: Record<string, unknown>): Promise<any>;
  sha256: (bytes: Uint8Array) => Promise<string>;
}

const lines = createInterface({ input: process.stdin });
const waiting: ((line: string) => void)[] = [];
lines.on('line', (line) => waiting.shift()?.(line));

/** S1.76a: with CONTRACT_FREEZE_TO (a folder) every question and every call that reached the server is written down for the frozen contract. */
export let recorder: Recorder | null = null;

export function ask(kind: string, payload: Record<string, unknown> = {}): Promise<any> {
  process.stdout.write(`@@ASK ${JSON.stringify({ kind, ...payload })}\n`);
  return new Promise((resolve) => waiting.push((line) => {
    const reply = JSON.parse(line) as unknown;
    recorder?.ask({ kind, ...payload }, reply);
    resolve(reply);
  }));
}

export async function createWorld(client: Client): Promise<World> {
  const env = process.env;
  const port = Number(env.CONTRACT_PORT);
  const world = {
    client,
    baseHost: env.CONTRACT_HOST!,
    code: env.CONTRACT_CODE ?? '',
    consoleHost: env.CONTRACT_CONSOLE ?? '',
    port,
    login: env.CONTRACT_LOGIN!,
    password: env.CONTRACT_PASSWORD!,
    recordId: env.CONTRACT_RECORD!,
    wiped: 0,
    updateRequired: [] as string[],
    ask,
    sha256: async (bytes: Uint8Array) => createHash('sha256').update(bytes).digest('hex'),
  } as unknown as World;

  world.clock = { offsetMs: 0, now() { return new Date(Date.now() + this.offsetMs); } };
  let cut = false;
  let allowed = Infinity;
  world.network = {
    sent: 0,
    cut() { cut = true; },
    restore() { cut = false; allowed = Infinity; },
    cutAfter(requests: number) { allowed = requests; },
  };
  world.device = { installId: 'inst-' + randomUUID().replaceAll('-', ''), platform: 'android', appVersion: '1.4.0', osVersion: '14', model: 'Contract Phone' };
  world.tokens = {
    current: null,
    async read() { return this.current; },
    async write(s: unknown) { this.current = s; },
    async clear() { this.current = null; },
  };
  const map = new Map<string, string>();
  world.kv = { map, async get(k) { return map.get(k) ?? null; }, async set(k, v) { map.set(k, v); }, async remove(k) { map.delete(k); } };

  if (env.CONTRACT_FREEZE_TO) {
    recorder = new Recorder(env.CONTRACT_FREEZE_TO, {
      host: world.baseHost, code: world.code, console: world.consoleHost, login: world.login ?? '', password: world.password ?? '', record: world.recordId ?? '', installId: world.device.installId,
    });
  }

  const send = (host: string) => (request: { method: string; path: string; headers: Record<string, string>; body?: Uint8Array | string }) =>
    new Promise<{ status: number; headers: Record<string, string>; body: Uint8Array }>((resolve, reject) => {
      if (cut || allowed <= 0) { reject(new Error('network cut by the harness')); return; }
      if (allowed !== Infinity) allowed -= 1;
      world.network.sent += 1;
      const answered = recorder?.call(host === world.consoleHost, request);
      const headers = { ...request.headers, host };
      const req = http.request({ host: '127.0.0.1', port, method: request.method, path: request.path, headers }, (res) => {
        const parts: Buffer[] = [];
        res.on('data', (c: Buffer) => parts.push(c));
        res.on('error', reject);
        res.on('end', () => {
          const out: Record<string, string> = {};
          for (const [k, v] of Object.entries(res.headers)) out[k.toLowerCase()] = Array.isArray(v) ? v.join(',') : String(v ?? '');
          // A phone's HTTP stack decompresses what it asked for (Accept-Encoding: gzip); the harness does the same.
          const raw = Buffer.concat(parts);
          const body = out['content-encoding'] === 'gzip' ? gunzipSync(raw) : raw;
          const answer = { status: res.statusCode ?? 0, headers: out, body: new Uint8Array(body) };
          answered?.(answer);
          resolve(answer);
        });
      });
      req.on('error', reject);
      if (request.body !== undefined) req.write(request.body);
      req.end();
    });

  const transport = send(world.baseHost);
  world.lookup = send(world.consoleHost);

  world.env = (overrides = {}) => ({
    transport, clock: world.clock, tokens: world.tokens, device: world.device, sha256: world.sha256,
    pause: async () => undefined,
    onWipe: () => { world.wiped += 1; },
    onUpdateRequired: (v: string) => { world.updateRequired.push(v); },
    ...overrides,
  });
  world.newApi = (overrides = {}) => new client.ApiClient(world.env(overrides));
  return world;
}

export const key = () => randomUUID();
