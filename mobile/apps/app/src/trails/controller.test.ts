// The trail on the running app (slice S1.81e, CR-199 Part B2; R-2260 to R-2272; FR-HRM-ATT-72, -79, FR-HRM-OFF-03, FR-HRM-PRV-02, -06): the real runtime, keeper, queue, attendance and trail
// functions over a server and a phone service that are played here. The rules of the service itself are checked on the JVM (modules/erp-trail/checks).
import { AppState } from 'react-native';
import { ApiClient } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import type { TrailBegin, TrailNative, TrailRecord } from '../../modules/erp-trail/src';
import { registerAttendance } from '../attendance/register';
import { StoreKeys } from '../auth/controller';
import type { SessionController } from '../auth/controller';
import { DatabaseKeeper } from '../offline/keeper';
import { ShellRuntime } from '../shell/runtime';
import { registerTrails } from './register';

const T0 = Date.parse('2026-12-28T03:00:00Z');
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: new TextEncoder().encode(JSON.stringify(body)) });
const turns = async (n = 60) => { for (let i = 0; i < n; i++) await new Promise((r) => setImmediate(r)); };
const RULES = { sampleIntervalMinutes: 5, minMovementM: 20, accuracyCeilingM: 100, maxPointsPerDay: 60, retentionDays: 30, batteryFloorPercent: 15, pauseAllowed: true, pausesPerDay: 2, pauseMaxMinutes: 30 };

/** The phone's service as the module shows it: what it was told, and what it holds. */
function service() {
  const s = { session: null as string | null, open: false, killed: false, quiet: null as string | null, held: [] as TrailRecord[], erased: 0, begun: [] as TrailBegin[], permitted: true, visible: true, failErase: false };
  const native: TrailNative = {
    status: () => ({ session: s.session, open: s.open, running: s.open && !s.killed, quiet: s.quiet, since: null, pauses: 0, held: s.held.length, visible: s.visible, permitted: s.permitted, precise: s.permitted }),
    begin: async (c) => { s.begun.push(c); s.session = c.session; s.open = s.permitted; s.killed = false; },
    rest: async (kind) => { if (!s.open) return false; s.quiet = kind; return true; },
    finish: async () => { s.open = false; s.quiet = null; },
    first: async (n) => s.held.slice(0, n),
    drop: async (n) => { s.held.splice(0, n); },
    erase: async () => { s.erased += 1; if (s.failErase) throw new Error('still there'); Object.assign(s, { session: null, open: false, quiet: null, held: [] }); },
    addListener: () => ({ remove: () => undefined }),
  };
  return { s, native, walk: (minute: number) => s.held.push({ session: s.session as string, at: T0 + minute * 60_000, latitude: 24.86, longitude: 67.01, accuracyM: 8, mock: false }) };
}

function rig() {
  const phone = service();
  const server = {
    offline: false, hold: null as Promise<void> | null, licensed: true, why: null as string | null, session: null as string | null, thisPhone: true, opens: 's1', refuse: null as string | null, batch: null as string | null, over: false,
    /** Every answer instead of the real one: a status and its code. */ says: null as [number, string] | null, punches: true, minutes: 0,
    batches: [] as { sessionId: string; points: unknown[] }[], decisions: [] as string[], asked: 0,
  };
  const receipt = (command: string, extra: object = {}) => ({ key: 'k', command, outcome: 'accepted', receivedAt: '2026-12-28T04:00:00Z', ...extra });
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (server.offline) throw new Error('network');
      if (server.says) return json(server.says[0], { title: server.says[1] });
      const path = request.path.split('?')[0] as string;
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : new TextDecoder().decode(request.body)) as Record<string, never> : {};
      if (path.startsWith('/api/hrm/trails') && !server.licensed) return { status: 404, headers: {}, body: new Uint8Array() };
      if (path === '/api/hrm/trails/my') {
        server.asked += 1;
        await server.hold;
        return json(200, {
          companyId: 'c1', asOf: '2026-12-28T04:00:00Z', why: server.why, recorded: !server.why, notice: { versionNo: 1, title: 'Way', body: 'B', whoSees: { en: 'Manager' } }, viewers: [], decision: null, rules: RULES,
          session: server.session && !server.why ? { sessionId: server.session, openedAt: '2026-12-28T03:00:00Z', mustCloseAt: '2026-12-28T12:30:00Z', thisPhone: server.thisPhone } : null,
        });
      }
      if (path === '/api/hrm/trails/my/decision') {
        const { decision } = body as unknown as { decision: string };
        server.decisions.push(decision);
        server.why = decision === 'accepted' ? null : decision;
        if (decision !== 'accepted') server.session = null;
        return json(201, {});
      }
      if (path === '/api/hrm/trails/points') {
        if (server.batch) return json(409, { title: server.batch, receipt: receipt('hrm.trail.points', { outcome: 'rejected', errorCode: server.batch }) });
        const batch = body as unknown as { sessionId: string; points: unknown[] };
        server.batches.push(batch);
        return json(200, { ...receipt('hrm.trail.points'), trail: { sessionId: batch.sessionId, stored: batch.points.length, refused: {}, open: !server.over } });
      }
      if (path === '/api/hrm/attendance/mobile-punches') {
        if (!server.punches) return json(503, { title: 'errors.http.503' });
        if (server.refuse) return json(400, { title: server.refuse, receipt: receipt('hrm.attendance.mobile_punch', { outcome: 'rejected', errorCode: server.refuse }) });
        const { direction } = body as unknown as { direction: string };
        if (direction === 'in' && !server.why) server.session = server.opens;
        if (direction === 'out') server.session = null;
        return json(201, { ...receipt('hrm.attendance.mobile_punch'), punch: { result: 'inside' } });
      }
      if (path === '/api/hrm/attendance/location-notice') return json(200, { companyId: 'c1', locationEnabled: false });
      if (path === '/api/kernel/me') return json(200, { displayName: 'Ayesha', permissions: [], timeZone: 'Asia/Karachi' });
      if (path === '/api/sync/entities') return json(200, []);
      return json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date(T0 + server.minutes * 60_000) },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const secrets = new Map<string, string>([[StoreKeys.owner, 'ayesha']]);
  const full = { secrets: false };
  const keys = { get: async (k: string) => secrets.get(k) ?? null, set: async (k: string, v: string) => { if (full.secrets) throw new Error('full'); secrets.set(k, v); }, remove: async (k: string) => { secrets.delete(k); } };
  let file: ReturnType<typeof sqlitePort> | null = null;
  const disk = { full: false };
  const keeper = new DatabaseKeeper({ keys, randomBytes: (n) => new Uint8Array(n).fill(7), open: async () => { if (disk.full) throw new Error('full'); return ({ ...(file ??= sqlitePort()), close: async () => undefined }); }, deleteFiles: async () => { file = null; } }, 'erp.db');
  const session = { shellApi: new ApiClient(env), rawPolicy: async () => null, lastContactAt: async () => env.clock.now(), recordContact: async () => undefined } as unknown as SessionController;
  const location = { permission: async () => 'granted' as const, request: jest.fn(async () => 'granted' as const), servicesEnabled: async () => true, fix: async () => null, openSettings: () => undefined };
  /** The app opened (again): the server, the phone's service and the file are the same, nothing else is remembered. */
  const open = async () => {
    let n = 0;
    const run = Math.floor(Math.random() * 1e9);
    const runtime = new ShellRuntime({ controller: session, keeper, clock: env.clock, newKey: () => `key-${run}-${String(++n).padStart(6, '0')}`, requestPushToken: async () => ({ kind: 'unavailable' }), syncEveryMs: 1, schedule: () => () => undefined });
    const attendance = registerAttendance(runtime, { clock: env.clock, language: () => 'en', location });
    const trails = registerTrails(runtime, { location, language: () => 'en', native: phone.native, secure: keys });
    await runtime.start({ ...runtime.policyView, features: new Set(['hrm.core', 'hrm.field_trails']) });
    await turns();
    return { runtime, attendance, trails };
  };
  type App = Awaited<ReturnType<typeof open>>;
  const unlock = async (app: App) => {
    await app.runtime.start({ ...app.runtime.policyView, features: new Set(['hrm.core', 'hrm.field_trails']) });
    await turns();
  };
  /** As the session does it: the store and the service's files go, the secure store's own values stay but the owner's. */
  const signOut = async (app: App) => {
    await app.runtime.stop();
    app.runtime.sessionOver();
    await turns();
    await phone.native.erase();
    await keeper.erase();
    secrets.delete(StoreKeys.owner);
  };
  const signIn = (person: string) => { secrets.set(StoreKeys.owner, person); return open(); };
  return { secrets, phone, server, open, keeper, unlock, signOut, signIn, disk, full };
}

const queue = async (runtime: ShellRuntime) => (await runtime.items()).filter((i) => i.command === 'hrm.trail.points');

describe('starting and stopping (R-2264, R-2270)', () => {
  it('starts only when the server says that a session is open for this phone, with the server\'s rules and time', async () => {
    const r = rig();
    const app = await r.open();
    expect(r.phone.s.begun).toEqual([]);
    expect(app.trails.mood).toBe('none');
    await app.attendance.punch('in');
    await turns();
    expect(r.phone.s.begun).toEqual([{
      session: 's1', intervalMs: 302_000, movementM: 20, ceilingM: 100, maxPoints: 60, batteryFloor: 15, pauseMs: 1_800_000, pausesPerDay: 2, remainingMs: 8.5 * 3_600_000, agoMs: 3_600_000,
      channel: 'My work trail', title: 'My work trail', on: 'Your way is recorded until you check out.', quiet: 'Nothing is recorded at the moment.',
    }]);
    expect(app.trails.mood).toBe('on');
  });

  it.each([['off', null], ['not_assigned', null], ['not_answered', null], ['declined', null], [null, false]] as const)('does not start: why %s, this phone %s', async (why, thisPhone) => {
    const r = rig();
    Object.assign(r.server, { why, thisPhone: thisPhone ?? true });
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    expect(r.phone.s.begun).toEqual([]);
    expect(app.trails.mood).toBe(why === 'not_answered' ? 'ask' : 'none');
  });

  it('a check-in without a connection starts nothing until the server has answered it', async () => {
    const r = rig();
    const app = await r.open();
    r.server.offline = true;
    await app.attendance.punch('in');
    await turns();
    expect(r.phone.s.begun).toEqual([]);
    r.server.offline = false;
    await app.runtime.syncNow(true);
    await turns();
    expect(r.phone.s.begun).toHaveLength(1);
  });

  it('a check-out and a break count at the tap, also without a connection; back from the break it goes on', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.server.offline = true;
    await app.attendance.punch('break_out');
    await turns();
    expect([r.phone.s.quiet, app.trails.mood]).toEqual(['break', 'break']);
    await app.attendance.punch('break_in');
    await turns();
    expect(app.trails.mood).toBe('on');
    await app.attendance.punch('out');
    await turns();
    expect([r.phone.s.open, app.trails.mood]).toEqual([false, 'none']);
  });

  it('a check-out the server refuses is asked about, and recording goes on only because the server says so', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.server.refuse = 'errors.hrm.location.outside_fence';
    await app.attendance.punch('out');
    await turns();
    expect(r.phone.s.begun).toHaveLength(2);
    expect(r.phone.s.open).toBe(true);
    r.server.session = null;
    await app.attendance.punch('out');
    await turns();
    expect(r.phone.s.open).toBe(false);
  });

  it('an end the server learnt elsewhere, in the answer to a batch or when asked, stops the service', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    r.server.over = true;
    await app.runtime.syncNow(true);
    await turns();
    expect(r.server.batches.map((b) => [b.sessionId, b.points.length])).toEqual([['s1', 1]]);
    expect(r.phone.s.open).toBe(false);
    r.phone.s.open = true; r.server.session = null;
    await app.runtime.syncNow(true);
    await turns();
    expect(r.phone.s.open).toBe(false);
  });

  it('the app opened again goes on with a session the server still knows, and with a break', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await app.attendance.punch('break_out');
    await turns();
    await app.runtime.stop();
    const again = await r.open();
    expect(r.phone.s.begun.length).toBeGreaterThan(1);
    expect(again.trails.mood).toBe('break');
  });

  it('no session of the app, no trail: however the session ended, the service stops and keeps what it holds for the same person', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    await app.runtime.stop(); // locked: recording goes on, the store is closed
    expect(r.phone.s.open).toBe(true);
    app.runtime.sessionOver();
    await turns();
    expect([r.phone.s.open, r.phone.s.held.length, r.phone.s.erased]).toEqual([false, 1, 0]);
  });

  it('asks the server at every opening of the app, also when it was only locked', async () => {
    const r = rig();
    const app = await r.open();
    const { asked } = r.server;
    await app.runtime.syncNow(true);
    expect(r.server.asked).toBe(asked); // nothing runs: a synchronisation asks nothing
    await app.runtime.stop();
    r.server.why = 'not_answered'; // a new notice was published meanwhile
    await app.runtime.start({ ...app.runtime.policyView, features: new Set(['hrm.core', 'hrm.field_trails']) });
    await turns();
    expect(app.trails.mood).toBe('ask');
  });

  it('back on the screen, a service that was stopped or could not start is asked for at once; one that runs, or was ended by a check-out, is not', async () => {
    const back = jest.spyOn(AppState, 'addEventListener');
    const r = rig();
    const app = await r.open();
    const change = back.mock.calls.filter(([name]) => name === 'change').pop()![1] as (state: string) => void;
    back.mockRestore();
    await app.attendance.punch('in');
    await turns();
    const { asked } = r.server;
    change('active');
    await turns();
    expect([r.server.asked, r.phone.s.begun.length]).toEqual([asked, 1]);

    r.phone.s.killed = true;
    change('background');
    await turns();
    expect(r.phone.s.begun).toHaveLength(1);
    change('active');
    await turns();
    expect(r.phone.s.begun).toHaveLength(2);
    expect(app.trails.mood).toBe('on');

    Object.assign(r.phone.s, { open: false, permitted: false }); // the location was taken away, and is allowed again in the phone's settings
    change('active');
    await turns();
    expect(app.trails.mood).toBe('blocked');
    r.phone.s.permitted = true;
    change('active');
    await turns();
    expect(app.trails.mood).toBe('on');

    r.server.offline = true;
    await app.attendance.punch('out');
    await turns();
    r.server.offline = false;
    const { length } = r.phone.s.begun;
    change('active');
    await turns();
    expect(r.phone.s.begun).toHaveLength(length);
    expect(app.trails.mood).toBe('none');
  });

  it('an answer that arrives when the session of the app has just ended starts nothing', async () => {
    const r = rig();
    const app = await r.open();
    r.server.session = 's1';
    let answer: () => void = () => undefined;
    r.server.hold = new Promise((resolve) => { answer = resolve; });
    const opening = app.trails.open();
    await turns();
    app.runtime.sessionOver();
    answer();
    await opening;
    expect([r.phone.s.begun, r.phone.s.open]).toEqual([[], false]);
  });

  it('R-2263: with the notifications off, or the location not allowed, the person is told that nothing is recorded', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.s.visible = false;
    await app.runtime.syncNow(true);
    expect(app.trails.mood).toBe('hidden');
    Object.assign(r.phone.s, { visible: true, permitted: false });
    await app.runtime.syncNow(true);
    expect(app.trails.mood).toBe('blocked');
  });
});

describe('sending and forgetting (R-2262, R-2269)', () => {
  it('what the service holds stays with it until the server has just answered (review L2), counts as unsent, and goes with one synchronisation; after the answer nothing is left', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    for (let m = 5; m < 40; m += 5) r.phone.walk(m);
    r.server.offline = true;
    await app.runtime.syncNow(true);
    expect([r.phone.s.held.length, (await queue(app.runtime)).length, await app.runtime.unsent()]).toEqual([7, 0, 1]);
    r.server.offline = false;
    await app.runtime.syncNow(true);
    await turns();
    expect(r.server.batches[0]?.points).toHaveLength(7);
    expect([r.phone.s.held, await queue(app.runtime), await app.runtime.unsent()]).toEqual([[], [], 0]);
  });

  it.each(['errors.hrm.trail.off', 'errors.hrm.trail.no_consent', 'errors.hrm.trail.session_unknown'])('the answer %s: stopped, and nothing is left on the phone', async (code) => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    r.server.batch = code;
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.session, r.phone.s.held, await queue(app.runtime)]).toEqual([null, [], []]);
  });

  it('a refusal about an earlier session leaves the running one alone', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.s.held.push({ session: 'old', at: T0, latitude: 1, longitude: 1, accuracyM: 1, mock: false });
    r.server.batch = 'errors.hrm.trail.session_unknown';
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.open, r.phone.s.erased, await queue(app.runtime)]).toEqual([true, 0, []]);
  });

  it('the licence is gone (404): stopped and deleted, also what waited; a failing or shut server says nothing', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    r.server.offline = true;
    await app.runtime.syncNow(true);
    expect([r.phone.s.open, r.phone.s.erased]).toEqual([true, 0]);
    Object.assign(r.server, { offline: false, licensed: false });
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.session, r.phone.s.open, await queue(app.runtime)]).toEqual([null, false, []]);
  });

  it('FR-HRM-PRV-06: taking the yes back works at once and without a connection; the server is told later and recording never starts again in between', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    r.server.offline = true;
    expect(await app.trails.answer('withdrawn')).toEqual({ kind: 'refused', code: 'withdraw_waiting' });
    expect([r.phone.s.session, r.phone.s.held, await queue(app.runtime), r.server.decisions]).toEqual([null, [], [], []]);
    await app.runtime.stop();
    const begun = r.phone.s.begun.length;
    r.server.offline = false;
    await r.open(); // killed and opened again: the server still thinks that recording runs
    expect(r.server.decisions).toEqual(['withdrawn']);
    expect(r.phone.s.begun).toHaveLength(begun);
  });

  it('declining deletes too, and accepting asks for the notification and the location but starts nothing by itself', async () => {
    const r = rig();
    r.server.why = 'not_answered';
    const app = await r.open();
    expect(app.trails.mood).toBe('ask');
    expect(await app.trails.answer('declined')).toMatchObject({ kind: 'done' });
    r.server.why = 'not_answered';
    expect(await app.trails.answer('accepted')).toMatchObject({ kind: 'done' });
    expect(r.server.decisions).toEqual(['declined', 'accepted']);
    expect(r.phone.s.begun).toEqual([]);
  });

  it('R-1802: another person on the phone starts with nothing of the one before', async () => {
    const r = rig();
    r.server.why = 'not_answered';
    const app = await r.open();
    await app.runtime.stop();
    await r.keeper.erase();
    expect([app.trails.my, app.trails.mood]).toEqual([null, 'none']);
  });

  it('a customer without trails is never asked anything', async () => {
    const r = rig();
    const app = await r.open();
    const asked = r.server.asked;
    await app.runtime.start({ ...app.runtime.policyView, features: new Set(['hrm.core']) });
    app.trails.forget();
    await app.runtime.syncNow(true);
    await turns();
    expect(r.server.asked).toBe(asked);
  });
});

describe('review H1, R-2275: whoever checked out on this phone is not recorded, whatever the server still thinks', () => {
  /** Checked in, offline, checked out, locked, and the connection is back. */
  const gone = async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.server.offline = true;
    await app.attendance.punch('out');
    await turns();
    expect(r.phone.s.open).toBe(false);
    await app.runtime.stop();
    r.server.offline = false;
    return { r, app, begun: r.phone.s.begun.length };
  };

  it.each([['is sent with the same synchronisation', 1, true, null], ['still waits for its next try', 0, true, 's1'], ['cannot be taken by the server', 1, false, 's1']] as const)('unlocked, and the check-out %s', async (_, minutes, punches, open) => {
    const { r, app, begun } = await gone();
    Object.assign(r.server, { minutes, punches });
    await r.unlock(app);
    expect(r.server.session).toBe(open); // what the server thinks
    expect([r.phone.s.begun.length, r.phone.s.open, app.trails.mood]).toEqual([begun, false, 'none']);
    await app.runtime.stop();
    const again = await r.open(); // killed and opened again
    expect([r.phone.s.begun.length, again.trails.mood]).toEqual([begun, 'none']);
  });

  it('the page, "Allow", an answer and the way back to the app start nothing either', async () => {
    const { r, app, begun } = await gone();
    r.server.punches = false;
    await r.unlock(app);
    await app.trails.open();
    await app.trails.allowAgain();
    await app.trails.answer('accepted');
    await app.trails.back();
    expect([r.server.session, r.phone.s.begun.length, r.phone.s.open]).toEqual(['s1', begun, false]);
  });

  it('a check-out that was lost at the sign-out still counts, until the server takes a check-in again', async () => {
    const { r, app, begun } = await gone();
    await r.signOut(app);
    const again = await r.signIn('ayesha');
    expect([r.server.session, r.phone.s.begun.length]).toEqual(['s1', begun]);
    await again.attendance.punch('in');
    await turns();
    expect([r.phone.s.begun.length, r.phone.s.open]).toEqual([begun + 1, true]);
  });

  it.each(['errors.sync.online_only', 'errors.sync.outside_backdating_window', 'errors.hrm.location.offline_not_allowed'])('review M4: a check-out refused only because it came late (%s) stands, until the server takes a check-in', async (code) => {
    const { r, app, begun } = await gone();
    Object.assign(r.server, { minutes: 30, refuse: code });
    await r.unlock(app);
    expect((await app.runtime.items()).map((i) => [i.state, i.reason])).toContainEqual(['rejected', code]);
    await app.trails.open();
    await app.runtime.syncNow(true);
    await turns();
    expect([r.server.session, r.phone.s.begun.length, r.phone.s.open, app.trails.mood]).toEqual(['s1', begun, false, 'none']);
    await app.runtime.stop();
    const again = await r.open(); // killed and opened again
    expect([r.phone.s.begun.length, r.phone.s.open]).toEqual([begun, false]);
    r.server.refuse = null;
    await again.attendance.punch('in');
    await turns();
    expect([r.phone.s.begun.length, r.phone.s.open]).toEqual([begun + 1, true]);
  });

  it('review M4: a later check-out that is refused on its own merits does not undo the earlier one', async () => {
    const { r, app, begun } = await gone();
    Object.assign(r.server, { minutes: 30, refuse: 'errors.sync.online_only' });
    await r.unlock(app);
    Object.assign(r.server, { minutes: 31, refuse: 'errors.hrm.location.outside_fence' });
    await app.attendance.punch('out');
    await turns();
    expect([r.phone.s.begun.length, r.phone.s.open]).toEqual([begun, false]);
  });

  it.each([['a new notice waits and is accepted', { why: 'not_answered' }], ['the company switches off and on', { why: 'off' }], ['the licence is gone and comes back', { licensed: false }]] as const)('review M5: a late check-out stands while the server only hides the session: %s', async (what, hidden) => {
    const { r, app, begun } = await gone();
    Object.assign(r.server, { minutes: 30, refuse: 'errors.sync.online_only', ...hidden });
    await r.unlock(app);
    await app.runtime.syncNow(true);
    await turns();
    if (what.includes('notice')) await app.trails.answer('accepted');
    else Object.assign(r.server, { why: null, licensed: true });
    await app.trails.open();
    await app.runtime.stop();
    const again = await r.open();
    expect([again.trails.my?.session?.id, r.phone.s.begun.length, r.phone.s.open]).toEqual(['s1', begun, false]);
  });

  it('review L7: the encrypted store does not open: the server\'s word that no session is open still stops the service', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    await app.runtime.stop();
    r.disk.full = true;
    await r.unlock(app);
    await app.trails.open();
    expect(r.phone.s.open).toBe(true); // the server still says so, and nothing new is begun
    expect(r.phone.s.begun).toHaveLength(1);
    r.server.session = null;
    await app.trails.open();
    expect(r.phone.s.open).toBe(false);
  });

  it('review L8: what is remembered of a check-out goes as soon as the server holds no session, and no empty entry of a person stays', async () => {
    const { r, app } = await gone();
    expect(r.secrets.get('erp.trail.notes')).toMatch(/^\{"ayesha":\{"out":"key-[^"]+"\}\}$/); // no place, time or name
    Object.assign(r.server, { minutes: 1 });
    await r.unlock(app);
    expect(r.server.session).toBeNull();
    expect(r.secrets.get('erp.trail.notes')).toBe('{}');
    await r.signOut(app);
    const other = await r.signIn('bilal');
    await other.attendance.punch('in');
    await other.attendance.punch('out');
    await turns();
    expect(r.secrets.get('erp.trail.notes')).toBe('{}');
  });

  it('review L1: a check-in made without a connection, the app killed, then sent: the trail starts', async () => {
    const r = rig();
    const app = await r.open();
    r.server.offline = true;
    await app.attendance.punch('in');
    await app.runtime.stop();
    Object.assign(r.server, { offline: false, minutes: 1 });
    await r.open();
    expect([r.server.session, r.phone.s.open]).toEqual(['s1', true]);
  });
});

describe('review M1, R-2276: when nobody vouches for the session any more, recording stops and what is held stays', () => {
  const running = async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    r.phone.walk(5);
    return { r, app };
  };

  it.each([[401, 'errors.iam.session.ended'], [403, 'errors.iam.device.blocked'], [403, 'errors.iam.device.not_licensed'], [426, 'errors.iam.device.update_required'], [400, 'errors.hrm.attendance.company_required']] as const)('%s %s', async (status, code) => {
    const { r, app } = await running();
    r.server.says = [status, code];
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.open, r.phone.s.held.length, r.phone.s.erased, app.trails.mood]).toEqual([false, 1, 0, 'none']);
    r.server.says = null;
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.open, r.server.batches.length]).toEqual([true, 1]); // and it goes on once the server says so again
  });

  it.each([[403, 'errors.tenant.suspended'], [503, 'errors.tenant.maintenance'], [500, 'errors.http.500'], [429, 'errors.http.429']] as const)('%s %s says nothing about the trail', async (status, code) => {
    const { r, app } = await running();
    r.server.says = [status, code];
    await app.runtime.syncNow(true);
    await turns();
    expect([r.phone.s.open, r.phone.s.held.length, app.trails.mood]).toEqual([true, 1, 'on']);
  });
});

describe('review M2, R-2276, FR-HRM-PRV-06: a yes taken back is never lost', () => {
  const back = async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    return { r, app, begun: r.phone.s.begun.length };
  };

  it('taken back without a connection, signed out, somebody else in between, signed in again and checked in: the company is told and nothing is recorded', async () => {
    const { r, app, begun } = await back();
    r.server.offline = true;
    expect(await app.trails.answer('withdrawn')).toEqual({ kind: 'refused', code: 'withdraw_waiting' });
    expect(await app.runtime.unsent()).toBe(1);
    await r.signOut(app);
    Object.assign(r.server, { offline: false, why: 'not_assigned' });
    const other = await r.signIn('bilal');
    expect(r.server.decisions).toEqual([]); // not in somebody else's name
    await r.signOut(other);
    r.server.why = null;
    const again = await r.signIn('ayesha');
    expect(r.server.decisions).toEqual(['withdrawn']);
    await again.attendance.punch('in');
    await turns();
    expect([r.phone.s.begun.length, r.phone.s.open]).toEqual([begun, false]);
  });

  it('the company hears it before a waiting check-in opens a session on it', async () => {
    const { r, app } = await back();
    await app.attendance.punch('out');
    await turns();
    r.server.offline = true;
    await app.trails.answer('withdrawn');
    await app.attendance.punch('in');
    await turns();
    Object.assign(r.server, { offline: false, minutes: 1 });
    await app.runtime.syncNow(true);
    await turns();
    expect([r.server.decisions, r.server.session, r.phone.s.open]).toEqual([['withdrawn'], null, false]);
  });

  it('the encrypted store does not open: the company is told directly, and "done" means that it was', async () => {
    const { r, app, begun } = await back();
    await app.runtime.stop();
    r.disk.full = true;
    await r.unlock(app);
    r.server.offline = true;
    expect(await app.trails.answer('withdrawn')).toEqual({ kind: 'refused', code: 'withdraw_waiting' });
    r.server.offline = false;
    expect(await app.trails.answer('withdrawn')).toEqual({ kind: 'done', value: undefined });
    expect([r.server.decisions, r.phone.s.begun.length, r.phone.s.open]).toEqual([['withdrawn'], begun, false]);
  });

  it('nothing could be written down either: the person is told so, nothing starts, and they can say it again', async () => {
    const { r, app, begun } = await back();
    r.full.secrets = true;
    r.server.offline = true;
    expect(await app.trails.answer('withdrawn')).toEqual({ kind: 'refused', code: 'withdraw_failed' });
    expect([r.phone.s.session, app.trails.my?.why]).toEqual([null, null]);
    await app.trails.open();
    expect(r.phone.s.begun).toHaveLength(begun);
    r.server.offline = false;
    expect(await app.trails.answer('withdrawn')).toMatchObject({ kind: 'done' });
    expect(r.server.decisions).toEqual(['withdrawn']);
  });
});

describe('review M3, R-2277: the app closed and opened again without a connection', () => {
  it('pause, go on and the withdrawal are still there and work at once', async () => {
    const r = rig();
    const app = await r.open();
    await app.attendance.punch('in');
    await turns();
    await app.runtime.stop();
    r.server.offline = true;
    const { trails } = await r.open();
    await trails.open();
    expect([trails.mood, trails.my?.rules?.pauseMinutes, trails.my?.notice?.versionNo, trails.recalled]).toEqual(['on', 30, 1, '2026-12-28T04:00:00Z']);
    expect(await trails.pause(true)).toBe(true);
    expect(trails.mood).toBe('pause');
    expect(await trails.pause(false)).toBe(true);
    expect(trails.mood).toBe('on');
    r.phone.walk(5);
    expect(await trails.answer('withdrawn')).toEqual({ kind: 'refused', code: 'withdraw_waiting' });
    expect([r.phone.s.session, r.phone.s.held, r.phone.s.open]).toEqual([null, [], false]);
  });
});
