import { ApiClient, Outbox, OfflineStore, SyncCoordinator, UploadTracker, captureWithinLimit, outboxStoreOf, readPush, registerPush, unregisterPush } from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse } from './index.ts';
import { sqlitePort } from '../../../tests/support/sqlPort.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });

function rig(handler: (r: HttpRequest) => HttpResponse | Error) {
  const sent: HttpRequest[] = [];
  const now = new Date('2026-12-14T08:00:00Z');
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const out = handler(request);
      if (out instanceof Error) throw out;
      return out;
    },
    clock: { now: () => now },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const outbox = new Outbox(api, outboxStoreOf(store), env.clock, () => `key-${String(++n).padStart(4, '0')}`);
  const result = { api, store, outbox, sent, coordinator: new SyncCoordinator(api, store, outbox, env.clock) };
  return result;
}

const entities = [{ entity: 'test.notes', conflict: 'server_wins', allowed: true, pageSize: 50 }, { entity: 'hrm.hidden', conflict: 'server_wins', allowed: false, pageSize: 50 }];

describe('sync coordinator (FR-HRM-OFF-10, OFF-11, OFF-15)', () => {
  const online = (r: HttpRequest) => {
    if (r.path === '/api/sync/entities') return json(200, entities);
    if (r.path.startsWith('/api/sync/test.notes')) return json(200, { entity: 'test.notes', reset: false, rows: [{ id: 'n1', changedAt: '2026-12-14T07:00:00Z', removed: false, data: { title: 'x' } }], token: 't1', hasMore: false, serverTime: '2026-12-14T08:00:00Z' });
    return json(201, { key: r.headers['idempotency-key'], command: 'c', outcome: 'accepted', receivedAt: '2026-12-14T08:00:01Z' });
  };

  it('makes the tables of allowed entities only, pulls them, sends the outbox and records the time', async () => {
    const r = rig(online);
    await r.store.open();
    await r.outbox.enqueue({ command: 'c', path: '/api/x', body: {} });
    const out = await r.coordinator.sync();
    expect(out).toMatchObject({ result: 'done', pulled: 1, sent: 1 });
    expect(await r.store.entityList()).toEqual(['test.notes']);
    expect((await r.coordinator.status())).toMatchObject({ waiting: 0, accepted: 1, upToDate: true, lastSyncedAt: '2026-12-14T08:00:00.000Z' });
  });

  it('a lost connection leaves the queue and is reported as offline with no sync time', async () => {
    const r = rig((req) => (req.path === '/api/sync/entities' ? new Error('down') : online(req)));
    await r.store.open();
    await r.outbox.enqueue({ command: 'c', path: '/api/x', body: {} });
    expect((await r.coordinator.sync()).result).toBe('offline');
    const status = await r.coordinator.status();
    expect(status).toMatchObject({ waiting: 1, lastSyncedAt: null, upToDate: false });
    expect(status.reasons).toContain('offline');
  });

  it('OFF-11: while the data is locked nothing is read or sent', async () => {
    const r = rig(online);
    await r.store.open();
    r.coordinator.setLocked(true);
    expect((await r.coordinator.sync()).result).toBe('locked');
    expect(r.sent).toHaveLength(0);
    expect((await r.coordinator.status()).reasons).toContain('locked');
  });

  it('a wipe order, an old app and an ended session are reported as such', async () => {
    for (const [answer, result] of [[json(401, { title: 'errors.iam.device.wipe_required' }), 'wipe'], [json(426, { title: 'errors.iam.device.update_required', minVersion: '2.0.0' }), 'update'], [json(401, { title: 'errors.iam.session.ended' }), 'session']] as const) {
      const r = rig(() => answer);
      await r.store.open();
      expect((await r.coordinator.sync()).result).toBe(result);
    }
  });

  it('S1.76a R-1794: a person whose rights were taken away still gets what they did before it judged: the queue goes, then the refusal is reported', async () => {
    const r = rig((req) => (req.path === '/api/sync/entities' ? json(403, { title: 'errors.access.forbidden' }) : online(req)));
    await r.store.open();
    await r.outbox.enqueue({ command: 'c', path: '/api/x', body: {} });
    expect(await r.coordinator.sync()).toMatchObject({ result: 'session', sent: 1 });
    expect((await r.outbox.list())[0]?.state).toBe('accepted');
  });

  it('S1.76a R-1794: a blocked phone sends nothing', async () => {
    const r = rig(() => json(403, { title: 'errors.iam.device.blocked' }));
    await r.store.open();
    await r.outbox.enqueue({ command: 'c', path: '/api/x', body: {} });
    expect(await r.coordinator.sync()).toMatchObject({ result: 'session', sent: 0 });
    expect((await r.outbox.list())[0]?.state).toBe('captured');
  });

  for (const [name, refusal] of [
    ['a suspended customer', json(403, { title: 'errors.tenant.locked' })],
    ['a locked licence', json(403, { title: 'errors.licence.locked' })],
    ['a gateway in front of the server', { status: 403, headers: {}, body: encoder.encode('<html>Forbidden</html>') }],
  ] as const) {
    it(`S1.76a R-1794 (review H1): ${name} refuses everything: the queue waits, positions included, and goes once the server is open again`, async () => {
      let shut = true;
      const r = rig((req) => (shut ? refusal : online(req)));
      await r.store.open();
      await r.outbox.enqueue({ command: 'punch', path: '/api/x', body: { latitude: 24.8, direction: 'in' }, redactOnSettle: ['latitude'] });
      await r.outbox.enqueue({ command: 'ticket', path: '/api/y', body: {} });
      expect(await r.coordinator.sync()).toMatchObject({ result: 'session', sent: 0 });
      expect(r.sent.map((s) => s.path)).toEqual(['/api/sync/entities']);
      expect((await r.outbox.list()).map((i) => [i.state, i.attempts])).toEqual([['captured', 0], ['captured', 0]]);
      shut = false;
      expect(await r.coordinator.sync(true)).toMatchObject({ result: 'done', sent: 2 });
      expect(JSON.parse(r.sent.find((s) => s.path === '/api/x')!.body as string)).toEqual({ latitude: 24.8, direction: 'in' });
      expect((await r.outbox.list()).map((i) => i.state)).toEqual(['accepted', 'accepted']);
    });
  }

  for (const [code, status, result] of [['update_required', 426, 'update'], ['not_licensed', 403, 'session'], ['blocked', 403, 'session']] as const) {
    it(`S1.76a R-1977: errors.iam.device.${code}: the timer sends nothing, a screen's send leaves the queue as it was made, and it goes afterwards`, async () => {
      let away = true;
      const r = rig((req) => (away ? json(status, { title: `errors.iam.device.${code}` }) : online(req)));
      await r.store.open();
      const body = { latitude: 24.8, direction: 'in' };
      await r.outbox.enqueue({ command: 'punch', path: '/api/x', body, redactOnSettle: ['latitude'] });
      await r.outbox.enqueue({ command: 'ticket', path: '/api/y', body: { text: 'words' }, redactOnAccept: ['text'] });
      expect(await r.coordinator.sync()).toMatchObject({ result, sent: 0 }); // the timer
      expect(await r.outbox.flush(true)).toMatchObject({ sent: 2, rejected: 0 }); // a screen
      expect((await r.outbox.list()).map((i) => [i.key, i.state, i.body])).toEqual([['key-0001', 'captured', body], ['key-0002', 'captured', { text: 'words' }]]);
      away = false;
      expect(await r.coordinator.sync(true)).toMatchObject({ result: 'done', sent: 2 });
      expect((await r.outbox.list()).map((i) => i.state)).toEqual(['accepted', 'accepted']);
    });
  }

  it('S1.76a R-1973: a shut customer is never told as an ended session (signing out would erase the queue); an ended session still is, and both go once the server answers', async () => {
    let answer: HttpResponse | null = json(403, { title: 'errors.tenant.locked' });
    const r = rig((req) => answer ?? online(req));
    await r.store.open();
    const reasons = async () => { await r.coordinator.sync(true); return (await r.coordinator.status()).reasons; };
    expect(await reasons()).toEqual(['shut']);
    answer = json(401, { title: 'errors.iam.session.ended' });
    expect(await reasons()).toEqual(['session']);
    answer = json(403, { title: 'errors.licence.locked' });
    expect(await reasons()).toEqual(['shut']);
    answer = json(426, { title: 'errors.iam.device.update_required', minVersion: '9.0.0' });
    expect(await reasons()).toEqual(['update_required']); // open again, and the app too old meanwhile: the bar asks for the update (review N1)
    answer = null;
    expect(await reasons()).toEqual(['idle']);
  });

  it('S1.76a R-1970, R-1873: a read-only customer still answers reads: the synchronisation finishes, and the queue it sent waits, to go when the customer is open again', async () => {
    let shut = true;
    const r = rig((req) => (shut && req.method !== 'GET' ? json(403, { title: 'errors.tenant.read_only' }) : online(req)));
    await r.store.open();
    await r.outbox.enqueue({ command: 'punch', path: '/api/x', body: { latitude: 24.8 }, redactOnSettle: ['latitude'] });
    expect(await r.coordinator.sync()).toMatchObject({ result: 'done', pulled: 1, sent: 1 });
    expect((await r.outbox.list())[0]).toMatchObject({ key: 'key-0001', state: 'captured', body: { latitude: 24.8 }, reason: 'errors.tenant.read_only' });
    expect(await r.coordinator.status()).toMatchObject({ waiting: 1, rejected: 0, upToDate: false });
    shut = false;
    expect(await r.coordinator.sync(true)).toMatchObject({ result: 'done', sent: 1 });
    expect((await r.outbox.list())[0]).toMatchObject({ key: 'key-0001', state: 'accepted' });
  });

  it('OFF-15: a policy limit trims an entity after the pull', async () => {
    const r = rig(online);
    r.coordinator = new SyncCoordinator(r.api, r.store, r.outbox, { now: () => new Date('2026-12-14T08:00:00Z') }, () => 0);
    await r.store.open();
    await r.coordinator.sync();
    expect(await r.store.count('test.notes')).toBe(0);
  });
});

describe('push registration (FR-HRM-NTF-01, NTF-15, NTF-06)', () => {
  it('registers, and says "not enabled" without a company provider; a build with no push configuration is "unavailable"', async () => {
    const ok = rig(() => json(200, {}));
    expect(await registerPush(ok.api, 'token-1')).toBe('registered');
    expect(ok.sent[0]?.path).toBe('/api/ntf/push-tokens');
    const none = rig(() => json(400, { title: 'errors.ntf.push.provider_unknown' }));
    expect(await registerPush(none.api, 'token-1')).toBe('not_enabled');
    expect(await registerPush(none.api, null)).toBe('unavailable');
    expect(none.sent).toHaveLength(1);
    expect(await registerPush(rig(() => new Error('down')).api, 'token-1')).toBe('offline');
    expect(await registerPush(rig(() => json(400, { title: 'errors.ntf.push.token_invalid' })).api, 'token-1')).toBe('invalid');
  });

  it('turning push off ends the token; an unknown token or no connection is not an error', async () => {
    const r = rig(() => json(200, {}));
    await unregisterPush(r.api);
    expect(r.sent[0]).toMatchObject({ method: 'DELETE', path: '/api/ntf/push-tokens/fcm' });
    await expect(unregisterPush(rig(() => new Error('down')).api)).resolves.toBeUndefined();
  });

  it('NTF-06: a push is read as only titleKey, link and language; anything else is ignored', () => {
    expect(readPush({ titleKey: 'notifications.push.leave', link: '/me/leave', language: 'ur', amount: '1000', body: 'secret' })).toEqual({ titleKey: 'notifications.push.leave', link: '/me/leave', language: 'ur' });
    expect(readPush('nonsense')).toEqual({ titleKey: null, link: null, language: null });
  });
});

describe('evidence photos (FR-HRM-OFF-13)', () => {
  it('retakes at a lower quality until the photo fits, then refuses plainly', async () => {
    const sizes: Record<number, number> = { 0.8: 3000, 0.6: 1500, 0.4: 900, 0.25: 500 };
    const asked: number[] = [];
    const ok = await captureWithinLimit(async (q) => { asked.push(q); return { uri: 'f', bytes: new Uint8Array(sizes[q] as number) }; }, 2000);
    expect(ok).toMatchObject({ ok: true, quality: 0.6 });
    expect(asked).toEqual([0.8, 0.6]);
    expect(await captureWithinLimit(async () => ({ uri: 'f', bytes: new Uint8Array(5000) }), 2000)).toEqual({ ok: false, reason: 'too_large' });
  });

  it('tracks progress and failures of an upload so the screen can offer retry', () => {
    const t = new UploadTracker();
    t.progress('p', 1, 4);
    t.failed('p', 'errors.client.offline');
    t.progress('p', 2, 4);
    expect(t.list()).toEqual([{ name: 'p', sent: 2, total: 4, failures: 1, lastError: 'errors.client.offline' }]);
    t.done('p');
    expect(t.list()).toEqual([]);
  });
});
