import { ApiClient, OfflineStore } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, Uploader } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import type { FilePort, PickResult } from '../files/port';
import { ProfileController } from './controller';

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => json(status, { type: 't', title, status, ...extra });

function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}, files: Partial<FilePort> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : decoder.decode(request.body)) : null;
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-15T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  const uploads: unknown[] = [];
  const uploader = { run: async (name: string, request: unknown) => { uploads.push([name, request]); return { uploadId: 'u', fileId: 'f1', sent: 1 }; } } as unknown as Uploader;
  const port: FilePort = { pick: async () => ({ kind: 'cancelled' }), capture: async () => ({ kind: 'cancelled' }), share: async () => 'shared', ...files };
  let n = 0;
  const controller = new ProfileController({ api: () => api, store: () => store, clock: env.clock, newId: () => `local-${++n}`, files: port, uploader: () => uploader });
  return { controller, store, sent, state, uploads };
}

describe('profile controller (S1.68c; FR-HRM-MOB-60 to -63, EMP-08, OFF-01, FR-XM-32)', () => {
  it('MOB-60: the profile is the server\'s: the rules and the requests are a help, a refusal of them never stops the profile', async () => {
    const r = rig({
      'GET /api/hrm/me/profile': () => json(200, { employmentId: 'e1', employeeNo: 'E-1', person: { firstName: 'Ayesha' } }),
      'GET /api/hrm/me/profile/summary': () => json(200, { employmentId: 'e1', photo: { personId: 'p1', mode: 'approval', waiting: false } }),
      'GET /api/hrm/me/change-rules': () => problem(403, 'errors.access.forbidden'),
      'GET /api/hrm/me/change-requests': () => json(200, { items: [{ id: 'c1', kind: 'contact', status: 'applied', summary: 'value: 0300' }] }),
    });
    const loaded = await r.controller.load();
    expect(loaded.kind).toBe('server');
    if (loaded.kind === 'server') {
      expect(loaded.value.rules).toBeNull();
      expect(loaded.value.changes).toHaveLength(1);
    }
    r.state.offline = true;
    expect((await r.controller.load()).kind).toBe('offline');
    expect(await r.controller.photo('f1')).toBeNull();
  });

  it('MOB-61: the full number needs a fresh proof once: the first try asks, the second carries the password to the step-up call and shows it; a wrong password is told, never retried by itself', async () => {
    let allowed = false;
    const r = rig({
      'POST /api/iam/step-up': (body) => ((body as { currentPassword?: string }).currentPassword === 'right' ? ((allowed = true), json(200, { until: '2026-12-15T04:05:00Z', actions: [] })) : problem(400, 'errors.auth.reauthentication_failed')),
      'GET /api/hrm/me/bank-accounts/a1/reveal': () => (allowed ? json(200, { id: 'a1', iban: 'PK36MEZN0000000000009876' }) : problem(403, 'errors.iam.step_up.required')),
    });
    expect(await r.controller.reveal('a1')).toEqual({ kind: 'needs_proof' });
    expect(await r.controller.reveal('a1', { password: 'wrong' })).toEqual({ kind: 'proof_failed' });
    expect(await r.controller.reveal('a1', { password: 'right' })).toEqual({ kind: 'revealed', value: { accountNumber: null, iban: 'PK36MEZN0000000000009876' } });
    r.state.offline = true;
    expect(await r.controller.reveal('a1')).toEqual({ kind: 'offline' });
  });

  it('G4 MOB-62: a bank request needs a fresh proof, names the server\'s reason for a field, and without an answer nothing of it is kept on the phone', async () => {
    let proven = false;
    const r = rig({
      'POST /api/iam/step-up': () => { proven = true; return json(200, { until: '2026-12-15T04:05:00Z', actions: [] }); },
      'POST /api/hrm/me/bank-accounts/requests': (body) => (!proven ? problem(403, 'errors.iam.step_up.required') : (body as { changes: { iban: string }[] }).changes[0]?.iban === 'OLD' ? problem(409, 'errors.data.concurrency_conflict') : (body as { changes: { iban: string }[] }).changes[0]?.iban === 'BAD'
        ? problem(400, 'errors.data.invalid_request', { errors: { 'changes[0].iban': ['errors.hrm.bank_account.iban_invalid'] } }) : json(202, { status: 'pending', requestId: 'r1' })),
      'POST /api/hrm/me/bank-accounts/requests/r1/withdraw': () => problem(409, 'errors.hrm.bank_account.own_not_waiting'),
    });
    await r.store.open();
    const changes = [{ action: 'add', iban: 'PK36MEZN0000000000009876' }];
    expect(await r.controller.askBank(changes)).toEqual({ kind: 'needs_proof' });
    expect(await r.controller.askBank(changes, { password: 'right' })).toMatchObject({ kind: 'done' });
    expect(await r.controller.askBank([{ action: 'add', iban: 'BAD' }])).toEqual({ kind: 'refused', code: 'errors.hrm.bank_account.iban_invalid' });
    expect(await r.controller.askBank([{ action: 'add', iban: 'OLD' }])).toEqual({ kind: 'refused', code: 'errors.hrm.bank_account.stale' }); // R-3714: somebody else changed the accounts
    expect(await r.controller.withdrawBank('r1')).toEqual({ kind: 'refused', code: 'errors.hrm.bank_account.own_not_waiting' });
    r.state.offline = true;
    expect(await r.controller.askBank(changes)).toEqual({ kind: 'offline' });
    expect(await r.controller.phoneDrafts()).toEqual([]);
  });

  it('MOB-62: a form with gaps is not sent; a change is sent online; offline it is kept as a draft of form values only; the server\'s refusal names the field', async () => {
    const r = rig({
      'POST /api/hrm/me/change-requests': (body) => ((body as { proposed: { value?: string } }).proposed.value === 'bad' ? problem(400, 'errors.data.invalid_request', { errors: { value: ['errors.hrm.field.unknown_code'] } }) : json(201, { id: 'c9', kind: 'contact', status: 'applied' })),
    });
    expect(await r.controller.send({ kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: ' ' } })).toEqual({ kind: 'gaps', gaps: ['value'] });
    expect(r.sent).toHaveLength(0);
    expect(await r.controller.send({ kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: '0300' } })).toEqual({ kind: 'sent', status: 'applied' });
    expect(await r.controller.send({ kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: 'bad' } })).toMatchObject({ kind: 'refused', field: 'value', code: 'errors.hrm.field.unknown_code' });
    r.state.offline = true;
    await r.store.open();
    const offline = await r.controller.send({ kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: '12 Garden Road' } } });
    expect(offline.kind).toBe('kept_on_phone');
    expect(await r.controller.phoneDrafts()).toHaveLength(1);
    // A photo is never kept as a draft; it is a file, not a form value.
    expect(await r.controller.send({ kind: 'photo', entityId: null, proposed: { fileId: 'f' } })).toEqual({ kind: 'unavailable' });
    r.state.offline = false;
    const draft = (await r.controller.phoneDrafts())[0];
    await r.controller.send({ kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: 'x' } } }, draft?.id ?? null);
    expect(await r.controller.phoneDrafts()).toHaveLength(0);
  });

  it('MOB-63: a picture is checked on the device (type, size, resolution, flat) and only a good one is uploaded to the person\'s own record and then asked for; the camera permission and the size limit are said plainly', async () => {
    const good = new Uint8Array(150_000);
    good.set([0xff, 0xd8, 0xff, 0xc0, 0x00, 0x11, 0x08, 0x03, 0xe8, 0x03, 0xe8]);
    const picks: PickResult[] = [{ kind: 'file', file: { name: 'a.pdf', contentType: 'application/pdf', bytes: new TextEncoder().encode('%PDF-1.7') } }, { kind: 'file', file: { name: 'me.jpg', contentType: 'image/jpeg', bytes: good } }, { kind: 'denied' }, { kind: 'too_large' }];
    const r = rig({ 'POST /api/hrm/me/change-requests': () => json(202, { id: 'c1', kind: 'photo', status: 'submitted', instanceId: 'w1' }) }, { capture: async () => picks.shift() ?? { kind: 'failed' }, pick: async () => picks.shift() ?? { kind: 'failed' } });
    expect(await r.controller.choosePhoto('file')).toMatchObject({ kind: 'problems', problems: ['not_image'] });
    const ready = await r.controller.choosePhoto('camera');
    expect(ready.kind).toBe('ready');
    expect((await r.controller.choosePhoto('camera')).kind).toBe('denied');
    expect((await r.controller.choosePhoto('file')).kind).toBe('too_large');
    if (ready.kind === 'ready') {
      expect(await r.controller.sendPhoto('p1', ready.file)).toEqual({ kind: 'sent', status: 'submitted' });
      expect(r.uploads[0]).toMatchObject(['photo.p1', { ownerType: 'hrm.person_photos', ownerId: 'p1', isSensitive: false }]);
      expect(JSON.parse(r.sent.at(-1)?.body as string)).toEqual({ kind: 'photo', entityId: null, proposed: { fileId: 'f1' } });
      r.state.offline = true;
      expect(await r.controller.sendPhoto('p1', ready.file)).toMatchObject({ kind: 'refused', code: 'errors.client.offline' });
    }
  });

  it('EMP-08: a waiting request is withdrawn through the workflow; the server\'s answer is the person\'s', async () => {
    const r = rig({ 'POST /api/wf/instances/w1/withdraw': () => json(200, {}) });
    expect(await r.controller.withdraw({ id: 'c1', kind: 'address', status: 'submitted', summary: '', createdAt: null, instanceId: 'w1', returned: false, returnReason: null, proposed: {}, canResend: false, rowVersion: 1 })).toEqual({ kind: 'done' });
    expect(await r.controller.withdraw({ id: 'c1', kind: 'address', status: 'submitted', summary: '', createdAt: null, instanceId: null, returned: false, returnReason: null, proposed: {}, canResend: false, rowVersion: 1 })).toMatchObject({ kind: 'refused' });
  });
});
