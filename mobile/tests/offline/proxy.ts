// The fault-injecting proxy of the offline matrix (slice S1.76a Build item 1, finding 2; FR-HRM-OFF-16): real sockets between the phone's client layer and the real API host. It reads each
// request whole, looks up what to do with it and either passes it on or loses it, answers in place of the server, delivers it several times, keeps a copy for later, or cuts the
// connection after N bytes of the request or of the reply. It never changes a byte it passes on.
import http from 'node:http';
import net from 'node:net';

export interface Seen {
  method: string;
  path: string;
  key: string | null;
  headers: Record<string, string>;
  body: Buffer;
}

export type Fault =
  /** The request never leaves the phone's side: nothing reaches the server. */
  | { kind: 'drop_request' }
  /** The server decides and answers; the phone hears nothing. */
  | { kind: 'drop_reply' }
  /** As `drop_reply`, but the connection stays open and silent until the phone gives up (it is killed): `reached` resolves when the server has answered. */
  | { kind: 'freeze'; reached: () => void }
  /** This many copies at once; the phone gets one of the answers. */
  | { kind: 'copies'; count: number }
  /** The connection breaks and the request stays somewhere in the network: `held` gets it, to be delivered later with `deliver`. */
  | { kind: 'hold'; held: (request: Seen) => void }
  /** The server gets only the first `at(total)` bytes of the request (request line, headers and body), then the connection breaks. */
  | { kind: 'cut_request'; at: (total: number, head: number) => number }
  /** The server answers whole; the phone gets the first `at(total)` bytes of the reply. */
  | { kind: 'cut_reply'; at: (total: number, head: number) => number }
  /** The server answers; this happens before the phone hears it. */
  | { kind: 'meanwhile'; work: () => Promise<unknown> }
  /** Something between answers instead of the server (a gateway while the server is away). */
  | { kind: 'gateway'; status: number };

export interface Delivery {
  method: string;
  path: string;
  key: string | null;
  fault: Fault['kind'] | 'offline' | null;
  status: number | null;
  replayed: boolean;
}

interface Reply {
  status: number;
  headers: http.IncomingHttpHeaders;
  body: Buffer;
}

export class FaultProxy {
  /** No connection at all: every request is broken off and nothing is passed on. */
  offline = false;
  readonly log: Delivery[] = [];
  private plans: { match: (r: Seen) => boolean; fault: Fault; times: number }[] = [];
  private readonly server: http.Server;

  private constructor(public upstreamPort: number) {
    this.server = http.createServer((req, res) => {
      const parts: Buffer[] = [];
      req.on('data', (c: Buffer) => parts.push(c));
      req.on('error', () => undefined);
      req.on('end', () => {
        const headers = Object.fromEntries(Object.entries(req.headers).map(([k, v]) => [k, Array.isArray(v) ? v.join(',') : String(v ?? '')]));
        const seen: Seen = { method: req.method ?? 'GET', path: req.url ?? '/', key: headers['idempotency-key'] ?? null, headers, body: Buffer.concat(parts) };
        this.handle(seen, res).catch(() => res.socket?.destroy());
      });
    });
  }

  static async start(upstreamPort: number): Promise<FaultProxy> {
    const proxy = new FaultProxy(upstreamPort);
    await new Promise<void>((resolve) => proxy.server.listen(0, '127.0.0.1', resolve));
    return proxy;
  }

  get port(): number {
    return (this.server.address() as net.AddressInfo).port;
  }

  stop(): void {
    this.server.closeAllConnections();
    this.server.close();
  }

  /** Does this to the next `times` requests the rule matches; requests nothing matches pass untouched. */
  plan(match: (r: Seen) => boolean, fault: Fault, times = 1): void {
    this.plans.push({ match, fault, times });
  }

  clear(): void {
    this.plans = [];
    this.offline = false;
  }

  get pending(): number {
    return this.plans.length;
  }

  /** How many copies of requests of this key the server answered. */
  answered(key: string): Delivery[] {
    return this.log.filter((d) => d.key === key && d.status !== null && d.fault !== 'gateway');
  }

  /** Delivers a held copy now, long after the phone moved on. */
  async deliver(request: Seen): Promise<Reply> {
    const reply = await this.forward(request);
    this.note(request, null, reply);
    return reply;
  }

  private note(r: Seen, fault: Delivery['fault'], reply: Reply | null): void {
    this.log.push({ method: r.method, path: r.path, key: r.key, fault, status: reply?.status ?? null, replayed: reply?.headers['idempotent-replayed'] === 'true' });
  }

  private async handle(r: Seen, res: http.ServerResponse): Promise<void> {
    if (this.offline) {
      this.note(r, 'offline', null);
      res.socket?.destroy();
      return;
    }
    const plan = this.plans.find((p) => p.match(r));
    if (plan && (plan.times -= 1) <= 0) this.plans.splice(this.plans.indexOf(plan), 1);
    const fault = plan?.fault ?? null;
    switch (fault?.kind) {
      case 'drop_request':
        this.note(r, fault.kind, null);
        res.socket?.destroy();
        return;
      case 'hold':
        this.note(r, fault.kind, null);
        fault.held(r);
        res.socket?.destroy();
        return;
      case 'gateway': {
        const reply: Reply = { status: fault.status, headers: { 'content-type': 'text/html' }, body: Buffer.from('<html><body>gateway</body></html>') };
        this.note(r, fault.kind, reply);
        this.answer(res, reply);
        return;
      }
      case 'cut_request': {
        const head = this.head(r);
        const whole = Buffer.concat([head, r.body]);
        await this.partial(whole.subarray(0, Math.max(1, Math.min(whole.length, fault.at(whole.length, head.length)))));
        this.note(r, fault.kind, null);
        res.socket?.destroy();
        return;
      }
      default:
    }
    const replies = await Promise.all(Array.from({ length: fault?.kind === 'copies' ? fault.count : 1 }, () => this.forward(r)));
    for (const reply of replies) this.note(r, fault?.kind ?? null, reply);
    const reply = replies[replies.length - 1] as Reply;
    if (fault?.kind === 'drop_reply') {
      res.socket?.destroy();
    } else if (fault?.kind === 'meanwhile') {
      await fault.work();
      this.answer(res, reply);
    } else if (fault?.kind === 'freeze') {
      fault.reached();
    } else if (fault?.kind === 'cut_reply') {
      const head = Buffer.from(`HTTP/1.1 ${reply.status} X\r\n${this.replyHeaders(reply).map(([k, v]) => `${k}: ${v}`).join('\r\n')}\r\n\r\n`);
      const whole = Buffer.concat([head, reply.body]);
      const part = whole.subarray(0, Math.max(1, Math.min(whole.length - 1, fault.at(whole.length, head.length))));
      const socket = res.socket;
      await new Promise<void>((resolve) => (socket ? socket.write(part, () => resolve()) : resolve()));
      socket?.end();
    } else {
      this.answer(res, reply);
    }
  }

  private replyHeaders(reply: Reply): [string, string][] {
    const out: [string, string][] = [];
    for (const [k, v] of Object.entries(reply.headers)) {
      if (v === undefined || ['transfer-encoding', 'connection', 'keep-alive', 'content-length'].includes(k)) continue;
      out.push([k, Array.isArray(v) ? v.join(',') : v]);
    }
    out.push(['content-length', String(reply.body.length)], ['connection', 'close']);
    return out;
  }

  private answer(res: http.ServerResponse, reply: Reply): void {
    for (const [k, v] of this.replyHeaders(reply)) res.setHeader(k, v);
    res.statusCode = reply.status;
    res.end(reply.body);
  }

  private sentHeaders(r: Seen): Record<string, string> {
    const headers = { ...r.headers };
    delete headers['transfer-encoding'];
    delete headers.connection;
    if (r.body.length > 0 || r.method !== 'GET') headers['content-length'] = String(r.body.length);
    return headers;
  }

  private head(r: Seen): Buffer {
    return Buffer.from(`${r.method} ${r.path} HTTP/1.1\r\n${Object.entries(this.sentHeaders(r)).map(([k, v]) => `${k}: ${v}`).join('\r\n')}\r\n\r\n`);
  }

  private forward(r: Seen): Promise<Reply> {
    return new Promise((resolve, reject) => {
      const req = http.request({ host: '127.0.0.1', port: this.upstreamPort, method: r.method, path: r.path, headers: this.sentHeaders(r), agent: false }, (res) => {
        const parts: Buffer[] = [];
        res.on('data', (c: Buffer) => parts.push(c));
        res.on('error', reject);
        res.on('end', () => resolve({ status: res.statusCode ?? 0, headers: res.headers, body: Buffer.concat(parts) }));
      });
      req.on('error', reject);
      req.end(r.body);
    });
  }

  /** Writes the first bytes to the server on a connection of its own and breaks it. */
  private partial(bytes: Buffer): Promise<void> {
    return new Promise((resolve) => {
      const socket = net.connect(this.upstreamPort, '127.0.0.1', () => {
        socket.write(bytes, () => {
          socket.destroy();
          resolve();
        });
      });
      socket.on('error', () => resolve());
    });
  }
}
