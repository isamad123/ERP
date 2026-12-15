import {
  ApiClient, TaskCache, acknowledgeRequest, actionsFor, cannotPerformRequest, checkpointRequest, dueCalendar, expectedStatus, fetchClearance, fetchMyTasks, filterRows, progressGaps, progressRequest,
  queuedTaskItems, readClearance, readTaskDetail, readTaskHistory, readTaskPage, reworkRequest, startRequest, submitGaps, submitRequest, taskBadges, taskChip, taskIdOf, taskReasonCode,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore, OutboxItem, TaskRow } from './index.ts';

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
    clock: { now: () => new Date('2026-12-15T06:20:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  return { sent, api: new ApiClient(env) };
}

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k) => data.get(k) ?? null, set: async (k, v) => { data.set(k, v); }, remove: async (k) => { data.delete(k); } } as KeyValueStore & { data: Map<string, string> };
}

const ID = '0192a000-0000-7000-8000-000000000001';
const CP = '0192a000-0000-7000-8000-0000000000c1';
const row = (extra: Record<string, unknown> = {}) => ({ id: ID, taskNo: 'TSK-2026-0001', typeCode: 'site_visit', title: 'Visit the Lahore depot', priority: 'high', status: 'assigned', overdue: false, dueAt: '2026-12-15T12:00:00Z', dueDate: '2026-12-15', rowVersion: 3, ...extra });
const detail = (extra: Record<string, unknown> = {}) => ({
  ...row(), type: { code: 'site_visit', name: { en: 'Site visit', ur: 'سائٹ کا دورہ' } }, instructions: 'Check the cold room.', checkpointsOrdered: true,
  checkpoints: [{ id: CP, sortOrder: 1, title: 'Photograph the door', required: true, evidenceKinds: ['photo'], completedAt: null }, { id: 'c2', sortOrder: 2, title: 'Sign the log', required: false, evidenceKinds: [], completedAt: null }],
  evidenceRules: { photos: 0, documents: 0, signature: false, summaryRequired: true, workMinutesRequired: false }, locationEvents: ['start'], ...extra,
});

function item(command: string, path: string, extra: Partial<OutboxItem> = {}): OutboxItem {
  return { key: 'k' + Math.random(), command, method: 'POST', path, body: {}, capturedAt: '2026-12-15T05:00:00Z', evidence: [], state: 'captured', attempts: 0, failures: 0, nextAttemptAt: null, reason: null, conflict: null,
    receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null, ...extra };
}

describe('task client (S1.70a; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, MOB-90, OFF-01, OFF-05, OFF-07, MUX-05)', () => {
  it('TFA-25: the list is read with status, overdue flag, due day and version; a row without an id is dropped', () => {
    const page = readTaskPage({ total: 2, limit: 50, offset: 0, items: [row(), { title: 'no id' }] });
    expect(page.items).toHaveLength(1);
    expect(page.items[0]).toMatchObject({ id: ID, taskNo: 'TSK-2026-0001', status: 'assigned', priority: 'high', dueDate: '2026-12-15', rowVersion: 3, overdue: false });
  });

  it('TFA-25: the badges come from the server flags and the company day, never from the phone clock; submitted work is never "overdue"', () => {
    const r = (x: Partial<TaskRow>) => ({ ...(readTaskPage({ items: [row()] }).items[0] as TaskRow), ...x });
    expect(taskBadges(r({}), '2026-12-15')).toEqual(['new', 'due_today']);
    expect(taskBadges(r({ status: 'in_progress', overdue: true }), '2026-12-15')).toEqual(['overdue']);
    expect(taskBadges(r({ status: 'submitted', overdue: true }), '2026-12-15')).toEqual([]);
    expect(taskBadges(r({ status: 'completed', dueDate: '2026-12-15' }), '2026-12-15')).toEqual([]);
    expect(taskBadges(r({ status: 'acknowledged', dueDate: '2026-12-16' }), '2026-12-15')).toEqual([]);
  });

  it('TFA-25: the title search, status filter and calendar work on the phone copy', () => {
    const rows = readTaskPage({ items: [row(), row({ id: 'b', title: 'Deliver the parcel', taskNo: 'TSK-2026-0002', status: 'in_progress', dueDate: '2026-12-20', overdue: true })] }).items;
    expect(filterRows(rows, { search: ' parcel ' }).map((r) => r.id)).toEqual(['b']);
    expect(filterRows(rows, { search: 'tsk-2026-0001' }).map((r) => r.id)).toEqual([ID]);
    expect(filterRows(rows, { status: 'in_progress' }).map((r) => r.id)).toEqual(['b']);
    expect(filterRows(rows, { overdue: true }).map((r) => r.id)).toEqual(['b']);
    expect([...dueCalendar(rows, '2026-12').keys()]).toEqual(['2026-12-15', '2026-12-20']);
    expect(dueCalendar(rows, '2027-01').size).toBe(0);
  });

  it('TFA-26: the detail is read with the checkpoints in order, the evidence rules and the events that ask a position', () => {
    const d = readTaskDetail(detail());
    expect(d.type.name.ur).toBe('سائٹ کا دورہ');
    expect(d.checkpoints.map((c) => c.id)).toEqual([CP, 'c2']);
    expect(d.checkpoints[0]).toMatchObject({ required: true, evidenceKinds: ['photo'], completedAt: null });
    expect(d.evidenceRules.summaryRequired).toBe(true);
    expect(d.locationEvents).toEqual(['start']);
    expect(d.checkpointsOrdered).toBe(true);
  });

  it('TFA-33: the history is read as the server gives it and keeps the phone mark', () => {
    const h = readTaskHistory({ items: [{ id: 'h1', kind: 'status', capturedAt: '2026-12-15T05:00:00Z', fromStatus: 'assigned', toStatus: 'acknowledged', fromPhone: true }, { kind: 'bad' }] });
    expect(h).toEqual([expect.objectContaining({ id: 'h1', toStatus: 'acknowledged', fromPhone: true })]);
  });

  it('MUX-05: every status has a word and a tone; overdue wins for open work only', () => {
    expect(taskChip('in_progress', true)).toEqual({ code: 'overdue', tone: 'bad' });
    expect(taskChip('submitted', true)).toEqual({ code: 'submitted', tone: 'wait' });
    expect(taskChip('returned', false)).toEqual({ code: 'returned', tone: 'bad' });
    expect(taskChip('completed', false)).toEqual({ code: 'completed', tone: 'ok' });
    expect(taskChip('nonsense', false)).toEqual({ code: 'other', tone: 'info' });
  });

  it('TFA-26: the command requests carry the task path, the registered command code and only what the person entered; none carries a position', () => {
    expect(acknowledgeRequest(ID)).toMatchObject({ command: 'hrm.task.acknowledge', path: `/api/hrm/tasks/${ID}/acknowledge`, body: {} });
    expect(startRequest(ID)).toMatchObject({ command: 'hrm.task.start', path: `/api/hrm/tasks/${ID}/start`, body: {} });
    expect(progressRequest(ID, { comment: '  half done ', workMinutes: 45 }).body).toEqual({ comment: 'half done', workMinutes: 45 });
    expect(progressRequest(ID, { workMinutes: 0 }).body).toEqual({ workMinutes: 0 });
    expect(checkpointRequest(ID, CP, ' ok ')).toMatchObject({ command: 'hrm.task.checkpoint', path: `/api/hrm/tasks/${ID}/checkpoints/${CP}/complete`, body: { note: 'ok' } });
    expect(checkpointRequest(ID, CP).body).toEqual({});
    expect(submitRequest(ID, { summary: ' done ', workMinutes: 90 })).toMatchObject({ command: 'hrm.task.submit', body: { summary: 'done', workMinutes: 90 } });
    expect(cannotPerformRequest(ID, 'access_denied', ' gate locked ')).toMatchObject({ command: 'hrm.task.cannot_perform', path: `/api/hrm/tasks/${ID}/cannot-perform`, body: { blocker: 'access_denied', comment: 'gate locked' } });
    expect(reworkRequest(ID, 'fixed').body).toEqual({ comment: 'fixed' });
    for (const r of [acknowledgeRequest(ID), startRequest(ID), progressRequest(ID, { comment: 'x' }), submitRequest(ID, { summary: 'x' }), reworkRequest(ID, 'x')]) {
      expect(JSON.stringify(r.body)).not.toMatch(/latitude|longitude|location/i);
    }
  });

  it('TFA-27, -28: a progress update needs a comment or minutes; minutes must be whole and in range', () => {
    expect(progressGaps({})).toEqual(['nothing']);
    expect(progressGaps({ comment: '   ' })).toEqual(['nothing']);
    expect(progressGaps({ workMinutes: 0 })).toEqual([]);
    expect(progressGaps({ workMinutes: -1 })).toEqual(['minutes']);
    expect(progressGaps({ workMinutes: 1.5, comment: 'x' })).toEqual(['minutes']);
    expect(progressGaps({ comment: 'x' })).toEqual([]);
  });

  it('TFA-19, -30: submit is blocked on the phone for a required checkpoint not done (queued completions count), a missing summary and evidence this version cannot collect; the server checks again', () => {
    const d = readTaskDetail(detail());
    expect(submitGaps(d, {})).toEqual(['checkpoints', 'summary']);
    expect(submitGaps(d, { summary: 'x' }, [CP])).toEqual([]);
    const rules = readTaskDetail(detail({ evidenceRules: { photos: 2, documents: 1, signature: true, summaryRequired: false, workMinutesRequired: true }, checkpoints: [] }));
    expect(submitGaps(rules, {})).toEqual(['work_minutes', 'photos', 'documents', 'signature']);
    expect(submitGaps(rules, { workMinutes: 10 })).toEqual(['photos', 'documents', 'signature']);
  });

  it('TFA-32, -36: the buttons follow the status the task will have; the server still decides', () => {
    expect(actionsFor('assigned')).toEqual(['acknowledge', 'cannot_perform']);
    expect(actionsFor('acknowledged')).toEqual(['start', 'cannot_perform']);
    expect(actionsFor('in_progress')).toEqual(['progress', 'checkpoint', 'submit', 'cannot_perform']);
    expect(actionsFor('returned')).toEqual(['rework']);
    for (const s of ['on_hold', 'submitted', 'completed', 'rejected', 'closed', 'draft']) expect(actionsFor(s)).toEqual([]);
  });

  it('OFF-05, OFF-07: a queued task command shows as waiting, sending, accepted, refused or changed with the server status and kept text', () => {
    const ack = item('hrm.task.acknowledge', `/api/hrm/tasks/${ID}/acknowledge`, { capturedAt: '2026-12-15T05:00:00Z' });
    const cp = item('hrm.task.checkpoint', `/api/hrm/tasks/${ID}/checkpoints/${CP}/complete`, { state: 'uploading', body: { note: 'ok' }, capturedAt: '2026-12-15T05:01:00Z' });
    const gone = item('hrm.task.progress', `/api/hrm/tasks/${ID}/progress`, { capturedAt: '2026-12-15T05:02:00Z', state: 'rejected', reason: 'errors.hrm.task.changed', conflict: { rule: null, choices: ['keep_server'] }, body: { comment: 'half done' },
      detail: { status: 'closed', closureReason: 'cancelled', keptAsComment: true } });
    const punch = item('hrm.attendance.mobile_punch', '/api/hrm/attendance/mobile-punches');
    const views = queuedTaskItems([ack, cp, gone, punch], ID);
    expect(views.map((v) => [v.command, v.state])).toEqual([['hrm.task.acknowledge', 'waiting'], ['hrm.task.checkpoint', 'sending'], ['hrm.task.progress', 'changed']]);
    expect(views[1]?.checkpointId).toBe(CP);
    expect(views[2]).toMatchObject({ tone: 'bad', text: 'half done', changed: { status: 'closed', closureReason: 'cancelled', keptAsComment: true } });
    expect(queuedTaskItems([punch])).toEqual([]);
    expect(queuedTaskItems([ack], 'another-task')).toEqual([]);
    expect(taskIdOf(ack)).toBe(ID);
    expect(queuedTaskItems([item('hrm.task.submit', `/api/hrm/tasks/${ID}/submit`, { failures: 3 })])[0]?.failing).toBe(true);
    expect(queuedTaskItems([item('hrm.task.submit', `/api/hrm/tasks/${ID}/submit`, { state: 'rejected', reason: 'errors.hrm.task.submission_incomplete' })])[0]).toMatchObject({ state: 'refused', changed: null });
  });

  it('OFF-01: the expected status follows waiting acknowledge, start and submit in order and ignores refused ones', () => {
    const q = (command: string, state: 'captured' | 'rejected' = 'captured') => queuedTaskItems([item(command, `/api/hrm/tasks/${ID}/x`, { state })])[0]!;
    expect(expectedStatus('assigned', [q('hrm.task.acknowledge'), q('hrm.task.start'), q('hrm.task.submit')])).toBe('submitted');
    expect(expectedStatus('assigned', [q('hrm.task.acknowledge', 'rejected'), q('hrm.task.start')])).toBe('assigned');
    expect(expectedStatus('returned', [q('hrm.task.rework')])).toBe('in_progress');
    expect(expectedStatus('completed', [q('hrm.task.start')])).toBe('completed');
  });

  it('MUX-08: codes map to plain-language keys and unknown ones to the generic text, never the raw code', () => {
    expect(taskReasonCode('errors.hrm.task.changed')).toBe('changed');
    expect(taskReasonCode('errors.hrm.task.transition_not_allowed')).toBe('transition_not_allowed');
    expect(taskReasonCode('errors.hrm.task.location.required')).toBe('location_required');
    expect(taskReasonCode('errors.data.invalid_request')).toBe('invalid');
    expect(taskReasonCode('errors.data.not_found')).toBe('not_found');
    expect(taskReasonCode('errors.something.new')).toBe('generic');
    expect(taskReasonCode(null)).toBe('generic');
  });

  it('OFF-01: the cache keeps the last list, keeps an opened task only while it is on the list, drops what left the list and clears completely', async () => {
    const kv = memory();
    const cache = new TaskCache(kv, 2);
    expect(await cache.list()).toBeNull();
    const rows = readTaskPage({ items: [row(), row({ id: 'b' }), row({ id: 'c' })] }).items;
    await cache.putList(rows, new Date('2026-12-15T05:00:00Z'));
    expect((await cache.list())?.items.map((r) => r.id)).toEqual([ID, 'b']);
    await cache.putTask(readTaskDetail(detail()), new Date('2026-12-15T05:01:00Z'));
    await cache.putTask(readTaskDetail(detail({ id: 'zz' })), new Date());
    expect((await cache.task(ID))?.task.instructions).toBe('Check the cold room.');
    expect(await cache.task('zz')).toBeNull();
    await cache.putList(rows.slice(1, 2), new Date());
    expect(await cache.task(ID)).toBeNull();
    await cache.putBlockers([{ code: 'access_denied', label: { en: 'No access' } }]);
    expect(await cache.blockers()).toEqual([{ code: 'access_denied', label: { en: 'No access' } }]);
    await cache.clear();
    expect([...kv.data.keys()]).toEqual([]);
  });

  it('TFA-25: my tasks are asked of the server with the filters', async () => {
    const { api, sent } = rig([json(200, { total: 1, items: [row()] })]);
    const page = await fetchMyTasks(api, { status: 'assigned', overdue: true, search: 'depot visit' });
    expect(page.total).toBe(1);
    expect(sent[0]?.path).toBe('/api/hrm/my/tasks?status=assigned&overdue=true&search=depot%20visit&limit=200');
  });

  it('ONB-15: the clearance list keeps offboarding tasks only, and the web path of a done task carries the note and version', async () => {
    const out = readClearance({ items: [
      { id: 't1', kind: 'offboarding', title: { en: 'Return the laptop' }, status: 'pending', dueDate: '2026-12-20', overdue: false, isClearance: true, unclaimed: false, mine: true, rowVersion: 2 },
      { id: 't2', kind: 'onboarding', title: { en: 'Sign the contract' }, status: 'pending', mine: true },
    ] });
    expect(out.items.map((t) => t.id)).toEqual(['t1']);
    const { api, sent } = rig([json(200, { items: [] })]);
    expect((await fetchClearance(api)).items).toEqual([]);
    expect(sent[0]?.path).toBe('/api/hrm/checklist-tasks?mine=true&pageSize=100');
  });
});
