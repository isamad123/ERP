import { ApiClient, Outbox, OfflineStore, outboxStoreOf, readTaskDetail } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { TasksController } from './controller';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const ID = '0192a000-0000-7000-8000-000000000001';
const CP = '0192a000-0000-7000-8000-0000000000c1';
const receipt = (key: string, command: string, outcome = 'accepted', extra: Record<string, unknown> = {}) => ({ key, command, outcome, receivedAt: '2026-12-15T04:00:01Z', deviceTime: '2026-12-15T04:00:00Z', ...extra });
const row = { id: ID, taskNo: 'TSK-2026-0001', title: 'Visit the depot', priority: 'normal', status: 'assigned', overdue: false, dueDate: '2026-12-15', rowVersion: 1 };
const detail = {
  ...row, type: { code: 'visit', name: { en: 'Visit' } }, checkpoints: [{ id: CP, sortOrder: 1, title: 'Door', required: true, evidenceKinds: [] }],
  evidenceRules: { photos: 0, documents: 0, signature: false, summaryRequired: false, workMinutesRequired: false }, locationEvents: [],
};

/** A server that answers task reads and commands; `changed` makes every command meet a cancelled task (409 with the receipt); `offline` fails every request. */
function rig(options: { changed?: boolean } = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false, changed: options.changed === true, clearance: [] as unknown[] };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const command = String(request.headers['idempotency-key'] ?? '');
      const path = request.path.split('?')[0] as string;
      if (path === '/api/hrm/my/tasks') return json(200, { total: 1, limit: 200, offset: 0, items: [row] });
      if (path === `/api/hrm/tasks/${ID}`) return json(200, detail);
      if (path === `/api/hrm/tasks/${ID}/history`) return json(200, { items: [{ id: 'h1', kind: 'status', capturedAt: '2026-12-15T03:00:00Z', toStatus: 'assigned' }] });
      if (path === '/api/hrm/task-blockers') return json(200, { items: [{ code: 'access_denied', label: { en: 'No access' } }] });
      if (path === '/api/hrm/checklist-tasks') return json(200, { items: state.clearance });
      if (request.method === 'POST' && path.startsWith(`/api/hrm/tasks/${ID}/`)) {
        const name = path.split('/').slice(5).join('/');
        const code = name.startsWith('checkpoints') ? 'hrm.task.checkpoint' : `hrm.task.${name.replace('-', '_')}`;
        if (state.changed) {
          return json(409, { title: 'errors.hrm.task.changed', status: 'closed', closureReason: 'cancelled', keptAsComment: true, receipt: receipt(command, code, 'conflict', { errorCode: 'errors.hrm.task.changed' }) });
        }
        return json(200, receipt(command, code));
      }
      return json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-15T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const outbox = new Outbox(api, outboxStoreOf(store), env.clock, () => `key-${String(++n).padStart(8, '0')}`);
  let changes = 0;
  const controller = new TasksController({ api: () => api, outbox: () => outbox, store: () => store, clock: env.clock, timeZone: () => 'Asia/Karachi', changed: async () => { changes += 1; } });
  const commands = () => sent.filter((r) => r.method === 'POST');
  return { controller, store, outbox, sent, state, commands, changes: () => changes };
}

describe('tasks controller (S1.70a; FR-HRM-TFA-25 to -28, -30, -33, -36, MOB-90, OFF-01, OFF-03, OFF-05, OFF-07, ONB-15)', () => {
  it('TFA-25, OFF-01: the list is the server\'s and kept for the next time; without a connection the phone\'s copy is shown with the time it was taken', async () => {
    const r = rig();
    await r.store.open();
    expect((await r.controller.list()).kind).toBe('server');
    r.state.offline = true;
    const offline = await r.controller.list();
    expect(offline).toMatchObject({ kind: 'cache', at: '2026-12-15T04:00:00.000Z' });
    expect(offline.kind === 'cache' && offline.value.map((t) => t.taskNo)).toEqual(['TSK-2026-0001']);
    expect(r.controller.today()).toBe('2026-12-15');
  });

  it('OFF-01: with no copy and no connection the screen is told so; an opened task is kept only while on the list', async () => {
    const r = rig();
    await r.store.open();
    r.state.offline = true;
    expect((await r.controller.list()).kind).toBe('offline');
    expect((await r.controller.open(ID)).kind).toBe('offline');
    r.state.offline = false;
    await r.controller.list();
    expect((await r.controller.open(ID)).kind).toBe('server');
    r.state.offline = true;
    const cached = await r.controller.open(ID);
    expect(cached.kind).toBe('cache');
    expect((await r.controller.history(ID)).kind).toBe('offline');
  });

  it('TFA-33: the history is the server\'s and never kept; a task the person may not read is the server\'s plain refusal', async () => {
    const r = rig();
    await r.store.open();
    const h = await r.controller.history(ID);
    expect(h.kind === 'server' && h.value[0]?.toStatus).toBe('assigned');
    expect(await r.store.get('hrm.tasks.history')).toBeNull();
    const other = await r.controller.open('0192a000-0000-7000-8000-0000000000ff');
    expect(other).toEqual({ kind: 'error', code: 'errors.http.404' });
  });

  it('OFF-03, OFF-05: offline, acknowledge and start are captured in order with their own keys and nothing is sent; online they are sent once each, oldest first, and a second flush sends nothing', async () => {
    const r = rig();
    await r.store.open();
    r.state.offline = true;
    const a = await r.controller.acknowledge(ID);
    const s = await r.controller.start(ID);
    expect(a).toMatchObject({ kind: 'sent', view: { state: 'waiting', command: 'hrm.task.acknowledge' } });
    expect(s).toMatchObject({ kind: 'sent', view: { state: 'waiting', command: 'hrm.task.start' } });
    expect(r.commands()).toHaveLength(0);
    r.state.offline = false;
    await r.controller.sendNow();
    expect(r.commands().map((c) => c.path)).toEqual([`/api/hrm/tasks/${ID}/acknowledge`, `/api/hrm/tasks/${ID}/start`]);
    expect(new Set(r.commands().map((c) => c.headers['idempotency-key'])).size).toBe(2);
    expect((await r.controller.queued(ID)).map((q) => q.state)).toEqual(['accepted', 'accepted']);
    await r.controller.sendNow();
    expect(r.commands()).toHaveLength(2);
    expect(r.changes()).toBeGreaterThan(0);
  });

  it('OFF-03: two actions made at the same instant (a frozen clock) are still captured in the order they were made, so they replay in that order', async () => {
    const r = rig();
    await r.store.open();
    r.state.offline = true;
    await r.controller.acknowledge(ID);
    await r.controller.start(ID);
    await r.controller.progress(ID, { comment: 'x' });
    const times = (await r.outbox.list()).map((i) => i.capturedAt);
    expect(new Set(times).size).toBe(3);
    expect((await r.controller.queued(ID)).map((q) => q.command)).toEqual(['hrm.task.acknowledge', 'hrm.task.start', 'hrm.task.progress']);
    r.state.offline = false;
    await r.controller.sendNow();
    expect(r.commands().map((c) => c.path.split('/').pop())).toEqual(['acknowledge', 'start', 'progress']);
  });

  it('TFA-27, -28: a progress update needs a note or minutes; a second tap while one is being saved makes no second action', async () => {
    const r = rig();
    await r.store.open();
    expect(await r.controller.progress(ID, {})).toEqual({ kind: 'gaps', gaps: ['nothing'] });
    expect(await r.controller.progress(ID, { workMinutes: -5, comment: 'x' })).toEqual({ kind: 'gaps', gaps: ['minutes'] });
    const first = r.controller.progress(ID, { comment: 'half done', workMinutes: 30 });
    const second = await r.controller.progress(ID, { comment: 'half done', workMinutes: 30 });
    expect(second.kind).toBe('busy');
    expect((await first).kind).toBe('sent');
    expect(r.commands()).toHaveLength(1);
    expect(JSON.parse(r.commands()[0]?.body as string)).toEqual({ comment: 'half done', workMinutes: 30 });
  });

  it('TFA-30, TFA-19: submit is blocked on the phone while a required checkpoint is open; a checkpoint waiting to be sent counts; then submit goes after it, in order', async () => {
    const r = rig();
    await r.store.open();
    const task = readTaskDetail(detail);
    expect(await r.controller.submit(task, { summary: 'x' }, [])).toEqual({ kind: 'gaps', gaps: ['checkpoints'] });
    r.state.offline = true;
    await r.controller.checkpoint(ID, CP, 'door ok');
    const queued = await r.controller.queued(ID);
    expect(queued[0]).toMatchObject({ checkpointId: CP, state: 'waiting', text: 'door ok' });
    expect((await r.controller.submit(task, { summary: 'all done' }, queued)).kind).toBe('sent');
    r.state.offline = false;
    await r.controller.sendNow();
    expect(r.commands().map((c) => c.path)).toEqual([`/api/hrm/tasks/${ID}/checkpoints/${CP}/complete`, `/api/hrm/tasks/${ID}/submit`]);
  });

  it('TFA-36: "cannot be performed" needs a reason from the list and an explanation; the list is kept for use offline', async () => {
    const r = rig();
    await r.store.open();
    expect((await r.controller.blockers()).map((b) => b.code)).toEqual(['access_denied']);
    r.state.offline = true;
    expect((await r.controller.blockers()).map((b) => b.code)).toEqual(['access_denied']);
    expect(await r.controller.cannotPerform(ID, '', '')).toEqual({ kind: 'gaps', gaps: ['blocker', 'comment'] });
    expect((await r.controller.cannotPerform(ID, 'access_denied', 'Gate locked')).kind).toBe('sent');
    r.state.offline = false;
    await r.controller.sendNow();
    expect(JSON.parse(r.commands()[0]?.body as string)).toEqual({ blocker: 'access_denied', comment: 'Gate locked' });
  });

  it('OFF-07: a task cancelled while the person was offline answers the conflict: the server\'s status is shown, the person\'s note is reported as kept, and the person may dismiss it', async () => {
    const r = rig({ changed: true });
    await r.store.open();
    r.state.offline = true;
    await r.controller.progress(ID, { comment: 'nearly done' });
    r.state.offline = false;
    await r.controller.sendNow();
    const [view] = await r.controller.queued(ID);
    expect(view).toMatchObject({ state: 'changed', reason: 'errors.hrm.task.changed', text: 'nearly done', changed: { status: 'closed', closureReason: 'cancelled', keptAsComment: true } });
    expect(r.commands()).toHaveLength(1); // not retried: the server's version wins
    await r.controller.discard(view?.key as string);
    expect(await r.controller.queued(ID)).toEqual([]);
  });

  it('MOB-02: no command carries a position or a file', async () => {
    const r = rig();
    await r.store.open();
    await r.controller.acknowledge(ID);
    await r.controller.start(ID);
    await r.controller.progress(ID, { comment: 'x' });
    await r.controller.checkpoint(ID, CP, 'n');
    await r.controller.rework(ID, 'fixed');
    for (const c of r.commands()) expect(String(c.body)).not.toMatch(/latitude|longitude|location|fileIds|signature/i);
  });

  it('ONB-15: the handover tab exists only while the server lists the person\'s offboarding tasks, and needs a connection', async () => {
    const r = rig();
    await r.store.open();
    expect(await r.controller.clearance()).toBeNull();
    r.state.clearance = [{ id: 't1', kind: 'onboarding', title: { en: 'Contract' }, status: 'pending', mine: true }];
    expect(await r.controller.clearance()).toBeNull();
    r.state.clearance = [{ id: 't2', kind: 'offboarding', title: { en: 'Return laptop' }, status: 'pending', mine: true, rowVersion: 2 }];
    expect((await r.controller.clearance())?.items.map((t) => t.id)).toEqual(['t2']);
    r.state.offline = true;
    expect(await r.controller.clearance()).toBeNull();
  });
});
