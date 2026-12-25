// The phone of the offline matrix (slice S1.76a; finding 2): the app's REAL client layer (outbox, offline store, sync coordinator, uploader, evidence shelf: `CLIENT_ROOT`) over a database file on
// disk and a network that is the fault proxy. Killing the phone closes the database under whatever was running, as the system does; starting it again opens the same file, so what a restart keeps is
// what the file holds. The encrypted engine itself, the secure store and a real restart are the emulator's cases (mobile/scripts/device-offline.sh).
import { createHash, randomUUID } from 'node:crypto';
import http from 'node:http';
import { DatabaseSync } from 'node:sqlite';
import { gunzipSync } from 'node:zlib';
import type { FaultProxy } from './proxy.ts';

export interface PhoneSession {
  accessToken: string;
  refreshToken: string;
  sessionId: string;
}

/** What outlives a restart: the database file, the secure store, the phone's clock and its identity. */
export interface PhoneBody {
  file: string;
  installId: string;
  chunkBytes: number;
  secure: { session: PhoneSession | null };
  /** The phone's clock less this computer's, milliseconds. */
  clockOffsetMs: number;
  wipes: number;
  /** The version of the app on the phone (an update changes it; the next start tells the server). */
  appVersion: string;
}

type Client = any;

export class Phone {
  dead = false;
  readonly api: any;
  store: any;
  outbox: any;
  coordinator: any;
  shelf: any;
  private db: DatabaseSync;

  private constructor(readonly c: Client, readonly proxy: FaultProxy, readonly host: string, readonly body: PhoneBody) {
    this.db = new DatabaseSync(body.file);
    this.api = new c.ApiClient({
      transport: (request: any) => this.send(request),
      clock: this.clock,
      tokens: {
        read: async () => body.secure.session,
        write: async (s: PhoneSession) => { this.alive(); body.secure.session = s; },
        clear: async () => { body.secure.session = null; },
      },
      device: { installId: body.installId, platform: 'android', appVersion: body.appVersion, osVersion: '14', model: 'Matrix Phone' },
      sha256: Phone.sha256,
      pause: async () => undefined,
      onWipe: () => { body.wipes += 1; },
    });
  }

  static sha256 = async (bytes: Uint8Array): Promise<string> => createHash('sha256').update(bytes).digest('hex');

  /** Opens the app: the database file, the queue as it was left, the preparer of the evidence. */
  static async start(client: Client, proxy: FaultProxy, host: string, body: PhoneBody): Promise<Phone> {
    const phone = new Phone(client, proxy, host, body);
    const port: any = {
      run: async (sql: string, params: unknown[] = []) => { phone.db.prepare(sql).run(...(params as never[])); },
      all: async (sql: string, params: unknown[] = []) => phone.db.prepare(sql).all(...(params as never[])),
      transaction: async (steps: (tx: unknown) => Promise<unknown>) => {
        phone.db.exec('begin');
        try {
          const r = await steps(port);
          phone.db.exec('commit');
          return r;
        } catch (e) {
          if (!phone.dead) phone.db.exec('rollback');
          throw e;
        }
      },
    };
    phone.store = new client.OfflineStore(port);
    await phone.store.open();
    phone.outbox = new client.Outbox(phone.api, client.outboxStoreOf(phone.store), phone.clock, randomUUID);
    phone.shelf = new client.EvidenceShelf(phone.store);
    const uploader = new client.Uploader(phone.api, phone.store, Phone.sha256, body.chunkBytes, randomUUID);
    phone.outbox.setPreparer(client.evidencePreparer(phone.shelf, async (name: string, request: any, recorded: any) => (await uploader.run(name, request, undefined, recorded)).fileId));
    phone.coordinator = new client.SyncCoordinator(phone.api, phone.store, phone.outbox, phone.clock);
    return phone;
  }

  readonly clock = { now: (): Date => new Date(Date.now() + this.body.clockOffsetMs) };

  private alive(): void {
    if (this.dead) throw new Error('the app was killed');
  }

  /** The system kills the app: whatever was running stops where it is. */
  kill(): void {
    this.dead = true;
    this.db.close();
  }

  async items(): Promise<any[]> {
    return this.outbox.list();
  }

  async item(key: string): Promise<any> {
    return (await this.items()).find((i) => i.key === key);
  }

  private send(request: { method: string; path: string; headers: Record<string, string>; body?: Uint8Array | string }): Promise<{ status: number; headers: Record<string, string>; body: Uint8Array }> {
    return new Promise((resolve, reject) => {
      if (this.dead) return; // nothing answers a killed app
      const settle = (work: () => void) => () => { if (!this.dead) work(); };
      const lost = settle(() => reject(new Error('connection lost')));
      const req = http.request({ host: '127.0.0.1', port: this.proxy.port, method: request.method, path: request.path, headers: { ...request.headers, host: this.host }, agent: false }, (res) => {
        const parts: Buffer[] = [];
        res.on('data', (c: Buffer) => parts.push(c));
        res.on('error', lost); // a reply that ends early is no reply
        res.on('end', settle(() => {
          if (!res.complete) { reject(new Error('connection lost')); return; }
          const out: Record<string, string> = {};
          for (const [k, v] of Object.entries(res.headers)) out[k.toLowerCase()] = Array.isArray(v) ? v.join(',') : String(v ?? '');
          const raw = Buffer.concat(parts);
          resolve({ status: res.statusCode ?? 0, headers: out, body: new Uint8Array(out['content-encoding'] === 'gzip' ? gunzipSync(raw) : raw) });
        }));
      });
      req.on('error', lost);
      req.end(request.body);
    });
  }
}
