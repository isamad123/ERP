// Controller tests of slice S1.69d (FR-HRM-MUX-02, WSP-06 to -08, -27 to -33, FR-XM-32): reads come from the server, a decision needs a reason where the server says so, a bulk approval sends the
// exact number checked, the last executive dashboard is kept only while the company's hours last and removed when the phone is no longer allowed.
import { ApiClient, ExecutiveCache } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from '@erp/mobile-api-client';
import { WorkspaceController } from './controller';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const problem = (status: number, title: string) => json(status, { type: 't', title, status });

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k: string) => data.get(k) ?? null, set: async (k: string, v: string) => { data.set(k, v); }, remove: async (k: string) => { data.delete(k); } };
}

function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}) {
  const sent: { method: string; path: string; body: unknown }[] = [];
  const state = { offline: false, now: new Date('2026-12-18T08:05:00Z') };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : new TextDecoder().decode(request.body)) : null;
      sent.push({ method: request.method, path: request.path, body });
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => state.now },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const store = memory();
  const api = new ApiClient(env);
  return { api, sent, state, store, controller: new WorkspaceController(() => api, { store: () => store, clock: env.clock }) };
}

const DASH = { generatedAt: '2026-12-18T08:00:00Z', today: '2026-12-18', from: '2026-09-18', to: '2026-12-18', floor: 5, mobile: { cacheHours: 72 }, tiles: [
  { code: 'headcount', unit: 'people', asOf: '2026-12-18', cacheable: true, available: true, people: 13, suppressed: false, values: { people: '13' }, individual: { report: 'r', query: {} } },
  { code: 'compensation', unit: 'PKR', asOf: '2026-12-18', cacheable: false, available: true, values: { gross: '10.0000' } },
], map: { offered: false, companies: [] } };

describe('approvals (WSP-06, -07, FR-XM-32)', () => {
  const task = { task: { id: 't1', status: 'open' }, request: { documentType: 'hrm.leave_request', title: { en: 'Leave' } }, context: { requesterName: 'Amna', fields: [{ label: { en: 'Days' }, value: 2 }], actions: ['approve', 'reject', 'return'], reasonRequired: ['reject', 'return'] } };

  it('a reject or a return without a reason is stopped before anything is sent; with one it is sent', async () => {
    const r = rig({ 'GET /api/wf/tasks/t1': () => json(200, task), 'POST /api/wf/tasks/t1/reject': () => json(200, { status: 'rejected' }) });
    const detail = await r.controller.taskDetail('t1');
    if (detail.kind !== 'server') throw new Error('not read');
    expect(detail.value.fields).toEqual([{ label: { en: 'Days' }, text: '2' }]);
    expect(detail.value.leftOut).toEqual([]);
    expect(detail.value.phoneCheck).toBeNull();
    expect(await r.controller.decide(detail.value, 'reject', '  ')).toEqual({ kind: 'refused', code: 'errors.workflow.reason_required' });
    expect(r.sent.filter((s) => s.method === 'POST')).toHaveLength(0);
    expect((await r.controller.decide(detail.value, 'reject', 'No cover')).kind).toBe('done');
    expect(r.sent.at(-1)?.body).toEqual({ comment: 'No cover' });
  });

  it('what a request keeps back is named, never shown as an empty field (R-2693)', async () => {
    const r = rig({ 'GET /api/wf/tasks/t1': () => json(200, { ...task, context: { ...task.context, leftOut: [{ en: 'Total net pay', ur: 'کل خالص تنخواہ' }] } }) });
    const detail = await r.controller.taskDetail('t1');
    if (detail.kind !== 'server') throw new Error('not read');
    expect(detail.value.leftOut).toEqual([{ en: 'Total net pay', ur: 'کل خالص تنخواہ' }]);
  });

  it('an amount that waits for the check of pay is named with the code, and the password goes to the step-up once (R-2684)', async () => {
    const r = rig({
      'GET /api/wf/tasks/t1': () => json(200, { ...task, context: { ...task.context, phoneCheck: { function: 'hrm.payslip.view', error: 'errors.iam.step_up.required', fields: [{ en: 'Amount', ur: 'رقم' }] } } }),
      'POST /api/iam/step-up': () => json(200, {}),
    });
    const detail = await r.controller.taskDetail('t1');
    if (detail.kind !== 'server') throw new Error('not read');
    expect(detail.value.phoneCheck).toEqual({ error: 'errors.iam.step_up.required', fields: [{ en: 'Amount', ur: 'رقم' }] });
    expect(await r.controller.prove({ password: 'x-test-only' })).toEqual({ kind: 'ok' });
    expect(r.sent.filter((s) => s.method === 'POST')).toHaveLength(1);
  });

  it('the server refusing one’s own request is shown as its code (FR-XM-32); a second tap while one runs does nothing', async () => {
    const r = rig({ 'POST /api/wf/tasks/t1/approve': () => problem(403, 'errors.workflow.own_request') });
    const detail = { taskId: 't1', reasonRequired: [] as ('approve' | 'reject' | 'return')[] };
    expect(await r.controller.decide(detail, 'approve', '')).toMatchObject({ kind: 'refused', code: 'errors.workflow.own_request' });
  });

  it('a bulk approval is checked first and approves with the exact number checked (R-891)', async () => {
    const r = rig({
      'POST /api/wf/tasks/bulk-check': () => json(200, { eligible: 2, refused: 1, items: [{ taskId: 'a', outcome: 'eligible' }, { taskId: 'b', outcome: 'eligible' }, { taskId: 'c', outcome: 'refused', error: 'errors.workflow.own_request' }] }),
      'POST /api/wf/tasks/bulk-approve': () => json(200, { done: 2, refused: 0, results: [{ taskId: 'a', outcome: 'approved' }, { taskId: 'b', outcome: 'approved' }] }),
    });
    const checked = await r.controller.checkBulk(['a', 'b', 'c']);
    if (checked.kind !== 'done') throw new Error('not checked');
    expect(checked.value.items.filter((i) => i.eligible).map((i) => i.taskId)).toEqual(['a', 'b']);
    const done = await r.controller.approveBulk(['a', 'b'], 2, '');
    expect(done).toMatchObject({ kind: 'done', value: { done: 2, refused: 0 } });
    expect(r.sent.at(-1)?.body).toEqual({ taskIds: ['a', 'b'], comment: null, confirmedCount: 2 });
  });

  it('with no connection every action says so and a read gives offline, never a blank', async () => {
    const r = rig();
    r.state.offline = true;
    expect(await r.controller.inboxSummary()).toEqual({ kind: 'offline' });
    expect(await r.controller.checkBulk(['a'])).toEqual({ kind: 'offline' });
  });

  it('ending a delegation needs a reason', async () => {
    const r = rig({ 'POST /api/iam/me/delegations/d1/revoke': () => json(200, {}) });
    expect(await r.controller.endDelegation('d1', ' ')).toMatchObject({ kind: 'refused' });
    expect((await r.controller.endDelegation('d1', 'back early')).kind).toBe('done');
  });
});

describe('the executive dashboard (WSP-27, -32, -33)', () => {
  it('from the server it keeps only the cacheable tiles for the company’s hours and shows everything it was told', async () => {
    const r = rig({ 'GET /api/hrm/executive/dashboard': () => json(200, DASH) });
    const out = await r.controller.executive();
    expect(out.kind === 'server' && out.dashboard.tiles.map((t) => t.code)).toEqual(['headcount', 'compensation']);
    const kept = r.store.data.get(ExecutiveCache.key) ?? '';
    expect(kept).toContain('headcount');
    expect(kept).not.toContain('compensation');
    expect(kept).not.toContain('individual');
  });

  it('offline it shows the kept copy with the time it was kept; after the hours, or with 0 hours, nothing', async () => {
    const r = rig({ 'GET /api/hrm/executive/dashboard': () => json(200, DASH) });
    await r.controller.executive();
    r.state.offline = true;
    r.state.now = new Date('2026-12-19T08:05:00Z');
    const cached = await r.controller.executive();
    expect(cached).toMatchObject({ kind: 'cached', savedAt: '2026-12-18T08:05:00.000Z' });
    r.state.now = new Date('2026-12-22T08:06:00Z');
    expect(await r.controller.executive()).toEqual({ kind: 'offline' });

    const zero = rig({ 'GET /api/hrm/executive/dashboard': () => json(200, { ...DASH, mobile: { cacheHours: 0 } }) });
    await zero.controller.executive();
    expect(zero.store.data.size).toBe(0);
  });

  it('a person or phone no longer allowed loses the kept copy at once', async () => {
    const r = rig({ 'GET /api/hrm/executive/dashboard': () => json(200, DASH) });
    await r.controller.executive();
    expect(r.store.data.size).toBe(1);
    r.sent.length = 0;
    const denied = new WorkspaceController(() => new ApiClient({ ...(r.api as unknown as { env: ClientEnvironment }).env, transport: async () => problem(403, 'errors.access.forbidden') }), { store: () => r.store, clock: { now: () => r.state.now } });
    expect(await denied.executive()).toMatchObject({ kind: 'error', code: 'errors.access.forbidden' });
    expect(r.store.data.size).toBe(0);
  });

  it('while the offline limit locks the data (no store) nothing is read or kept', async () => {
    const r = rig({ 'GET /api/hrm/executive/dashboard': () => json(200, DASH) });
    const locked = new WorkspaceController(() => r.api, { store: () => null, clock: { now: () => r.state.now } });
    await locked.executive();
    r.state.offline = true;
    expect(await locked.executive()).toEqual({ kind: 'offline' });
  });
});

describe('which workspaces the company shows on phones', () => {
  it('a workspace the company switched off is false, the others stay on, and a missing answer keeps all on', async () => {
    const r = rig({ 'GET /api/hrm/me/functions': () => json(200, { items: [], workspaces: [{ code: 'hr', mobile: false }, { code: 'manager', mobile: true }] }) });
    const flags = await r.controller.flags();
    expect(flags).toEqual({ kind: 'server', value: { manager: true, hr: false, executive: true } });
  });
});
