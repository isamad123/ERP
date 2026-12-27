import { ApiClient, MonthCache, Outbox, OfflineStore, outboxStoreOf } from '@erp/mobile-api-client';
import type { ClientEnvironment, Fix, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { AttendanceController, FIX_TIMEOUT_MS, GOOD_ENOUGH_UNKNOWN_M, goodEnoughM } from './controller';
import type { LocationPort, PermissionState } from './location';


const encoder = new TextEncoder();
const decoder = new TextDecoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const receipt = (key: string, outcome = 'accepted', extra: Record<string, unknown> = {}) => ({ key, command: 'hrm.attendance.mobile_punch', outcome, receivedAt: '2026-12-14T04:00:01Z', deviceTime: '2026-12-14T04:00:00Z', resultRef: 'e1', ...extra });
const notice = (acknowledged: boolean, enabled = true) => ({ companyId: 'c1', locationEnabled: enabled, notice: enabled ? { versionNo: 3, language: 'en', title: 'Why', body: 'Because' } : null, acknowledged });
const FIX: Fix = { latitude: 24.8607, longitude: 67.0011, accuracyM: 9, mock: false };

/** A server that answers by path; `offline` makes every request fail as a lost network would. */
function rig(options: { notice?: unknown; permission?: PermissionState; request?: 'granted' | 'denied' | 'blocked'; services?: boolean; fix?: Fix | null } = {}) {
  const sent: HttpRequest[] = [];
  const asked: string[] = [];
  const state = { offline: false, notice: options.notice ?? notice(true), month: null as unknown };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : decoder.decode(request.body)) : null;
      if (request.path.startsWith('/api/hrm/attendance/location-notice/acknowledge')) {
        state.notice = { ...(state.notice as object), acknowledged: true };
        return json(201, { versionNo: body.versionNo });
      }
      if (request.path.startsWith('/api/hrm/attendance/location-notice')) return json(200, state.notice);
      if (request.path === '/api/hrm/attendance/mobile-punches') {
        if ((state.notice as { acknowledged?: boolean }).acknowledged === false) {
          return json(409, { title: 'errors.hrm.location.notice_not_acknowledged', status: 409, receipt: receipt(request.headers['idempotency-key'] as string, 'rejected', { errorCode: 'errors.hrm.location.notice_not_acknowledged' }) });
        }
        return json(201, { ...receipt(request.headers['idempotency-key'] as string), punch: { eventId: 'e1', result: body.locationStatus === 'ok' ? 'inside' : null, locationChecked: body.locationStatus === 'ok', flagged: false } });
      }
      if (request.path === '/api/hrm/attendance/regularization-requests') return json(202, { ...receipt(request.headers['idempotency-key'] as string, 'accepted', { command: 'hrm.attendance.regularization' }), request: { id: 'r1' } });
      if (request.path.startsWith('/api/hrm/me/attendance/month')) return json(200, state.month);
      return json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-14T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const outbox = new Outbox(api, outboxStoreOf(store), env.clock, () => `key-${String(++n).padStart(8, '0')}`);
  const location: LocationPort = {
    permission: async () => { asked.push('permission'); return options.permission ?? 'granted'; },
    request: async () => { asked.push('request'); return options.request ?? 'granted'; },
    servicesEnabled: async () => { asked.push('services'); return options.services ?? true; },
    fix: async (timeout, good) => { asked.push(`fix:${timeout}:${good}`); return options.fix === undefined ? FIX : options.fix; },
    openSettings: () => { asked.push('settings'); },
  };
  let changes = 0;
  const controller = new AttendanceController({
    api: () => api, outbox: () => outbox, store: () => store, location, clock: env.clock, language: () => 'en', seemsOffline: () => state.offline, changed: async () => { changes += 1; },
  });
  return { controller, store, outbox, sent, asked, state, changes: () => changes };
}

const punchBodies = (sent: HttpRequest[]) => sent.filter((r) => r.path === '/api/hrm/attendance/mobile-punches').map((r) => JSON.parse(r.body as string) as Record<string, unknown>);

describe('attendance controller (S1.68a; FR-HRM-MOB-40, MOB-43 to -47, ATT-43, ATT-46, OFF-03, OFF-05)', () => {

  it('ATT-43: the notice comes first; nothing is captured until it is accepted, then the punch carries one foreground fix', async () => {
    const r = rig({ notice: notice(false) });
    await r.store.open();
    const first = await r.controller.punch('in');
    expect(first.kind).toBe('notice');
    expect(r.asked).toEqual([]); // no permission prompt and no fix before the notice
    expect(await r.outbox.list()).toHaveLength(0);
    expect(await r.controller.acceptNotice()).toBe('acknowledged');
    const second = await r.controller.punch('in');
    expect(second).toMatchObject({ kind: 'sent', location: null, view: { state: 'accepted', result: 'inside', direction: 'in' } });
    expect(r.asked).toEqual(['services', 'permission', `fix:${FIX_TIMEOUT_MS}:${GOOD_ENOUGH_UNKNOWN_M}`]);
    expect(punchBodies(r.sent)).toEqual([{ companyId: 'c1', direction: 'in', locationStatus: 'ok', latitude: 24.8607, longitude: 67.0011, accuracyM: 9, mockLocation: false, offline: false }]);
  });

  it('OFF-06, API-03: a second tap while a punch is being captured does nothing; one action, one key', async () => {
    const r = rig();
    await r.store.open();
    const [a, b] = await Promise.all([r.controller.punch('in'), r.controller.punch('in')]);
    expect([a.kind, b.kind].sort()).toEqual(['busy', 'sent']);
    expect(await r.outbox.list()).toHaveLength(1);
    expect(punchBodies(r.sent)).toHaveLength(1);
  });

  it('MOB-44: permission refused or location off sends no coordinate and says why; the server\'s policy decides; the person is offered the settings', async () => {
    const denied = rig({ permission: 'undetermined', request: 'denied' });
    await denied.store.open();
    expect(await denied.controller.punch('in')).toMatchObject({ kind: 'sent', location: 'permission_denied' });
    expect(denied.asked).toEqual(['services', 'permission', 'request']);
    expect(punchBodies(denied.sent)[0]).toEqual({ companyId: 'c1', direction: 'in', locationStatus: 'unavailable', mockLocation: false, offline: false });
    denied.controller.openLocationSettings();
    expect(denied.asked).toContain('settings');

    const off = rig({ services: false });
    await off.store.open();
    expect(await off.controller.punch('out')).toMatchObject({ kind: 'sent', location: 'services_disabled' });
    expect(off.asked).toEqual(['services']); // no prompt when location is off on the phone
    expect(punchBodies(off.sent)[0]).toMatchObject({ locationStatus: 'services_disabled' });
    expect(punchBodies(off.sent)[0]).not.toHaveProperty('latitude');

    const noFix = rig({ fix: null });
    await noFix.store.open();
    expect(await noFix.controller.punch('in')).toMatchObject({ kind: 'sent', location: 'no_fix' });
  });

  it('R-1017: with location off for the company, or never known (first use without a connection), no position is taken at all', async () => {
    const off = rig({ notice: notice(true, false) });
    await off.store.open();
    expect(await off.controller.punch('in')).toMatchObject({ kind: 'sent', location: 'not_asked' });
    expect(off.asked).toEqual([]);

    const unknown = rig();
    await unknown.store.open();
    unknown.state.offline = true;
    const outcome = await unknown.controller.punch('in');
    expect(outcome).toMatchObject({ kind: 'sent', location: 'not_asked', view: { state: 'captured' } });
    expect(unknown.asked).toEqual([]);
  });

  it('ATT-43, PRV-06 (S1.76b, R-1805): location is on but the company has published no notice yet: nothing is asked of the phone and no position is taken, online and from the kept copy; the first punch after the notice shows it', async () => {
    const r = rig({ notice: { companyId: 'c1', locationEnabled: true, notice: null, acknowledged: false } });
    await r.store.open();
    expect(await r.controller.punch('in')).toMatchObject({ kind: 'sent', location: 'not_asked' });
    r.state.offline = true;
    expect(await r.controller.punch('out')).toMatchObject({ kind: 'sent', location: 'not_asked', view: { state: 'captured' } });
    expect(r.asked).toEqual([]);
    for (const item of await r.outbox.list()) expect(item.body).not.toHaveProperty('latitude');
    expect(punchBodies(r.sent)).toHaveLength(1);
    expect(punchBodies(r.sent)[0]).not.toHaveProperty('latitude');
    r.state.offline = false;
    r.state.notice = notice(false);
    expect((await r.controller.punch('out')).kind).toBe('notice');
    expect(r.asked).toEqual([]);
  });

  it('OFF-03, OFF-05: without a connection the punch stays on the phone as captured and is sent with the same key later; nothing logs the position', async () => {
    const r = rig();
    await r.store.open();
    await r.controller.loadNotice(); // known while online (kept on the phone)
    r.state.offline = true;
    const spies = (['log', 'info', 'warn', 'error', 'debug'] as const).map((m) => jest.spyOn(console, m).mockImplementation(() => undefined));
    const queued = await r.controller.punch('out');
    expect(queued).toMatchObject({ kind: 'sent', view: { state: 'captured', tone: 'wait' } });
    const [held] = await r.outbox.list();
    expect(held?.body).toMatchObject({ offline: true, latitude: 24.8607 }); // the server still decides "sent later" itself (S1.64b M3)
    r.state.offline = false;
    await r.outbox.flush(true);
    const views = await r.controller.punches();
    expect(views[0]).toMatchObject({ state: 'accepted', key: held?.key });
    expect(r.sent.filter((s) => s.path === '/api/hrm/attendance/mobile-punches').map((s) => s.headers['idempotency-key'])).toEqual([held?.key]);
    for (const spy of spies) {
      expect(spy).not.toHaveBeenCalled();
      spy.mockRestore();
    }
    expect(r.changes()).toBeGreaterThan(0);
  });

  it('MOB-41: the month comes from the server and is kept for offline viewing as the company allows; without a connection the kept copy is shown and labelled', async () => {
    const r = rig();
    await r.store.open();
    r.state.month = { month: '2026-12', cacheMonths: 2, days: [{ date: '2026-12-01', result: 'present', flags: [] }], exceptions: [], requests: [] };
    expect(await r.controller.month()).toMatchObject({ kind: 'server', value: { month: '2026-12' } });
    expect(await new MonthCache(r.store).months()).toEqual(['2026-12']);
    r.state.offline = true;
    expect(await r.controller.month('2026-12')).toMatchObject({ kind: 'cache', value: { days: [{ result: 'present' }] } });
    expect(await r.controller.month('2026-10')).toEqual({ kind: 'offline' });
    expect(await r.controller.day('2026-12-01')).toEqual({ kind: 'offline' });
  });

  it('MOB-45, R-1016: the phone listens until the accuracy the policy asks for (at most 20 m), and only to 5 m when the policy is not known', async () => {
    expect(goodEnoughM(15)).toBe(15);
    expect(goodEnoughM(50)).toBe(20);
    expect(goodEnoughM(null)).toBe(GOOD_ENOUGH_UNKNOWN_M);
    const r = rig({ notice: { ...notice(true), accuracyThresholdM: 12 } });
    await r.store.open();
    await r.controller.punch('in');
    expect(r.asked).toContain(`fix:${FIX_TIMEOUT_MS}:12`);
  });

  it('ATT-46, PRV-06 (review M2): once the server answered, the phone keeps no coordinate of the punch, only its accuracy', async () => {
    const r = rig();
    await r.store.open();
    await r.controller.punch('in');
    const stored = JSON.stringify(await r.store.all());
    expect(stored).not.toContain('24.8607');
    expect(stored).not.toContain('67.0011');
    expect((await r.store.all())[0]?.body).not.toHaveProperty('latitude');
    expect((await r.controller.punches())[0]).toMatchObject({ state: 'accepted', accuracyM: 9 });
  });

  it('ATT-43 (review M3): a notice version published after the first acceptance is shown at the next punch, and a refusal for it shows it too', async () => {
    const r = rig();
    await r.store.open();
    expect((await r.controller.punch('in')).kind).toBe('sent');
    r.state.notice = { ...notice(false), notice: { versionNo: 4, language: 'en', title: 'New', body: 'Changed' } };
    const next = await r.controller.punch('out');
    expect(next).toMatchObject({ kind: 'notice', notice: { notice: { versionNo: 4 } } });
    expect(punchBodies(r.sent)).toHaveLength(1); // no position taken or sent under a notice not accepted

    // The server refuses for a notice the phone did not know of (published between the read and the send): the notice is shown, the refused capture removed.
    const s = rig();
    await s.store.open();
    let reads = 0;
    const realLoad = s.controller.loadNotice.bind(s.controller);
    s.controller.loadNotice = async () => {
      reads += 1;
      const v = await realLoad();
      if (reads === 1) s.state.notice = { ...notice(false), notice: { versionNo: 5, language: 'en', title: 'New', body: 'Changed' } };
      return v;
    };
    const refused = await s.controller.punch('in');
    expect(refused).toMatchObject({ kind: 'notice', notice: { notice: { versionNo: 5 } } });
    expect(await s.outbox.list()).toHaveLength(0);
  });

  it('L4: a second tap on Send makes no second correction', async () => {
    const r = rig();
    await r.store.open();
    const input = { workDate: '2026-12-13', inTime: '09:00', reason: 'Forgot' };
    const [a, b] = await Promise.all([r.controller.requestCorrection(input), r.controller.requestCorrection(input)]);
    expect([a.kind, b.kind].sort()).toEqual(['busy', 'sent']);
    expect(await r.outbox.list()).toHaveLength(1);
  });

  it('ATT-56, ATT-63: a correction asks for what is missing, then is queued and sent as the regularization command', async () => {
    const r = rig();
    await r.store.open();
    expect(await r.controller.requestCorrection({ workDate: null, reason: '' })).toEqual({ kind: 'gaps', gaps: ['workDate', 'reason', 'times'] });
    r.state.offline = true;
    const queued = await r.controller.requestCorrection({ workDate: '2026-12-13', inTime: '09:00', reason: 'Forgot the phone' });
    expect(queued).toMatchObject({ kind: 'sent', item: { state: 'captured', command: 'hrm.attendance.regularization' } });
    r.state.offline = false;
    await r.outbox.flush(true);
    const [sent] = await r.outbox.list();
    expect(sent).toMatchObject({ state: 'accepted', resultRef: 'e1' });
    expect(JSON.parse(r.sent.find((s) => s.path === '/api/hrm/attendance/regularization-requests')?.body as string)).toEqual({ workDate: '2026-12-13', requestedInTime: '09:00', reason: 'Forgot the phone' });
  });
});
