import { ApiClient, LeaveDrafts, OfflineStore } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, LeaveInput, LeaveRow } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { LeaveController, refusalCode } from './controller';

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const problem = (status: number, title: string, extra: Record<string, unknown> = {}) => json(status, { type: 't', title, status, ...extra });

const INPUT: LeaveInput = { leaveTypeId: 't1', startDate: '2026-12-21', endDate: '2026-12-22', reason: 'Family event' };
const ROW: LeaveRow = {
  id: 'r1', requestNo: 'LV-1', leaveTypeId: 't1', leaveTypeName: { en: 'Annual' }, unit: 'half_day', status: 'draft', startDate: '2026-12-21', endDate: '2026-12-22', startPart: 'full', endPart: 'full', days: 2,
  hours: null, reason: null, files: 0, workflowInstanceId: 'i1', actions: ['submit', 'edit', 'cancel'], rowVersion: 3,
};

/** A server that answers by path; `offline` makes every request fail as a lost network would. */
function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false, gate: null as Promise<void> | null };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      if (state.gate) await state.gate;
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : decoder.decode(request.body)) : null;
      const key = `${request.method} ${request.path.split('?')[0]}`;
      const answer = answers[key];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-14T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const controller = new LeaveController({ api: () => api, store: () => store, clock: env.clock, newId: () => `local-${++n}` });
  return { controller, store, sent, state };
}

describe('leave controller (S1.68b; FR-HRM-MOB-50 to -52, LVE-04, LVE-17, OFF-01, FR-XM-32)', () => {
  it('MOB-50: balances and history are the server\'s, never kept on the phone; without a connection the screen is told so', async () => {
    const r = rig({
      'GET /api/hrm/me/leave/summary': () => json(200, { employmentId: 'e1', balances: [], holidays: null }),
      'GET /api/hrm/me/leave/requests': () => json(200, { total: 0, limit: 20, offset: 0, items: [] }),
    });
    expect((await r.controller.summary()).kind).toBe('server');
    expect((await r.controller.history({ status: 'approved' })).kind).toBe('server');
    r.state.offline = true;
    expect((await r.controller.summary()).kind).toBe('offline');
    expect((await r.controller.history()).kind).toBe('offline');
    await r.store.open();
    expect(await r.store.get('hrm.leave.summary')).toBeNull();
  });

  it('LVE-04: the preview needs the form filled and the server; it saves nothing', async () => {
    const r = rig({ 'POST /api/hrm/leave-requests/preview': () => json(200, { allowed: true, plan: { total: 2, balance: 9, after: 7, unit: 'half_day' } }) });
    expect(await r.controller.preview({ leaveTypeId: '', startDate: '' })).toEqual({ kind: 'gaps', gaps: ['leaveTypeId', 'startDate'] });
    expect(r.sent).toHaveLength(0);
    const out = await r.controller.preview(INPUT);
    expect(out).toMatchObject({ kind: 'server', value: { allowed: true, total: 2, after: 7 } });
    r.state.offline = true;
    expect((await r.controller.preview(INPUT)).kind).toBe('offline');
  });

  it('MOB-51: sending goes to the server and answers with the request number; a draft on the server stays a draft', async () => {
    const r = rig({ 'POST /api/hrm/leave-requests': (body) => json(201, { id: 'r9', requestNo: 'LV-9', status: (body as { submit: boolean }).submit ? 'submitted' : 'draft', rowVersion: 1 }) });
    expect(await r.controller.apply(INPUT, true)).toMatchObject({ kind: 'saved', sent: true, saved: { requestNo: 'LV-9', status: 'submitted' } });
    expect(await r.controller.apply(INPUT, false)).toMatchObject({ kind: 'saved', sent: false, saved: { status: 'draft' } });
    expect(await r.controller.apply({ leaveTypeId: 't1', startDate: '' }, true)).toMatchObject({ kind: 'gaps' });
  });

  it('OFF-01: with no connection the form values are kept on the phone and nothing is sent; sending later removes the phone draft', async () => {
    const r = rig({ 'POST /api/hrm/leave-requests': () => json(201, { id: 'r9', requestNo: 'LV-9', status: 'submitted', rowVersion: 1 }) });
    await r.store.open();
    r.state.offline = true;
    const kept = await r.controller.apply(INPUT, true);
    expect(kept).toMatchObject({ kind: 'kept_on_phone', wantedToSend: true, draft: { id: 'local-1', leaveTypeId: 't1', startDate: '2026-12-21' } });
    expect(r.sent).toHaveLength(0);
    const drafts = await r.controller.phoneDrafts();
    expect(drafts.map((d) => d.id)).toEqual(['local-1']);
    expect(drafts[0]?.savedAt).toBe('2026-12-14T04:00:00.000Z');
    r.state.offline = false;
    expect(await r.controller.apply(INPUT, true, { phoneDraftId: 'local-1' })).toMatchObject({ kind: 'saved', sent: true });
    expect(await r.controller.phoneDrafts()).toEqual([]);
    // a draft that was open when the network dropped keeps its own id, not a second copy
    r.state.offline = true;
    await r.controller.apply(INPUT, false, { phoneDraftId: 'local-9' });
    await r.controller.apply({ ...INPUT, reason: 'Changed' }, false, { phoneDraftId: 'local-9' });
    expect((await new LeaveDrafts(r.store).list()).map((d) => [d.id, d.reason])).toEqual([['local-9', 'Changed']]);
  });

  it('MOB-51, MUX-08: the server\'s refusal is kept as its code (the first field error when it names fields), so a screen shows plain words; nothing is saved on the phone', async () => {
    const r = rig({
      'POST /api/hrm/leave-requests': () => problem(409, 'errors.hrm.leave.request.overlap'),
      'PUT /api/hrm/leave-requests/r1/draft': () => problem(400, 'errors.data.invalid_request', { errors: { startDate: ['errors.hrm.leave.request.dates'] } }),
    });
    await r.store.open();
    expect(await r.controller.apply(INPUT, true)).toEqual({ kind: 'refused', code: 'errors.hrm.leave.request.overlap' });
    expect(await r.controller.apply(INPUT, false, { serverDraft: ROW })).toEqual({ kind: 'refused', code: 'errors.hrm.leave.request.dates' });
    expect(await r.controller.phoneDrafts()).toEqual([]);
    expect(refusalCode(new Error('x'))).toBe('errors.client.unknown');
  });

  it('MOB-51: a draft on the server is changed with the version read and then sent', async () => {
    const r = rig({
      'PUT /api/hrm/leave-requests/r1/draft': (body) => json(200, { id: 'r1', requestNo: 'LV-1', status: 'draft', rowVersion: (body as { rowVersion: number }).rowVersion + 1 }),
      'POST /api/hrm/leave-requests/r1/submit': (body) => json(200, { id: 'r1', requestNo: 'LV-1', status: 'submitted', rowVersion: (body as { rowVersion: number }).rowVersion + 1 }),
    });
    const out = await r.controller.apply(INPUT, true, { serverDraft: ROW });
    expect(out).toMatchObject({ kind: 'saved', sent: true, saved: { status: 'submitted', rowVersion: 5 } }); // 3 → 4 on the change, 4 → 5 on the submit
  });

  it('MOB-51: a second tap while one request is on its way does nothing (one request is made)', async () => {
    let release: () => void = () => undefined;
    const r = rig({ 'POST /api/hrm/leave-requests': () => json(201, { id: 'r9', requestNo: 'LV-9', status: 'submitted', rowVersion: 1 }) });
    r.state.gate = new Promise<void>((resolve) => { release = resolve; });
    const first = r.controller.apply(INPUT, true);
    expect(await r.controller.apply(INPUT, true)).toEqual({ kind: 'busy' });
    expect(await r.controller.act(ROW, 'submit')).toEqual({ kind: 'busy' });
    release();
    expect((await first).kind).toBe('saved');
    expect(r.sent.filter((x) => x.path === '/api/hrm/leave-requests')).toHaveLength(1);
  });

  it('MOB-52: a person\'s own cancel, submit and withdraw use the server\'s endpoints; a request with its approvers is withdrawn through the approvals', async () => {
    const r = rig({
      'POST /api/hrm/leave-requests/r1/submit': () => json(200, { id: 'r1', status: 'submitted', rowVersion: 4 }),
      'POST /api/hrm/leave-requests/r1/cancel': () => json(200, { id: 'r1', status: 'cancelled', rowVersion: 4 }),
      'POST /api/wf/instances/i1/withdraw': () => json(200, {}),
    });
    expect(await r.controller.act(ROW, 'submit')).toEqual({ kind: 'done', action: 'submit' });
    expect(await r.controller.act(ROW, 'cancel', ' changed my mind ')).toEqual({ kind: 'done', action: 'cancel' });
    const begun = rig({ 'POST /api/hrm/leave-requests/r1/cancel': () => json(202, { id: 'r1', status: 'cancel_requested', rowVersion: 4 }) });
    expect(await begun.controller.act(ROW, 'cancel', 'I worked')).toEqual({ kind: 'done', action: 'asked' }); // CR-230, R-3240: it waits for an approval
    expect(await r.controller.act({ ...ROW, status: 'submitted' }, 'withdraw', '')).toEqual({ kind: 'done', action: 'withdraw' });
    expect(await r.controller.act({ ...ROW, workflowInstanceId: null }, 'withdraw')).toEqual({ kind: 'refused', code: 'errors.hrm.leave.request.withdraw' });
    expect(r.sent.map((s) => s.path)).toEqual(['/api/hrm/leave-requests/r1/submit', '/api/hrm/leave-requests/r1/cancel', '/api/wf/instances/i1/withdraw']);
    r.state.offline = true;
    expect(await r.controller.act(ROW, 'cancel')).toEqual({ kind: 'offline' });
  });

  it('MOB-52: the approvers\' comments come from the person\'s own request; with no connection or no instance the page still opens without them', async () => {
    const r = rig({ 'GET /api/wf/instances/i1': () => json(200, { tasks: [{ stepName: { en: 'Line manager' }, status: 'approved', comment: 'Enjoy', actedAt: '2026-12-14T08:00:00Z' }] }) });
    expect((await r.controller.notes('i1')).map((n) => n.comment)).toEqual(['Enjoy']);
    expect(await r.controller.notes(null)).toEqual([]);
    r.state.offline = true;
    expect(await r.controller.notes('i1')).toEqual([]);
  });

  it('LVE-17: the approver\'s page reads the task, the request and the cover; the cover is optional; the decision is online only', async () => {
    const r = rig({
      'GET /api/wf/tasks/k1': () => json(200, { task: { id: 'k1', status: 'pending' }, request: { documentId: 'r1', documentType: 'hrm.leave_request' }, context: { requesterName: 'Ayesha', actions: ['approve', 'reject'], reasonRequired: ['reject'] } }),
      'GET /api/hrm/leave-requests/r1/details': () => json(200, { id: 'r1', requestNo: 'LV-1', status: 'submitted', startDate: '2026-12-21', endDate: '2026-12-22', days: 2, unit: 'half_day' }),
      'GET /api/hrm/leave-requests/r1/coverage': () => problem(403, 'errors.access.forbidden'),
      'POST /api/wf/tasks/k1/approve': () => json(200, { status: 'approved' }),
      'POST /api/wf/tasks/k1/reject': () => problem(403, 'errors.workflow.sod_conflict'),
    });
    const loaded = await r.controller.decision('k1');
    expect(loaded.kind).toBe('server');
    if (loaded.kind === 'server') {
      expect(loaded.value.task.actions).toEqual(['approve', 'reject']);
      expect(loaded.value.detail.requestNo).toBe('LV-1');
      expect(loaded.value.coverage).toBeNull(); // the approver may not read the cover: the decision still opens
    }
    expect(await r.controller.decide('k1', 'approve', 'ok')).toEqual({ kind: 'done', status: 'approved' });
    expect(await r.controller.decide('k1', 'reject', 'no')).toEqual({ kind: 'refused', code: 'errors.workflow.sod_conflict' }); // one's own request: the server's refusal
    r.state.offline = true;
    expect(await r.controller.decide('k1', 'approve', '')).toEqual({ kind: 'offline' });
    expect((await r.controller.decision('k1')).kind).toBe('offline');
  });
});
