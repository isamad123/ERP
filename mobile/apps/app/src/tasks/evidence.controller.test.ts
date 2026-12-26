import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { ApiClient, EvidenceShelf, Outbox, OfflineStore, Uploader, evidencePreparer, outboxStoreOf } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { DatabaseKeeper } from '../offline/keeper';
import type { EncryptedDatabase } from '../offline/keeper';
import type { LocationPort } from '../attendance/location';
import type { FilePort } from '../files/port';
import { TasksController } from './controller';

jest.mock('../../modules/erp-security/src', () => ({ setSecureWindow: async () => true, renderPdfPage: async () => null }));

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const ID = '0192a000-0000-7000-8000-000000000001';
const CP = '0192a000-0000-7000-8000-0000000000c1';
const COMPANY = '0192a000-0000-7000-8000-0000000000aa';
const receipt = (key: string, command: string, outcome = 'accepted', extra: Record<string, unknown> = {}) => ({ key, command, outcome, receivedAt: '2026-12-16T04:00:01Z', deviceTime: '2026-12-16T04:00:00Z', ...extra });
const notice = (acknowledged: boolean, locationEnabled = true) => ({ companyId: COMPANY, locationEnabled, acknowledged, accuracyThresholdM: 30, notice: { versionNo: 1, language: 'en', title: 'Where we note your position', body: 'At the start of a task only.' } });

/** A server with the task's reads, its commands, the location notice and the chunked uploads (the bytes of each piece are kept so a test can see what reached it). */
function rig(options: { events?: string[]; acknowledged?: boolean; startAnswer?: (body: Record<string, unknown>, key: string) => HttpResponse; chunkBytes?: number } = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false, acknowledged: options.acknowledged ?? true, failChunk: -1, failOpen: 0, pieces: new Map<number, number>(), completed: 0 };
  const detail = {
    id: ID, taskNo: 'TSK-2026-0001', title: 'Deliver the meter', priority: 'normal', status: 'acknowledged', overdue: false, dueDate: '2026-12-16', rowVersion: 1, companyId: COMPANY,
    type: { code: 'visit', name: { en: 'Visit' } }, checkpoints: [{ id: CP, sortOrder: 1, title: 'Door', required: false, evidenceKinds: ['photo'] }],
    evidenceRules: { photos: 1, documents: 0, signature: true, summaryRequired: false, workMinutesRequired: false }, locationEvents: options.events ?? ['start'],
    locationPolicy: { events: options.events ?? ['start'], outOfArea: 'flag', accuracyThresholdM: 25 }, assignedLocation: { latitude: 24.86, longitude: 67.01, radiusM: 100 },
  };
  const body = (r: HttpRequest): Record<string, unknown> => (r.body ? JSON.parse(typeof r.body === 'string' ? r.body : decoder.decode(r.body)) as Record<string, unknown> : {});
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const key = String(request.headers['idempotency-key'] ?? '');
      const path = request.path.split('?')[0] as string;
      if (path === `/api/hrm/tasks/${ID}`) return json(200, detail);
      if (path === '/api/hrm/attendance/location-notice') return json(200, notice(state.acknowledged));
      if (path === '/api/hrm/attendance/location-notice/acknowledge') { state.acknowledged = true; return json(201, {}); }
      if (path === '/api/doc/attachments') return json(200, []);
      if (path === '/api/sync/uploads' && request.method === 'POST' && state.failOpen > 0) { state.failOpen -= 1; return json(503, { title: 'errors.server.unavailable' }); }
      if (path === '/api/sync/uploads' && request.method === 'POST') return json(201, receipt(key, 'kernel.upload', 'accepted', { resultRef: 'up-1' }));
      if (path === '/api/sync/uploads/up-1') return json(200, { missing: [0, 1, 2].filter((i) => !state.pieces.has(i)) });
      const piece = /^\/api\/sync\/uploads\/up-1\/chunks\/(\d+)$/.exec(path);
      if (piece) {
        const n = Number(piece[1]);
        if (n === state.failChunk) { state.failChunk = -1; throw new Error('network'); }
        state.pieces.set(n, (request.body as Uint8Array).length);
        return json(200, {});
      }
      if (path === '/api/sync/uploads/up-1/complete') { state.completed += 1; return json(200, { fileId: 'file-photo' }); }
      if (request.method === 'POST' && path.startsWith(`/api/hrm/tasks/${ID}/`)) {
        const name = path.split('/').slice(5).join('/');
        const code = name.startsWith('checkpoints') ? 'hrm.task.checkpoint' : `hrm.task.${name.replace('-', '_')}`;
        if (name === 'start' && options.startAnswer) return options.startAnswer(body(request), key);
        const location = body(request).location ? { result: 'inside', flagged: false, distanceM: 0 } : null;
        return json(201, { taskId: ID, status: 'in_progress', location, receipt: receipt(key, code) });
      }
      return json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-16T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async (b) => `h${b.length}`,
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const outbox = new Outbox(api, outboxStoreOf(store), env.clock, () => `key-${String(++n).padStart(8, '0')}`);
  // The recording location provider: every question asked of the phone's position is counted (Build item 13: zero outside the configured events).
  const asked: string[] = [];
  const location: LocationPort = {
    permission: async () => { asked.push('permission'); return 'granted'; },
    request: async () => { asked.push('request'); return 'granted'; },
    servicesEnabled: async () => { asked.push('services'); return true; },
    fix: async (timeout, goodEnough) => { asked.push(`fix:${timeout}:${goodEnough}`); return { latitude: 24.861234, longitude: 67.010987, accuracyM: 9, mock: false }; },
    openSettings: () => undefined,
  };
  const photo = new Uint8Array(250).fill(7);
  const files: FilePort = {
    capture: async () => ({ kind: 'file', file: { name: 'photo-1.jpg', contentType: 'image/jpeg', bytes: photo } }),
    pick: async () => ({ kind: 'file', file: { name: 'receipt.pdf', contentType: 'application/pdf', bytes: new Uint8Array(10) } }),
    share: async () => 'shared',
  };
  let refs = 0;
  const controller = new TasksController({
    api: () => api, outbox: () => outbox, store: () => store, clock: env.clock, timeZone: () => 'Asia/Karachi', changed: async () => undefined,
    location, files, language: () => 'en', newRef: () => `ref-${++refs}`,
  });
  const uploader = new Uploader(api, store, env.sha256, options.chunkBytes ?? 100, () => `up-key-${++refs}`);
  outbox.setPreparer(evidencePreparer(new EvidenceShelf(store), async (name, request, recorded) => (await uploader.run(name, request, undefined, recorded)).fileId));
  const commands = () => sent.filter((r) => r.method === 'POST' && r.path.startsWith('/api/hrm/tasks/'));
  return { controller, store, outbox, state, asked, commands, body, sent, task: async () => { const o = await controller.open(ID); if (o.kind !== 'server') throw new Error('no task'); return o.value; } };
}

describe('tasks controller, part b (S1.70b; FR-HRM-MOB-91, -93, TFA-29, -35, -37 to -43, OFF-13, PRV)', () => {
  it('TFA-37, -38, Build item 13: the phone is asked for a position only at the events the task names; never at accept, progress or a checkpoint here', async () => {
    const r = rig({ events: ['start'] });
    await r.store.open();
    const task = await r.task();
    await r.controller.acknowledge(ID);
    expect(r.asked).toEqual([]);
    await r.controller.start(task);
    expect(r.asked).toEqual(['services', 'permission', 'fix:20000:20']); // one fix, foreground, stopping at the smaller of the type's 25 m and 20 m
    const startBody = r.body(r.commands().at(-1) as HttpRequest);
    expect(startBody.location).toEqual({ status: 'ok', latitude: 24.861234, longitude: 67.010987, accuracyM: 9, mockLocation: false });
    r.asked.length = 0;
    await r.controller.progress({ ...task, status: 'in_progress' }, { comment: 'half done' });
    await r.controller.checkpoint({ ...task, status: 'in_progress' }, CP, 'ok');
    expect(r.asked).toEqual([]);
    expect(r.body(r.commands().at(-1) as HttpRequest).location).toBeUndefined();
  });

  it('PRV, review S1.68 M2: once the server answered, the position is gone from the phone\'s copy and the verdict stays', async () => {
    const r = rig({ events: ['start'] });
    await r.store.open();
    const out = await r.controller.start(await r.task());
    expect(out).toMatchObject({ kind: 'sent', view: { state: 'accepted', location: { state: 'checked', result: 'inside' } } });
    const kept = JSON.stringify(await r.outbox.list());
    expect(kept).not.toContain('24.861234');
    expect(kept).not.toContain('67.010987');
  });

  it('TFA-35: the notice comes before the first position; nothing is asked of the phone until it is accepted', async () => {
    const r = rig({ events: ['start'], acknowledged: false });
    await r.store.open();
    const task = await r.task();
    const first = await r.controller.start(task);
    expect(first.kind).toBe('notice');
    expect(r.asked).toEqual([]);
    expect(r.commands()).toHaveLength(0);
    expect(await r.controller.acceptNotice((first as unknown as { notice: never }).notice)).toBe('acknowledged');
    const second = await r.controller.start(task);
    expect(second.kind).toBe('sent');
    expect(r.asked.some((a) => a.startsWith('fix'))).toBe(true);
  });

  it('TFA-35, PRV-06 (S1.76b, R-1805): before the company has published any notice no position is taken for a task step either; the step says that there is none', async () => {
    const r = rig({ events: ['start'] });
    await r.store.open();
    const task = await r.task();
    jest.spyOn(r.controller, 'notice').mockResolvedValue({ ...notice(false), notice: null } as never);
    await r.controller.start(task);
    expect(r.asked).toEqual([]);
    const location = r.body(r.commands().at(-1) as HttpRequest).location as Record<string, unknown>;
    expect(location).not.toHaveProperty('latitude');
  });

  it('TFA-38: with the company\'s location switched off no position is taken and none is sent', async () => {
    const r = rig({ events: ['start'] });
    await r.store.open();
    r.state.acknowledged = true;
    const task = await r.task();
    jest.spyOn(r.controller, 'notice').mockResolvedValue({ ...notice(true, false) } as never);
    await r.controller.start(task);
    expect(r.asked).toEqual([]);
    expect(r.body(r.commands().at(-1) as HttpRequest).location).toBeUndefined();
  });

  it('TFA-41: outside a "block" task the step is refused with the distance; outside a "flag" task a reason is asked and the step is sent again with it, replacing the refused one', async () => {
    let answers = 0;
    const r = rig({
      events: ['start'],
      startAnswer: (body, key) => {
        answers += 1;
        const location = body.location as Record<string, unknown>;
        if (!location.reason) return json(400, { title: 'errors.hrm.task.location.reason_required', result: 'outside', distanceM: 140, receipt: receipt(key, 'hrm.task.start', 'rejected', { errorCode: 'errors.hrm.task.location.reason_required' }) });
        return json(200, { id: ID, status: 'in_progress', location: { checkedAt: true, result: 'outside', flagged: true, distanceM: 140 }, receipt: receipt(key, 'hrm.task.start') });
      },
    });
    await r.store.open();
    const task = await r.task();
    const refused = await r.controller.start(task);
    expect(refused).toMatchObject({ kind: 'sent', view: { state: 'refused', reason: 'errors.hrm.task.location.reason_required', location: { state: 'checked', result: 'outside', distanceM: 140 } } });
    const key = (refused as { view: { key: string } }).view.key;
    const again = await r.controller.start(task, { reason: 'The meter is behind the market', replaces: key });
    expect(again).toMatchObject({ kind: 'sent', view: { state: 'accepted', location: { result: 'outside', flagged: true, distanceM: 140 } } });
    expect((r.body(r.commands().at(-1) as HttpRequest).location as Record<string, unknown>).reason).toBe('The meter is behind the market');
    expect((await r.outbox.list()).map((i) => i.key)).not.toContain(key); // the refused capture was replaced
    expect(answers).toBe(2);
  });

  it('OFF-13, MOB-93: photographs and the signature wait encrypted; an interrupted upload resumes where it stopped; the original leaves the phone once the server has it', async () => {
    const r = rig({ events: [] });
    await r.store.open();
    const task = { ...(await r.task()), status: 'in_progress' };
    expect(await r.controller.takePhoto(ID, null)).toMatchObject({ kind: 'added' });
    expect(await r.controller.saveSignature(ID, [[{ x: 10, y: 10 }, { x: 50, y: 40 }, { x: 90, y: 60 }, { x: 120, y: 80 }, { x: 160, y: 90 }]])).toMatchObject({ kind: 'added', item: { kind: 'signature', contentType: 'image/png' } });
    const drafts = (await r.controller.evidence(ID)).drafts;
    expect(drafts.map((d) => d.kind)).toEqual(['photo', 'signature']);
    expect(await r.controller.preview(drafts[0]?.ref as string)).toHaveLength(250);

    // Offline: the submission waits with its files.
    r.state.offline = true;
    const queued = await r.controller.submit(task, { recipientName: 'Ali Raza' }, []);
    expect(queued).toMatchObject({ kind: 'sent', view: { state: 'waiting', evidence: 2 } });
    expect((await r.controller.evidence(ID)).drafts).toEqual([]);

    // The connection comes back and drops in the middle of the photograph's second piece: nothing is lost and the submission still waits.
    r.state.offline = false;
    r.state.failChunk = 1;
    await r.controller.sendNow();
    expect((await r.outbox.list())[0]).toMatchObject({ state: 'captured' });
    expect([...r.state.pieces.keys()]).toEqual([0]);
    expect(r.commands()).toHaveLength(0);

    // The next send resumes from the missing pieces only, then the submission goes with the signature's file id and the name.
    await r.controller.sendNow();
    expect([...r.state.pieces.keys()].sort()).toEqual([0, 1, 2]);
    expect(r.sent.filter((q) => q.path === '/api/sync/uploads/up-1/chunks/0')).toHaveLength(1); // piece 0 was not sent twice
    const submit = r.body(r.commands().at(-1) as HttpRequest);
    expect(submit).toMatchObject({ recipientName: 'Ali Raza', signatureFileId: 'file-photo' });
    expect(submit.fileIds).toBeUndefined();
    const shelf = new EvidenceShelf(r.store);
    for (const item of await shelf.all()) expect(await shelf.bytes(item.ref)).toBeNull(); // the originals are gone from the phone
    await r.controller.evidence(ID);
    expect(await shelf.all()).toEqual([]); // the accepted submission settled its files
  });

  it('review S1.70b M2: a checkpoint whose photograph upload fails for a moment holds back the submission of the same task; both then go in order', async () => {
    const r = rig({ events: [] });
    await r.store.open();
    const task = { ...(await r.task()), status: 'in_progress' };
    r.state.offline = true;
    await r.controller.takePhoto(ID, CP);
    await r.controller.checkpoint(task, CP, 'Door photographed');
    await r.controller.submit({ ...task, evidenceRules: { ...task.evidenceRules, photos: 0, signature: false } }, {}, await r.controller.queued(ID));
    r.state.offline = false;
    r.state.failOpen = 1;
    await r.controller.sendNow();
    expect(r.commands()).toHaveLength(0); // neither the checkpoint (its photograph did not go) nor the submission behind it
    expect((await r.outbox.list()).map((i) => i.state)).toEqual(['captured', 'captured']);
    await r.controller.sendNow();
    expect(r.commands().map((q) => q.path.split('/').slice(5).join('/'))).toEqual([`checkpoints/${CP}/complete`, 'submit']);
  });

  it('a photograph is retaken or removed before it is sent; one queued with an action cannot be removed from under it', async () => {
    const r = rig({ events: [] });
    await r.store.open();
    await r.controller.takePhoto(ID);
    const [first] = (await r.controller.evidence(ID)).drafts;
    await r.controller.removeEvidence(ID, first?.ref as string);
    expect((await r.controller.evidence(ID)).drafts).toEqual([]);
    await r.controller.takePhoto(ID);
    r.state.offline = true;
    await r.controller.progress({ ...(await (async () => { r.state.offline = false; const t = await r.task(); r.state.offline = true; return t; })()), status: 'in_progress' }, { comment: 'pictures' });
    const { queued } = await r.controller.evidence(ID);
    expect(queued).toHaveLength(1);
    await r.controller.removeEvidence(ID, queued[0]?.ref as string);
    expect((await r.controller.evidence(ID)).queued).toHaveLength(1);
  });

  it('OFF-12, Build item 12: sign-out and wipe erase the database, and with it every file and position waiting on the phone', async () => {
    const files = new Map<string, ReturnType<typeof sqlitePort>>();
    const secrets = new Map<string, string>();
    const keeper = new DatabaseKeeper({
      keys: { get: async (k) => secrets.get(k) ?? null, set: async (k, v) => { secrets.set(k, v); }, remove: async (k) => { secrets.delete(k); } },
      randomBytes: (n) => new Uint8Array(n).fill(1),
      open: async (name): Promise<EncryptedDatabase> => { const port = files.get(name) ?? sqlitePort(); files.set(name, port); return { ...port, close: async () => undefined }; },
      deleteFiles: async () => { files.clear(); },
    }, 'erp.db');
    const store = await keeper.open(false);
    const shelf = new EvidenceShelf(store as OfflineStore);
    await shelf.add({ ref: 'p1', ownerType: 'hrm.tasks', ownerId: ID, kind: 'photo', name: 'p.jpg', contentType: 'image/jpeg', takenAt: '2026-12-16T04:00:00Z', checkpointId: null }, new Uint8Array([1, 2]));
    expect(await shelf.bytes('p1')).not.toBeNull();
    await keeper.erase();
    const reopened = await keeper.open(false);
    expect(await new EvidenceShelf(reopened as OfflineStore).all()).toEqual([]);
    expect(await new EvidenceShelf(reopened as OfflineStore).bytes('p1')).toBeNull();
  });
});

describe('never in the background (S1.70b item 13; FR-HRM-MOB-44, MOB-91, R-1015)', () => {
  it('the task code takes a position only through the foreground port\'s one fix inside an action: no watch, no timer, no background task', () => {
    const dir = join(__dirname);
    const sources = readdirSync(dir).filter((f) => /\.(ts|tsx)$/.test(f) && !/\.test\./.test(f)).map((f) => readFileSync(join(dir, f), 'utf8'));
    for (const source of sources) {
      expect(source).not.toMatch(/watchPosition|startLocationUpdates|setInterval|TaskManager|BackgroundTask|ACCESS_BACKGROUND_LOCATION/);
    }
    expect(sources.join('\n').match(/\.fix\(FIX_TIMEOUT_MS/g)).toHaveLength(1); // the one place a position is asked for: the controller's step
  });
});
