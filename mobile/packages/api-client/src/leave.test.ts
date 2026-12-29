import {
  ApiClient, LeaveDrafts, cancelLeave, createLeave, decideTask, fetchLeaveHistory, fetchLeaveSummary, leaveBody, leaveChip, leaveDayReason, leaveGaps, leaveReasonCode, previewLeave,
  readCoverage, readDecisionNotes, readLeaveDetail, readLeaveHistory, readLeavePreview, readLeaveSummary, readTask, submitLeave, withdrawLeave,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });

function rig(answers: HttpResponse[]) {
  const sent: HttpRequest[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const next = answers.shift();
      if (!next) throw new Error('network');
      return next;
    },
    clock: { now: () => new Date('2026-12-14T06:20:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  return { sent, api: new ApiClient(env) };
}

const bodyOf = (r: HttpRequest): unknown => JSON.parse(typeof r.body === 'string' ? r.body : new TextDecoder().decode(r.body as Uint8Array));

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k) => data.get(k) ?? null, set: async (k, v) => { data.set(k, v); }, remove: async (k) => { data.delete(k); } } as KeyValueStore & { data: Map<string, string> };
}

const summary = {
  employmentId: 'e1', today: '2026-12-14',
  balances: [
    { leaveTypeId: 't1', code: 'ANNUAL', name: { en: 'Annual', ur: 'سالانہ' }, unit: 'half_day', counting: 'working_days', requiresDocument: false, leaveYear: 2026, yearStart: '2026-01-01', yearEnd: '2026-12-31',
      balance: 7.5, pending: 1, expiring: [{ quantity: 2, expiresOn: '2026-12-31' }], policy: { code: 'LEAVE', version: 2, model: 'manual' }, noPolicy: null },
    { leaveTypeId: 't2', code: 'SICK', name: { en: 'Sick' }, unit: 'day', counting: 'calendar_days', requiresDocument: true, leaveYear: 2026, balance: 3, pending: null, expiring: [], policy: null, noPolicy: { reason: 'type_not_in_policy' } },
  ],
  holidays: { holidays: [{ holiday: { date: '2026-12-25', name: { en: 'Quaid-e-Azam Day', ur: 'یوم قائد' }, kind: 'public' }, chosen: false, open: false }] },
};

describe('leave client (S1.68b; FR-HRM-MOB-50 to -53, LVE-01 to -06, LVE-17, OFF-01, MUX-05)', () => {
  it('MOB-50: the summary is read into balances with unit, pending, expiring lots, the policy in force, why none applies, and the holidays', () => {
    const view = readLeaveSummary(summary);
    expect(view.employmentId).toBe('e1');
    expect(view.balances[0]).toMatchObject({ code: 'ANNUAL', unit: 'half_day', balance: 7.5, pending: 1, expiring: [{ quantity: 2, expiresOn: '2026-12-31' }], policy: { code: 'LEAVE', version: 2, model: 'manual' }, noPolicy: null });
    expect(view.balances[1]).toMatchObject({ code: 'SICK', pending: null, policy: null, noPolicy: 'type_not_in_policy', requiresDocument: true });
    expect(view.holidays).toEqual([{ date: '2026-12-25', name: { en: 'Quaid-e-Azam Day', ur: 'یوم قائد' }, kind: 'public' }]);
    expect(readLeaveSummary({ ...summary, holidays: null }).holidays).toBeNull(); // the person may not read them: not an empty list
    expect(readLeaveSummary(null)).toMatchObject({ balances: [], holidays: null });
  });

  it('MOB-50: the summary and the history are one request each, the filter goes in the query and empty values are left out', async () => {
    const { api, sent } = rig([json(200, summary), json(200, { total: 1, limit: 20, offset: 0, items: [] })]);
    expect((await fetchLeaveSummary(api)).balances).toHaveLength(2);
    await fetchLeaveHistory(api, { status: 'approved', leaveTypeId: null, from: '2026-12-01', to: '', limit: 10, offset: 0 });
    expect(sent.map((r) => r.path)).toEqual(['/api/hrm/me/leave/summary', '/api/hrm/me/leave/requests?status=approved&from=2026-12-01&limit=10&offset=0']);
  });

  it('MOB-52, MUX-05: a request has a status chip with text and tone; the actions are only those the server named', () => {
    expect(leaveChip('submitted')).toEqual({ code: 'pending', tone: 'wait' });
    expect(leaveChip('approved').tone).toBe('ok');
    expect(leaveChip('rejected').tone).toBe('bad');
    expect(leaveChip('cancel_requested').code).toBe('cancel_pending');
    expect(leaveChip('weird')).toEqual({ code: 'other', tone: 'info' });
    const history = readLeaveHistory({
      total: 2, limit: 20, offset: 0,
      items: [{ id: 'r1', requestNo: 'LV-1', leaveTypeId: 't1', leaveTypeName: { en: 'Annual' }, unit: 'half_day', status: 'draft', startDate: '2026-12-20', endDate: '2026-12-21', days: 2, actions: ['submit', 'edit', 'cancel', 'fly'], rowVersion: 3, files: 1 }],
    });
    expect(history.items[0]).toMatchObject({ id: 'r1', status: 'draft', days: 2, files: 1, rowVersion: 3, actions: ['submit', 'edit', 'cancel'] });
  });

  it('MOB-51: the form lists what is missing; the body sends the end as the start when empty, trims the reason and never invents a part', () => {
    expect(leaveGaps({})).toEqual(['leaveTypeId', 'startDate']);
    expect(leaveGaps({ leaveTypeId: 't', startDate: '2026-12-20', endDate: '2026-12-19' })).toEqual(['dateOrder']);
    expect(leaveGaps({ leaveTypeId: 't', startDate: '2026-12-20' })).toEqual([]);
    expect(leaveBody({ leaveTypeId: 't', startDate: '2026-12-20', reason: '  family event ' })).toEqual({ leaveTypeId: 't', startDate: '2026-12-20', endDate: '2026-12-20', reason: 'family event' });
    expect(leaveBody({ leaveTypeId: 't', startDate: '2026-12-20', endDate: '2026-12-22', startPart: 'second_half', endPart: 'first_half', hours: 3 }, false)).toEqual({
      leaveTypeId: 't', startDate: '2026-12-20', endDate: '2026-12-22', startPart: 'second_half', endPart: 'first_half', hours: 3, submit: false,
    });
  });

  it('LVE-04: the preview reads the days the server counted with their reasons and the balance before and after, or the refusing rule', () => {
    const ok = readLeavePreview({
      allowed: true, documentRequired: false,
      plan: { days: [{ date: '2026-12-20', dayType: 'working', quantity: 0.5, kind: 'leave', part: 'second_half' }, { date: '2026-12-21', dayType: 'weekly_off', quantity: 1, kind: 'sandwich', part: 'full', reason: 'hrm.leave.day.sandwich_weekly_off' }], total: 1.5, unit: 'half_day', balance: 10, pending: 0, after: 8.5, lowest: 8.5 },
    });
    expect(ok).toMatchObject({ allowed: true, total: 1.5, balance: 10, returned: null, after: 8.5 });
    expect(ok.days[1]).toMatchObject({ kind: 'sandwich', reason: 'hrm.leave.day.sandwich_weekly_off' });
    const refused = readLeavePreview({ allowed: false, error: 'errors.hrm.leave.request.overlap', errors: { startDate: ['errors.hrm.leave.request.dates'] }, plan: {} });
    expect(refused).toMatchObject({ allowed: false, error: 'errors.hrm.leave.request.overlap', errors: { startDate: ['errors.hrm.leave.request.dates'] }, days: [] });
  });

  it('MOB-51: preview, save as a draft, send, submit a draft and cancel go to the server\'s own endpoints with the version read', async () => {
    const { api, sent } = rig([
      json(200, { allowed: true, plan: {} }),
      json(201, { id: 'r1', requestNo: 'LV-1', status: 'draft', rowVersion: 1 }),
      json(200, { id: 'r1', requestNo: 'LV-1', status: 'submitted', rowVersion: 2 }),
      json(200, { id: 'r1', requestNo: 'LV-1', status: 'cancelled', rowVersion: 3 }),
      json(200, {}),
    ]);
    const input = { leaveTypeId: 't', startDate: '2026-12-20' };
    await previewLeave(api, input);
    const draft = await createLeave(api, input, false);
    expect(draft).toMatchObject({ id: 'r1', status: 'draft', rowVersion: 1 });
    expect((await submitLeave(api, 'r1', 1)).status).toBe('submitted');
    await cancelLeave(api, 'r1', ' changed plans ', 2);
    await withdrawLeave(api, 'i1', '');
    expect(sent.map((r) => `${r.method} ${r.path}`)).toEqual([
      'POST /api/hrm/leave-requests/preview', 'POST /api/hrm/leave-requests', 'POST /api/hrm/leave-requests/r1/submit', 'POST /api/hrm/leave-requests/r1/cancel', 'POST /api/wf/instances/i1/withdraw',
    ]);
    expect(bodyOf(sent[1]!)).toMatchObject({ submit: false });
    expect(bodyOf(sent[2]!)).toEqual({ rowVersion: 1 });
    expect(bodyOf(sent[3]!)).toEqual({ reason: 'changed plans', rowVersion: 2 });
  });

  it('OFF-01: drafts are kept on the phone as form values only, newest first, replaced by id, removed one by one and cleared at once', async () => {
    const kv = memory();
    const drafts = new LeaveDrafts(kv);
    expect(await drafts.list()).toEqual([]);
    await drafts.save({ id: 'd1', leaveTypeId: 't', startDate: '2026-12-20', savedAt: '2026-12-14T06:00:00Z', reason: 'a' });
    await drafts.save({ id: 'd2', leaveTypeId: 't', startDate: '2026-12-22', savedAt: '2026-12-14T07:00:00Z' });
    await drafts.save({ id: 'd1', leaveTypeId: 't', startDate: '2026-12-20', savedAt: '2026-12-14T08:00:00Z', reason: 'b' });
    expect((await drafts.list()).map((d) => [d.id, d.reason])).toEqual([['d1', 'b'], ['d2', null]]);
    expect(JSON.stringify([...kv.data.values()])).not.toMatch(/balance|policy/u); // no server answer is kept in a draft
    await drafts.remove('d1');
    expect((await drafts.list()).map((d) => d.id)).toEqual(['d2']);
    await drafts.clear();
    expect(kv.data.size).toBe(0);
    kv.data.set(LeaveDrafts.key, 'not json');
    expect(await drafts.list()).toEqual([]); // a damaged copy is no draft, never a crash
  });

  it('LVE-17: a request\'s detail and the approver\'s team coverage are read; the task names the decisions the server offers', () => {
    const detail = readLeaveDetail({ id: 'r1', requestNo: 'LV-1', employeeName: 'Ayesha Khan', leaveTypeCode: 'ANNUAL', status: 'submitted', startDate: '2026-12-20', endDate: '2026-12-22', days: 3, fileIds: ['f'], impact: { balance: 10, pending: 1, after: 6 }, dayList: [{ date: '2026-12-20', quantity: 1, kind: 'leave', status: 'submitted' }], rowVersion: 4 });
    expect(detail).toMatchObject({ employeeName: 'Ayesha Khan', files: 1, impact: { balance: 10, pending: 1, after: 6 }, rowVersion: 4 });
    expect(readLeaveDetail({ id: 'r2', status: 'approved' }).impact).toBeNull();
    const cover = readCoverage({ teamKnown: true, limitPercent: 30, teamSize: 5, warn: true, days: [{ date: '2026-12-20', teamSize: 5, away: 2, percent: 40, warn: true, people: [{ employeeNo: 'E2', firstName: 'Bilal', lastName: 'Ahmed' }] }] });
    expect(cover).toMatchObject({ warn: true, limitPercent: 30 });
    expect(cover.days[0]?.people).toEqual([{ employeeNo: 'E2', name: 'Bilal Ahmed' }]);
    const task = readTask({ task: { id: 'k1', status: 'pending' }, request: { documentId: 'r1', documentType: 'hrm.leave_request' }, context: { requesterName: 'Ayesha Khan', actions: ['approve', 'reject', 'fly'], reasonRequired: ['reject'] } });
    expect(task).toMatchObject({ taskId: 'k1', documentId: 'r1', actions: ['approve', 'reject'], reasonRequired: ['reject'] });
  });

  it('MOB-52: the approvers\' decisions and comments on the person\'s own request are read in the order they were made; a task not yet acted on is no decision', () => {
    const notes = readDecisionNotes({ tasks: [
      { stepName: { en: 'HR' }, status: 'approved', comment: 'Fine', actedAt: '2026-12-14T10:00:00Z' },
      { stepName: { en: 'Line manager' }, status: 'approved', comment: null, actedAt: '2026-12-14T08:00:00Z' },
      { stepName: { en: 'Director' }, status: 'pending', comment: null, actedAt: null },
    ] });
    expect(notes.map((n) => [n.step.en, n.comment])).toEqual([['Line manager', null], ['HR', 'Fine']]);
    expect(readDecisionNotes(null)).toEqual([]);
  });

  it('FR-XM-32: a decision goes to the task\'s own endpoint with the comment; the server refuses one\'s own request and the app shows its refusal', async () => {
    const { api, sent } = rig([json(200, { status: 'approved' }), json(403, { type: 't', title: 'errors.workflow.sod_conflict', status: 403 })]);
    expect(await decideTask(api, 'k1', 'approve', ' agreed ')).toEqual({ status: 'approved' });
    await expect(decideTask(api, 'k2', 'reject', 'no')).rejects.toMatchObject({ code: 'errors.workflow.sod_conflict' });
    expect(sent.map((r) => r.path)).toEqual(['/api/wf/tasks/k1/approve', '/api/wf/tasks/k2/reject']);
    expect(bodyOf(sent[0]!)).toEqual({ comment: 'agreed' });
  });

  it('MUX-08: server codes become the app\'s own words by their last part; unknown codes are generic, never raw', () => {
    expect(leaveReasonCode('errors.hrm.leave.request.overlap')).toBe('overlap');
    expect(leaveReasonCode('errors.hrm.leave.request.document_required')).toBe('document_required');
    expect(leaveReasonCode('errors.hrm.leave.my.status_invalid')).toBe('status_invalid');
    expect(leaveReasonCode('errors.hrm.leave.below_allowed')).toBe('below_allowed');
    expect(leaveReasonCode('errors.workflow.sod_conflict')).toBe('own_request');
    expect(leaveReasonCode('errors.client.offline')).toBe('offline');
    expect(leaveReasonCode('errors.something.new')).toBe('generic');
    expect(leaveReasonCode(null)).toBe('generic');
    expect(leaveDayReason('hrm.leave.day.sandwich_holiday')).toBe('sandwich_holiday');
    expect(leaveDayReason('other.thing')).toBe('other');
  });
});
