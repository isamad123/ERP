// The faults of the offline matrix (slice S1.76a Build items 1 and 2; FR-HRM-OFF-03 to -06, OFF-09, OFF-10, OFF-12, OFF-14, OFF-16; FR-XM-26). Every fault asks the same of every kind: one outcome
// per action, nothing twice on the server, nothing lost without a word, a refusal with its reason, and the status the person sees telling the truth at every step.
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { kinds } from './kinds.ts';
import type { Kind, Subject } from './kinds.ts';
import { Phone } from './phone.ts';
import type { PhoneBody } from './phone.ts';
import type { FaultProxy, Seen } from './proxy.ts';
import { hasText } from './texts.ts';

export type Ask = (kind: string, payload?: Record<string, unknown>) => Promise<any>;

const HOUR = 3_600_000;

/** One cell: a phone of its own (a fresh registration and session) with an empty queue, and records of its own. */
export class Cell {
  phone!: Phone;
  readonly kind: Kind;
  private readonly made = new Map<string, Subject>();

  constructor(readonly client: any, readonly proxy: FaultProxy, readonly host: string, readonly code: string, readonly expected: string, readonly ask: Ask) {
    this.kind = kinds[code] as Kind;
  }

  async open(options: { accessExpired?: boolean } = {}): Promise<void> {
    this.proxy.clear();
    const p = await this.ask('phone', { of: this.code, accessExpired: options.accessExpired === true });
    const body: PhoneBody = {
      file: join(tmpdir(), `offline-matrix-${process.pid}-${randomBytes(6).toString('hex')}.db`), installId: p.installId, chunkBytes: p.chunkBytes,
      secure: { session: { accessToken: p.accessToken, refreshToken: p.refreshToken, sessionId: p.sessionId } }, clockOffsetMs: Date.parse(p.now) - Date.now(), wipes: 0, appVersion: '1.4.0',
    };
    this.phone = await Phone.start(this.client, this.proxy, this.host, body);
  }

  close(): void {
    if (!this.phone.dead) this.phone.kill();
    for (const suffix of ['', '-journal', '-wal', '-shm']) rmSync(this.phone.body.file + suffix, { force: true });
  }

  /** The requests of the action a fault can hit, in the order they are sent. */
  get targets(): string[] {
    return Object.keys(this.kind.requests);
  }

  /** The person acts on a new record: the action is queued, and shown as waiting, never as accepted. */
  async act(options: { agoMs?: number } = {}): Promise<{ key: string; subject: Subject }> {
    const [subject] = (await this.ask('subjects', { of: this.code, count: 1 })).items as Subject[];
    const s = subject as Subject;
    const request = await this.kind.build(this.phone, s);
    const capturedAt = new Date(this.phone.clock.now().getTime() - (options.agoMs ?? 0) - s.capturedAgoMinutes * 60_000);
    const item = await this.phone.outbox.enqueue({ ...request, capturedAt });
    this.made.set(item.key, s);
    assert.equal(item.state, 'captured');
    assert.equal(await this.count(item.key), 0, 'nothing is on the server before the send');
    return { key: item.key, subject: s };
  }

  /** The fault strikes the named request of this action (and of no other). */
  hits(target: string, key: string): (r: Seen) => boolean {
    const rule = this.kind.requests[target] as (r: Seen) => boolean;
    return target === 'command' ? (r) => rule(r) && r.key === key : rule;
  }

  async effects(key: string): Promise<{ count: number; files: number; uploads: number; receipts: number }> {
    return this.ask('effects', { of: this.code, subject: this.made.get(key), key });
  }

  async count(key: string): Promise<number> {
    return (await this.effects(key)).count;
  }

  /** While the action is not settled the phone says so: waiting, never accepted, and why. */
  async waits(key: string, reason: string): Promise<void> {
    const item = await this.phone.item(key);
    assert.equal(item.state, 'captured', `waiting, not ${item.state}`);
    const status = await this.phone.coordinator.status();
    assert.ok(status.waiting >= 1 && !status.upToDate, 'the status counts it');
    assert.ok(status.reasons.includes(reason), `the status says ${reason}, not ${status.reasons}`);
  }

  /** The person presses "sync now" (or the timer runs) until nothing waits. */
  async settle(options: { force?: boolean } = {}): Promise<void> {
    for (let round = 0; round < 12; round += 1) {
      await this.phone.coordinator.sync(options.force ?? true);
      if ((await this.phone.items()).every((i) => i.state !== 'captured' && i.state !== 'uploading')) return;
    }
    assert.fail(`still waiting after twelve tries: ${JSON.stringify((await this.phone.items()).map((i) => [i.command, i.state, i.failures, i.reason, i.nextAttemptAt]))}`);
  }

  /** The end of an action: what the person sees, what the server holds, and that nothing is sent again. */
  async verify(key: string, expected = this.expected): Promise<any> {
    const item = await this.phone.item(key);
    const server = await this.effects(key);
    const seen = JSON.stringify({ state: item.state, reason: item.reason, conflict: item.conflict, server });
    if (expected.startsWith('accepted')) {
      const files = expected === 'accepted' ? this.kind.files : 0;
      assert.equal(item.state, 'accepted', seen);
      assert.equal(server.count, 1, `exactly one result on the server: ${seen}`);
      assert.equal(server.files, files, `each file once: ${seen}`);
      assert.equal(server.uploads, files, `no upload left open or made twice: ${seen}`);
      if (files < this.kind.files) assert.equal((await this.phone.shelf.of(this.made.get(key)?.id)).length, this.kind.files, 'a file the server did not take is still on the phone');
      assert.ok(item.receivedAt, 'the server\'s receipt time is kept');
    } else {
      const [state, reason] = expected.split(/:(.*)/s);
      assert.equal(item.state, state, seen);
      assert.equal(item.reason, reason, seen);
      assert.equal(server.count, 0, `a refused action changes nothing: ${seen}`);
      assert.equal((await this.phone.coordinator.status()).rejected >= 1, true, 'the status shows the refusal');
      const words = this.client.plainReason(item, hasText);
      assert.ok(hasText(words) && words !== 'sync.item.refused', `the phone has no words of its own for ${reason}`);
    }
    assert.ok(server.receipts <= 1, `one receipt per action: ${seen}`);
    const before = this.proxy.log.filter((d) => d.key === key).length;
    await this.phone.coordinator.sync(true);
    assert.equal(this.proxy.log.filter((d) => d.key === key).length, before, 'a settled action is not sent again');
    return item;
  }

  async restart(): Promise<void> {
    if (!this.phone.dead) this.phone.kill();
    this.phone = await Phone.start(this.client, this.proxy, this.host, this.phone.body);
  }
}

/** Every request of the action in turn, each with an action of its own. */
async function each(c: Cell, work: (target: string, key: string, subject: Subject) => Promise<void>): Promise<void> {
  for (const target of c.targets) {
    const { key, subject } = await c.act();
    try {
      await work(target, key, subject);
    } catch (error) {
      (error as Error).message = `[${target}] ${(error as Error).message}`;
      throw error;
    }
  }
}

const offline = async (c: Cell) => assert.equal((await c.phone.coordinator.sync(true)).result, 'offline');

/** What a function's screen does right after the capture: it sends the queue itself, not through the synchronisation. */
async function sentByTheScreen(c: Cell, key: string): Promise<void> {
  assert.equal((await c.phone.outbox.flush(true)).offline, true);
  assert.equal((await c.phone.item(key)).failures, 1);
}

/**
 * The server turns everything, or every change, away without a receipt and without looking at it (the customer is shut, R-1970; the app is too old or the phone blocked, R-1977). That is no answer
 * to the action, so it waits with its key and everything it carries, whoever sends it: the timer's synchronisation or a function's own screen.
 */
async function turnedAway(c: Cell, code: string, timer: { result: string; reason: string }, close: () => Promise<unknown>, open: () => Promise<unknown>): Promise<string> {
  const { key, subject } = await c.act();
  const made = await c.phone.item(key);
  await close();
  try {
    assert.equal((await c.phone.coordinator.sync(false)).result, timer.result);
    await c.waits(key, timer.reason);
    const { failures } = await c.phone.item(key);
    const sent = await c.phone.outbox.flush(true); // the screen
    assert.deepEqual([sent.offline, sent.accepted, sent.rejected], [false, 0, 0]);
    const item = await c.phone.item(key);
    assert.deepEqual([item.state, item.reason, item.failures, item.capturedAt, item.body, item.evidence], ['captured', code, failures + 1, made.capturedAt, made.body, made.evidence], 'it waits as it was made');
    const words = c.client.plainReason(item, hasText);
    assert.ok(hasText(words) && words !== 'errors.client.unexpected', `the phone has no words of its own for ${code}`);
    assert.equal((await c.phone.shelf.of(subject.id)).length, c.kind.files, 'its files stay with it');
    assert.deepEqual(await c.effects(key), { count: 0, files: 0, uploads: 0, receipts: 0 });
  } finally {
    await open();
  }
  return key;
}

const customer = (c: Cell, state: string) => () => c.ask('customer', { of: c.code, state });

/** The whole customer is shut (R-1798 (4), R-1873, R-1970): the action goes by itself once the customer is open again. */
async function shut(c: Cell, state: string, code: string, timer: { result: string; reason: string }): Promise<void> {
  const key = await turnedAway(c, code, timer, customer(c, state), customer(c, 'open'));
  // Nobody presses anything: the timer runs once within the longest waiting time.
  c.phone.body.clockOffsetMs += 15 * 60_000;
  await c.ask('advance', { seconds: 15 * 60 });
  await c.phone.coordinator.sync(false);
  await c.verify(key);
}

export const faults: Record<string, (c: Cell) => Promise<void>> = {
  async lost_before_send(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    await sentByTheScreen(c, key);
    await offline(c);
    await c.waits(key, 'offline');
    assert.equal(await c.count(key), 0);
    c.proxy.offline = false;
    await c.settle();
    await c.verify(key);
  },

  async lost_reply(c) {
    await each(c, async (target, key) => {
      c.proxy.plan(c.hits(target, key), { kind: 'drop_reply' });
      await offline(c);
      await c.waits(key, 'offline');
      if (target === 'command') assert.equal(await c.count(key), 1, 'the server has decided; the phone does not know yet and says so');
      await c.settle();
      await c.verify(key);
      if (target === 'command') assert.deepEqual(c.proxy.answered(key).map((d) => d.replayed), [false, true], 'the second send is answered the first result');
    });
  },

  async duplicate(c) {
    await each(c, async (target, key) => {
      const copies: Seen[] = [];
      const hit = c.hits(target, key);
      c.proxy.plan((r) => { if (!hit(r)) return false; copies.push(r); return true; }, { kind: 'copies', count: 4 });
      await c.settle();
      await c.verify(key);
      const late = await c.proxy.deliver(copies[0] as Seen);
      if (target === 'command') assert.equal(late.headers['idempotent-replayed'], 'true');
      await c.verify(key);
    });
  },

  async late_copy(c) {
    await each(c, async (target, key) => {
      const held: Seen[] = [];
      c.proxy.plan(c.hits(target, key), { kind: 'hold', held: (r) => held.push(r) });
      await offline(c);
      await c.waits(key, 'offline');
      await c.settle();
      const later = await c.act();
      await c.settle();
      const reply = await c.proxy.deliver(held[0] as Seen);
      if (target === 'command') assert.equal(reply.headers['idempotent-replayed'], 'true', `answered ${reply.status}`);
      await c.verify(key);
      await c.verify(later.key);
    });
  },

  async swapped(c) {
    const first = await c.act();
    const second = await c.act();
    c.proxy.plan((r) => r.key === first.key, { kind: 'gateway', status: 503 });
    await c.phone.coordinator.sync(true);
    await c.waits(first.key, 'idle');
    assert.equal(await c.count(second.key), 1, 'the later action went ahead of the one that failed');
    await c.settle();
    await c.verify(first.key);
    await c.verify(second.key);
  },

  async cut_request(c) {
    await each(c, async (target, key) => {
      const places: ((total: number, head: number) => number)[] = [() => 1, (_t, head) => Math.floor(head / 2), (_t, head) => head, (t, head) => head + Math.floor((t - head) / 2), (t) => t - 1];
      for (const at of places) {
        c.proxy.plan(c.hits(target, key), { kind: 'cut_request', at });
        await offline(c);
        await c.waits(key, 'offline');
      }
      if (target === 'command') assert.equal(await c.count(key), 0, 'part of a request does nothing');
      // The whole request arrives and the connection breaks at once: the server may or may not have finished it. The retry gives the one answer either way.
      c.proxy.plan(c.hits(target, key), { kind: 'cut_request', at: (t) => t });
      await offline(c);
      await c.settle();
      await c.verify(key);
    });
  },

  async cut_reply(c) {
    await each(c, async (target, key) => {
      const places: ((total: number, head: number) => number)[] = [() => 1, (_t, head) => Math.floor(head / 2), (_t, head) => head, (t) => t - 1];
      for (const at of places) {
        c.proxy.plan(c.hits(target, key), { kind: 'cut_reply', at });
        const { result } = await c.phone.coordinator.sync(true);
        if (result === 'done' && c.proxy.pending > 0) break; // the server had every piece already: nothing was left to cut
        assert.equal(result, 'offline');
        await c.waits(key, 'offline');
      }
      if (target === 'command') assert.equal(await c.count(key), 1);
      c.proxy.clear();
      await c.settle();
      await c.verify(key);
    });
  },

  async restart(c) {
    // The app is closed while the action waits.
    c.proxy.offline = true;
    const waiting = await c.act();
    await offline(c);
    await c.restart();
    assert.equal((await c.phone.item(waiting.key)).state, 'captured', 'the queue is on disk');
    c.proxy.offline = false;
    await c.settle();
    await c.verify(waiting.key);
    // The app is killed in the middle of a send, after the server decided.
    await each(c, async (target, key) => {
      const reached = new Promise<void>((resolve) => c.proxy.plan(c.hits(target, key), { kind: 'freeze', reached: resolve }));
      void c.phone.coordinator.sync(true).catch(() => undefined);
      await reached;
      await c.restart();
      assert.equal((await c.phone.item(key)).state, 'uploading', 'the restarted app finds the action half sent');
      await c.settle();
      await c.verify(key);
    });
  },

  async clock_ahead(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    c.phone.body.clockOffsetMs += 3 * HOUR;
    await offline(c);
    c.proxy.offline = false;
    await c.settle();
    const item = await c.verify(key);
    assert.equal(item.clockFlagged, true, 'the change is flagged (OFF-14)');
    assert.ok((await c.phone.coordinator.status()).reasons.includes('clock'), 'and the person is told');
  },

  async clock_back(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    c.phone.body.clockOffsetMs -= 3 * HOUR;
    await offline(c);
    c.proxy.offline = false;
    await c.settle();
    await c.verify(key);
  },

  async clock_repaired(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    c.phone.body.clockOffsetMs += 24 * HOUR;
    await sentByTheScreen(c, key); // the next try is set by the wrong clock, a day from now
    c.phone.body.clockOffsetMs -= 24 * HOUR;
    c.proxy.offline = false;
    await c.restart();
    // Nobody presses anything: the timer runs once within the longest waiting time.
    c.phone.body.clockOffsetMs += 15 * 60_000;
    await c.ask('advance', { seconds: 15 * 60 });
    await c.phone.coordinator.sync(false);
    const item = await c.verify(key);
    assert.equal(item.clockFlagged, false, 'the clock is right again when the action is sent');
  },

  async clock_nudged(c) {
    // Two actions on one record; between them the phone corrects its clock by a little and is restarted. They still go in the order they were made.
    c.proxy.offline = true;
    const { key, subject } = await c.act();
    c.phone.body.clockOffsetMs -= 40_000;
    await c.restart();
    const after = await c.phone.outbox.enqueue({ ...c.client.progressRequest(subject.id, { comment: 'Under way', workMinutes: 5 }), capturedAt: c.phone.clock.now() });
    c.proxy.offline = false;
    await c.settle();
    await c.verify(key);
    assert.equal((await c.phone.item(after.key)).state, 'accepted', JSON.stringify(await c.phone.item(after.key)));
  },

  async token_expired(c) {
    c.close();
    await c.open({ accessExpired: true });
    c.proxy.offline = true;
    const { key } = await c.act();
    await offline(c);
    c.proxy.offline = false;
    const before = c.phone.body.secure.session?.accessToken;
    await c.settle();
    await c.verify(key);
    assert.notEqual(c.phone.body.secure.session?.accessToken, before, 'the token was renewed');
    assert.equal(c.proxy.log.filter((d) => d.path === '/api/iam/auth/refresh' && d.status === 200).length >= 1, true);
  },

  async refresh_reply_lost(c) {
    c.close();
    await c.open({ accessExpired: true });
    const { key } = await c.act();
    c.proxy.plan((r) => r.path === '/api/iam/auth/refresh', { kind: 'drop_reply' });
    await offline(c);
    // The server gave a new token nobody heard of; the old one coming back looks like theft, so it ends the session (S1.05 ruling P6). The action stays.
    assert.equal((await c.phone.coordinator.sync(true)).result, 'session');
    await c.waits(key, 'session');
    assert.equal(await c.count(key), 0);
    const again = await c.ask('sign_in_again', { of: c.code });
    c.phone.body.secure.session = again;
    await c.settle();
    await c.verify(key);
  },

  async device_revoked(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    await offline(c);
    await c.ask('revoke', { of: c.code });
    c.proxy.offline = false;
    assert.equal((await c.phone.coordinator.sync(true)).result, 'wipe');
    assert.ok(c.phone.body.wipes >= 1, 'the app was told to erase');
    const { phone } = c;
    const outcome = await c.client.wipeDevice('revoked', {
      unsynced: () => phone.outbox.unsynced(),
      refreshToken: async () => phone.body.secure.session?.refreshToken ?? null,
      eraseDatabase: async () => { phone.kill(); rmSync(phone.body.file, { force: true }); },
      eraseFiles: async () => undefined,
      eraseKeys: async () => { phone.body.secure.session = null; },
      confirm: (token: string) => new Promise((resolve, reject) => {
        const fresh = Phone.start(c.client, c.proxy, c.host, { ...phone.body, file: ':memory:', wipes: 0 });
        fresh.then((p) => p.api.confirmWipeAnswer(token)).then(resolve, reject);
      }),
      keepPendingConfirmation: async () => undefined,
    });
    assert.deepEqual([outcome.discardedUnsynced, outcome.confirmed, outcome.failed], [1, true, []], 'the person is told how many actions went, the company that the phone is empty');
    assert.equal(await c.count(key), 0, 'a revoked phone changes nothing');
  },

  async permission_removed(c) {
    c.proxy.offline = true;
    const { key } = await c.act({ agoMs: 26 * HOUR });
    await offline(c);
    await c.ask('permission', { of: c.code, endedDaysAgo: 0 });
    try {
      c.proxy.offline = false;
      await c.settle();
      await c.verify(key); // judged by the authority at the capture (OFF-04)
    } finally {
      await c.ask('permission', { of: c.code, endedDaysAgo: null });
    }
  },

  async permission_missing(c) {
    const { key } = await c.act();
    await c.ask('permission', { of: c.code, endedDaysAgo: 2 });
    try {
      await c.settle();
      await c.verify(key);
    } finally {
      await c.ask('permission', { of: c.code, endedDaysAgo: null });
    }
  },

  async host_unavailable(c) {
    const { key } = await c.act();
    c.proxy.plan((r) => r.key === key, { kind: 'gateway', status: 503 }, 3);
    for (const [failures, wait] of [[1, 30], [2, 60], [3, 120]] as const) {
      await c.phone.coordinator.sync(false);
      const item = await c.phone.item(key);
      assert.deepEqual([item.state, item.failures], ['captured', failures]);
      const sent = c.proxy.log.length;
      await c.phone.outbox.flush(false);
      assert.equal(c.proxy.log.length, sent, 'it waits before the next try (OFF-09)');
      c.phone.body.clockOffsetMs += wait * 1000 + 1;
      await c.ask('advance', { seconds: wait });
    }
    await c.waits(key, 'failing'); // told plainly after the third failure
    await c.phone.coordinator.sync(false);
    await c.verify(key);
  },

  async host_restarted(c) {
    const { key } = await c.act();
    c.proxy.plan((r) => r.key === key, { kind: 'drop_reply' });
    await offline(c);
    assert.equal(await c.count(key), 1);
    c.proxy.upstreamPort = (await c.ask('restart_host')).port;
    await c.settle();
    await c.verify(key);
    assert.deepEqual(c.proxy.answered(key).map((d) => d.replayed), [false, true], 'the new process answers the first result');
  },

  async offline_too_long(c) {
    const { key } = await c.act({ agoMs: 80 * HOUR });
    await c.settle();
    await c.verify(key);
  },

  async customer_suspended(c) {
    await shut(c, 'suspended', 'errors.tenant.locked', { result: 'session', reason: 'shut' });
  },

  async licence_locked(c) {
    await shut(c, 'locked', 'errors.licence.locked', { result: 'session', reason: 'shut' });
  },

  async customer_read_only(c) {
    await shut(c, 'read_only', 'errors.tenant.read_only', { result: 'done', reason: 'idle' });
  },

  // The refusal of the upload is still under way when the customer opens (R-1972): the action must not go without its photograph.
  async customer_reopened(c) {
    for (const state of ['suspended', 'read_only']) {
      const { key } = await c.act();
      await customer(c, state)();
      try {
        c.proxy.plan((r) => r.path === '/api/sync/uploads', { kind: 'meanwhile', work: customer(c, 'open') });
        assert.deepEqual([(await c.phone.outbox.flush(true)).sent, c.proxy.pending], [1, 0]);
      } finally {
        await customer(c, 'open')();
      }
      assert.equal((await c.phone.item(key)).state, 'captured', `${state}: it waits with its photograph`);
      await c.settle();
      await c.verify(key);
    }
  },

  async app_too_old(c) {
    const lowest = (version: string) => () => c.ask('min_version', { version });
    try {
      const key = await turnedAway(c, 'errors.iam.device.update_required', { result: 'update', reason: 'update_required' }, lowest('9.0.0'), async () => {
        c.phone.body.appVersion = '9.0.0'; // the person updates the app; its next start tells the server
        await c.restart();
        await c.phone.api.refresh();
      });
      await c.settle();
      await c.verify(key);
    } finally {
      await lowest('1.0.0')();
    }
  },

  // The synchronisation's own addresses do not exist without the licence (404), so the timer hears nothing of it; a function's own screen does (403).
  async app_not_licensed(c) {
    const licensed = (on: boolean) => () => c.ask('app_licence', { on });
    // Nor does the upload's own address exist: the action waits for it (R-1978).
    const key = await turnedAway(c, c.kind.files > 0 ? 'errors.tenant.unavailable' : 'errors.iam.device.not_licensed', { result: 'offline', reason: 'offline' }, licensed(false), licensed(true));
    await c.settle();
    await c.verify(key);
  },

  // Blocking ends the session (R-1977): the same person signs in again and what waited goes.
  async device_blocked(c) {
    const key = await turnedAway(c, 'errors.iam.device.blocked', { result: 'session', reason: 'session' }, () => c.ask('trust', { of: c.code, action: 'block' }), async () => {
      await c.ask('trust', { of: c.code, action: 'trust' });
      const p = await c.ask('sign_in_again', { of: c.code });
      c.phone.body.secure.session = { accessToken: p.accessToken, refreshToken: p.refreshToken, sessionId: p.sessionId };
    });
    await c.settle();
    await c.verify(key);
  },

  async upload_expired(c) {
    const { key, subject } = await c.act();
    let pieces = 0;
    c.proxy.plan((r) => r.path.includes('/chunks/') && (pieces += 1) === 2, { kind: 'drop_request' });
    await offline(c);
    await c.ask('expire_uploads', { of: c.code, subject });
    await c.settle();
    assert.equal((await c.phone.item(key)).state, 'accepted', JSON.stringify(await c.phone.item(key)));
    const server = await c.effects(key);
    assert.deepEqual([server.count, server.files], [1, 1], 'the photograph is sent again from the start, once');
  },

  async storm(c) {
    for (const seed of [1, 2, 3]) {
      const { key } = await c.act();
      let state = seed * 7919;
      const next = (n: number) => { state = (state * 48271) % 2147483647; return state % n; };
      const strikes = (r: Seen) => r.path !== '/api/sync/entities' && !r.path.startsWith('/api/iam/');
      const chosen: string[] = [];
      for (let i = 0; i < 8; i += 1) {
        const at = next(1000) / 1000;
        const fault = ([
          { kind: 'drop_request' }, { kind: 'drop_reply' }, { kind: 'copies', count: 3 }, { kind: 'cut_request', at: (t: number) => Math.floor(t * at) }, { kind: 'cut_reply', at: (t: number) => Math.floor(t * at) },
          { kind: 'gateway', status: 502 },
        ] as const)[next(6)] as any;
        chosen.push(fault.kind);
        c.proxy.plan(strikes, fault);
        await c.phone.coordinator.sync(true);
        c.proxy.clear();
        if (next(3) === 0) await c.restart();
      }
      await c.settle();
      await c.verify(key).catch((error: Error) => { error.message = `[seed ${seed}: ${chosen.join(', ')}] ${error.message}`; throw error; });
    }
  },

  async period_locked(c) {
    c.proxy.offline = true;
    const { key } = await c.act();
    await offline(c);
    await c.ask('lock_period', { of: c.code });
    c.proxy.offline = false;
    await c.settle();
    await c.verify(key);
  },
};
