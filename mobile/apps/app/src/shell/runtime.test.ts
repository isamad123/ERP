import { ApiClient } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { registerAttendance } from '../attendance/register';
import type { SessionController } from '../auth/controller';
import type { SecureKeyStore } from '../auth/ports';
import { DatabaseKeeper } from '../offline/keeper';
import { ShellRuntime } from './runtime';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const turns = async (n = 30) => { for (let i = 0; i < n; i++) await new Promise((r) => setImmediate(r)); };

/** One running app: the real runtime, keeper and attendance function; the server knows who is signed in and who accepted the notice. */
function rig() {
  const s = { user: 'ayesha', offline: false, unopenable: false, accepted: new Set<string>(), holdMe: null as Promise<void> | null };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (s.offline) throw new Error('network');
      const { user } = s;
      const path = request.path.split('?')[0];
      if (path === '/api/kernel/me') {
        await s.holdMe;
        return json(200, { displayName: user, permissions: user === 'ayesha' ? [{ code: 'hrm.team.read' }] : [], timeZone: 'Asia/Karachi' });
      }
      if (path === '/api/hrm/attendance/location-notice/acknowledge') { s.accepted.add(user); return json(201, {}); }
      if (path === '/api/hrm/attendance/location-notice') return json(200, { companyId: 'c1', locationEnabled: true, notice: { versionNo: 1, language: 'en', title: 'Why', body: 'Because' }, acknowledged: s.accepted.has(user) });
      return json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-24T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const secrets = new Map<string, string>();
  const keys: SecureKeyStore = { get: async (k) => secrets.get(k) ?? null, set: async (k, v) => { secrets.set(k, v); }, remove: async (k) => { secrets.delete(k); } };
  let file: ReturnType<typeof sqlitePort> | null = null;
  const keeper = new DatabaseKeeper({ keys, randomBytes: (n) => new Uint8Array(n).fill(7), open: async () => { if (s.unopenable) throw new Error('database disk image is malformed'); return { ...(file ??= sqlitePort()), close: async () => undefined }; }, deleteFiles: async () => { file = null; } }, 'erp.db');
  const api = new ApiClient(env);
  const session = { shellApi: api, rawPolicy: async () => null, lastContactAt: async () => env.clock.now(), recordContact: async () => undefined } as unknown as SessionController;
  let n = 0;
  const runtime = new ShellRuntime({ controller: session, keeper, clock: env.clock, newKey: () => `key-${String(++n).padStart(8, '0')}`, requestPushToken: async () => ({ kind: 'unavailable' }), syncEveryMs: 1, schedule: () => () => undefined });
  const fixes: string[] = [];
  const attendance = registerAttendance(runtime, {
    clock: env.clock, language: () => 'en',
    location: { permission: async () => 'granted', request: async () => 'granted', servicesEnabled: async () => true, fix: async () => { fixes.push(s.user); return { latitude: 24.86, longitude: 67, accuracyM: 5, mock: false }; }, openSettings: () => undefined },
  });
  return { s, runtime, keeper, attendance, fixes, fileThere: () => file !== null };
}

describe('a store that cannot be opened (S1.76a R-1797, review M1; FR-HRM-OFF-12)', () => {
  it('nobody can count what it holds, so signing out is never told "nothing is waiting"; once it opens the count is there again', async () => {
    const r = rig();
    await r.runtime.start(r.runtime.policyView);
    await r.runtime.outboxOrNull!.enqueue({ command: 'c', path: '/x', body: {} });
    await r.runtime.stop();
    r.s.unopenable = true;
    await r.runtime.start(r.runtime.policyView);
    expect(r.runtime.state.active).toBe(true);
    expect(await r.runtime.unsent()).toBeNull();
    expect(r.fileThere()).toBe(true);
    await r.runtime.stop();
    Object.assign(r.s, { unopenable: false, offline: true });
    await r.runtime.start(r.runtime.policyView);
    expect(await r.runtime.unsent()).toBe(1);
  });
});

describe('what the attendance screen may promise (R-2279 c; FR-HRM-OFF-01)', () => {
  it.each([[null, false], [48, true]])('the policy the phone holds decides whether a punch is "sent later" (offline hours: %s)', async (maxOfflineHours, later) => {
    const r = rig();
    await r.runtime.start({ ...r.runtime.policyView, maxOfflineHours });
    const screen = r.runtime.screens.render('attendance') as { props: { sendsLater(): boolean } };
    expect(screen.props.sendsLater()).toBe(later);
    await r.runtime.stop();
  });
});

describe('one running app, two people (R-1802; FR-HRM-MSEC-03, FR-HRM-OFF-12)', () => {
  it('erasing the data also clears what the app holds in memory: cards, permissions, file names, the client and the store', async () => {
    const r = rig();
    await r.runtime.start(r.runtime.policyView);
    await turns();
    expect(r.runtime.state.permissions.has('hrm.team.read')).toBe(true);
    r.runtime.uploads.progress('ayesha-id-card.jpg', 1, 2);
    await r.runtime.stop();
    await r.keeper.erase();
    expect(r.runtime.state).toMatchObject({ active: false, widgets: [], uploads: [], sync: null, outcome: null });
    expect(r.runtime.state.permissions.size).toBe(0);
    expect(r.runtime.uploads.list()).toEqual([]);
    expect([r.runtime.client, r.runtime.keyValues, r.runtime.outboxOrNull]).toEqual([null, null, null]);
    // the next person has no connection: nothing of the first one stands in for their own answer
    Object.assign(r.s, { user: 'bilal', offline: true });
    await r.runtime.start(r.runtime.policyView);
    await turns();
    expect(r.runtime.state.permissions.size).toBe(0);
  });

  it('FR-HRM-ATT-43: the location notice one person accepted never counts for the next: without a connection no position of theirs is taken', async () => {
    const r = rig();
    await r.runtime.start(r.runtime.policyView);
    expect((await r.attendance.punch('in')).kind).toBe('notice');
    expect(await r.attendance.acceptNotice()).toBe('acknowledged');
    await r.attendance.punch('in');
    expect(r.fixes).toEqual(['ayesha']);
    await r.runtime.stop();
    await r.keeper.erase();
    Object.assign(r.s, { user: 'bilal', offline: true });
    await r.runtime.start(r.runtime.policyView);
    await r.attendance.punch('in');
    expect(r.fixes).toEqual(['ayesha']);
    // back online the second person is shown the notice before anything is taken
    r.s.offline = false;
    expect((await r.attendance.punch('in')).kind).toBe('notice');
    expect(r.fixes).toEqual(['ayesha']);
  });

  it('a slow answer meant for the person before is dropped', async () => {
    const r = rig();
    let release = (): void => undefined;
    r.s.holdMe = new Promise((done) => { release = done; });
    const starting = r.runtime.start(r.runtime.policyView).catch(() => undefined);
    await turns();
    await r.keeper.erase();
    release();
    await starting;
    await turns();
    expect(r.runtime.state.permissions.size).toBe(0);
  });

  it('a lock keeps the person\'s state: only an erase forgets it', async () => {
    const r = rig();
    await r.runtime.start(r.runtime.policyView);
    await turns();
    await r.runtime.stop();
    expect(r.runtime.state.permissions.has('hrm.team.read')).toBe(true);
  });

  it('FR-HRM-MOB-33, MUX-09 (R-2231): after a restart without a connection the greeting and the cards of the last visit are there; an erase removes them', async () => {
    const r = rig();
    await r.runtime.start(r.runtime.policyView);
    await turns();
    await r.runtime.stop();
    r.s.offline = true;
    await r.runtime.start(r.runtime.policyView);
    expect(r.runtime.state.name).toBe('ayesha');
    expect(r.runtime.state.permissions.has('hrm.team.read')).toBe(true);
    await r.runtime.stop();
    await r.keeper.erase();
    expect(r.runtime.state.name).toBeNull();
    await r.runtime.start(r.runtime.policyView);
    expect(r.runtime.state.name).toBeNull();
    expect(r.runtime.state.permissions.size).toBe(0);
  });
});
