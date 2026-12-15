import {
  ApiClient, MonthCache, Outbox, OfflineStore, dayChip, needsNotice, outboxStoreOf, punchRequest, punchView, readMonth, readNotice, reasonCode, regularizationGaps,
  regularizationRequest, shiftMonth, answerReturnedReview, readReturnedReviews,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, OutboxItem } from './index.ts';
import { sqlitePort } from '../../../tests/support/sqlPort.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const receipt = (key: string, outcome: string, extra: Record<string, unknown> = {}) => ({ key, command: 'hrm.attendance.mobile_punch', outcome, receivedAt: '2026-12-14T06:20:00Z', deviceTime: '2026-12-14T06:20:00Z', ...extra });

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
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  return { store, sent, outbox: new Outbox(new ApiClient(env), outboxStoreOf(store), env.clock, () => `key-${++n}`), api: new ApiClient(env) };
}

describe('attendance client (S1.68a; FR-HRM-MOB-40 to -47, ATT-43 to -47, OFF-05, OFF-08, OFF-14, MUX-05)', () => {
  it('MOB-43, ATT-46: a punch sends the fix at six decimals with its accuracy and the mock flag; without a fix it says why and sends no coordinate', () => {
    const withFix = punchRequest({ companyId: 'c1', direction: 'in', location: { latitude: 24.86070049, longitude: 67.00110051, accuracyM: 12.34, mock: false }, offline: false });
    expect(withFix).toMatchObject({ command: 'hrm.attendance.mobile_punch', path: '/api/hrm/attendance/mobile-punches' });
    expect(withFix.body).toEqual({ companyId: 'c1', direction: 'in', locationStatus: 'ok', latitude: 24.8607, longitude: 67.001101, accuracyM: 12.3, mockLocation: false, offline: false });
    const denied = punchRequest({ companyId: null, direction: 'out', location: 'permission_denied', offline: true, reason: '  Gate was closed ' });
    expect(denied.body).toEqual({ direction: 'out', locationStatus: 'unavailable', mockLocation: false, offline: true, reason: 'Gate was closed' });
    expect(punchRequest({ companyId: null, direction: 'in', location: 'services_disabled', offline: false }).body).toMatchObject({ locationStatus: 'services_disabled' });
    const mock = punchRequest({ companyId: null, direction: 'in', location: { latitude: 1, longitude: 2, accuracyM: 5, mock: true }, offline: false });
    expect(mock.body).toMatchObject({ mockLocation: true }); // reported, never decided here: the server routes it per policy
  });

  it('ATT-43: the notice must be accepted when location is on and the current version is not acknowledged; off means no notice and no position', () => {
    const open = readNotice({ companyId: 'c', locationEnabled: true, notice: { versionNo: 2, language: 'ur', title: 'T', body: 'B' }, acknowledged: false });
    expect(needsNotice(open)).toBe(true);
    expect(open.notice).toEqual({ versionNo: 2, language: 'ur', title: 'T', body: 'B' });
    expect(needsNotice({ ...open, acknowledged: true })).toBe(false);
    expect(needsNotice(readNotice({ locationEnabled: false, notice: null, acknowledged: false }))).toBe(false);
    expect(readNotice(null)).toEqual({ companyId: null, locationEnabled: false, notice: null, acknowledged: false, accuracyThresholdM: null });
    expect(readNotice({ locationEnabled: true, accuracyThresholdM: 15 }).accuracyThresholdM).toBe(15);
  });

  it('OFF-05, MUX-05: the punch shows queued until the receipt, then the server\'s verdict with its distance; a flag and a review are their own states', async () => {
    const r = rig([
      json(201, { ...receipt('key-1', 'accepted', { resultRef: 'e1' }), punch: { eventId: 'e1', result: 'outside', distanceM: 120.5, locationChecked: true, flagged: true, exceptionKind: 'outside_fence', review: 'supervisor' } }),
    ]);
    await r.store.open();
    const item = await r.outbox.enqueue(punchRequest({ companyId: null, direction: 'in', location: { latitude: 1, longitude: 2, accuracyM: 8, mock: false }, offline: false }));
    expect(punchView(item)).toMatchObject({ state: 'captured', tone: 'wait', result: null, receivedAt: null });
    await r.outbox.flush();
    const [done] = await r.outbox.list();
    const view = punchView(done as OutboxItem);
    expect(view).toMatchObject({ state: 'flagged', tone: 'info', result: 'outside', distanceM: 120.5, exceptionKind: 'outside_fence', review: 'supervisor', locationChecked: true, direction: 'in', accuracyM: 8 });
    // Review S1.68 M2 (ATT-46, PRV-06): the coordinates went to the server only; the phone's copy keeps the accuracy, never the position, once the server answered.
    expect(item.body).toMatchObject({ latitude: 1, longitude: 2 });
    expect(done?.body).toEqual({ direction: 'in', locationStatus: 'ok', accuracyM: 8, mockLocation: false, offline: false });
    expect(JSON.stringify(done?.detail)).not.toContain('position'); // the answer never carries a position
  });

  it('BR-ATT-B: a refusal keeps the server\'s code and distance (mode A outside), never a decision of the phone', async () => {
    const r = rig([json(400, { title: 'errors.hrm.location.outside', status: 400, result: 'outside', distanceM: 300.2, mode: 'A', receipt: receipt('key-1', 'rejected', { errorCode: 'errors.hrm.location.outside' }) })]);
    await r.store.open();
    await r.outbox.enqueue(punchRequest({ companyId: null, direction: 'in', location: { latitude: 1, longitude: 2, accuracyM: 8, mock: false }, offline: false }));
    await r.outbox.flush();
    const refusedItem = (await r.outbox.list())[0] as OutboxItem;
    const view = punchView(refusedItem);
    expect(view).toMatchObject({ state: 'rejected', tone: 'bad', reason: 'errors.hrm.location.outside', result: 'outside', distanceM: 300.2 });
    expect(refusedItem.body).not.toHaveProperty('latitude'); // a refused punch keeps no position either (review S1.68 M2)
    expect(reasonCode(view.reason)).toBe('outside');
  });

  it('OFF-08, OFF-14: a punch received hours after its capture shows both times; a clock the server flagged is reported', () => {
    const base: OutboxItem = {
      key: 'k', command: 'hrm.attendance.mobile_punch', method: 'POST', path: '/x', body: { direction: 'out' }, capturedAt: '2026-12-14T03:58:00.000Z', evidence: [], state: 'accepted', attempts: 2,
      failures: 1, nextAttemptAt: null, reason: null, conflict: null, receivedAt: '2026-12-14T06:20:00Z', clockFlagged: true, skewSeconds: 7200, resultRef: 'e', replacesKey: null,
      detail: { punch: { flagged: false, result: 'inside', locationChecked: true } },
    };
    expect(punchView(base)).toMatchObject({ state: 'accepted', sentLater: true, clockFlagged: true, skewSeconds: 7200, direction: 'out' });
    expect(punchView({ ...base, receivedAt: '2026-12-14T04:00:00Z' }).sentLater).toBe(false);
    expect(punchView({ ...base, detail: undefined }).result).toBeNull(); // an item queued by an older app
  });

  it('MOB-41: the month reads into days with chips that never call an unprocessed day absent; months step across years', () => {
    const month = readMonth({
      employmentId: 'e', companyId: 'c', month: '2026-12', today: '2026-12-14', cacheMonths: 3,
      days: [{ date: '2026-12-01', result: 'present', firstIn: '2026-12-01T04:02:00Z', shift: { code: 'S1', name: { en: 'Day', ur: 'دن' }, start: '09:00:00', end: '17:00:00' }, flags: ['request_pending'] }, { date: '2026-12-02', result: null, flags: [] }],
      exceptions: [], requests: null,
    });
    expect(month.days[0]).toMatchObject({ result: 'present', flags: ['request_pending'], shift: { code: 'S1', name: { en: 'Day', ur: 'دن' } } });
    expect(dayChip(month.days[0]!)).toEqual({ code: 'present', tone: 'ok' });
    expect(dayChip(month.days[1]!)).toEqual({ code: 'not_processed', tone: 'info' });
    expect(dayChip({ result: 'absent' }).tone).toBe('bad');
    expect(month.requests).toBeNull();
    expect(shiftMonth('2026-01', -1)).toBe('2025-12');
    expect(shiftMonth('2026-12', 1)).toBe('2027-01');
  });

  it('MOB-41: the month cache keeps only the number of months the company allows, newest first, and keeps none at 0', async () => {
    const map = new Map<string, string>();
    const kv = { get: async (k: string) => map.get(k) ?? null, set: async (k: string, v: string) => void map.set(k, v), remove: async (k: string) => void map.delete(k) };
    const cache = new MonthCache(kv);
    const view = (month: string, keep = 2) => readMonth({ month, cacheMonths: keep, days: [{ date: `${month}-01`, result: 'present', flags: [] }] });
    await cache.put(view('2026-10'));
    await cache.put(view('2026-11'));
    await cache.put(view('2026-12'));
    expect(await cache.months()).toEqual(['2026-12', '2026-11']);
    expect(await cache.get('2026-10')).toBeNull();
    expect((await cache.get('2026-11'))?.days[0]?.result).toBe('present');
    await cache.put(view('2026-12', 0));
    expect(await cache.months()).toEqual([]);
    expect([...map.keys()]).toEqual([MonthCache.indexKey]);
  });

  it('ATT-56, ATT-63: a correction is the S1.30a body under the regularization command; the form asks for what is missing', () => {
    const req = regularizationRequest({ workDate: '2026-12-13', inTime: '09:00', outTime: '02:00', outNextDay: true, reason: ' Night shift ' });
    expect(req).toMatchObject({ command: 'hrm.attendance.regularization', path: '/api/hrm/attendance/regularization-requests' });
    expect(req.body).toEqual({ workDate: '2026-12-13', requestedInTime: '09:00', requestedOutTime: '02:00', requestedOutDayOffset: 1, reason: 'Night shift' });
    expect(regularizationRequest({ workDate: null, exceptionId: 'x', reason: 'Explained' }).body).toEqual({ exceptionId: 'x', reason: 'Explained' });
    expect(regularizationGaps({ workDate: null, reason: ' ' })).toEqual(['workDate', 'reason', 'times']);
    expect(regularizationGaps({ workDate: '2026-12-13', inTime: '9:00', reason: 'r' })).toEqual(['times']);
    // Review S1.68 M1: the server needs a time for every correction, an explanation of an exception included.
    expect(regularizationGaps({ workDate: null, exceptionId: 'x', reason: 'r' })).toEqual(['times']);
    expect(regularizationGaps({ workDate: null, exceptionId: 'x', outTime: '18:00', reason: 'r' })).toEqual([]);
  });

  it('MUX-08: refusal codes map to plain-language reasons; an unknown code is never shown raw', () => {
    expect(reasonCode('errors.hrm.attendance.request.period_locked')).toBe('period_locked');
    expect(reasonCode('errors.hrm.location.mock_blocked')).toBe('mock_blocked');
    expect(reasonCode('errors.sync.outside_backdating_window')).toBe('too_old');
    expect(reasonCode('errors.hrm.attendance.request.times_required')).toBe('times_required'); // review S1.68 M1: a field refusal keeps its reason
    expect(reasonCode('errors.hrm.attendance.request.times_order')).toBe('times_order');
    expect(reasonCode('errors.data.required')).toBe('required');
    expect(reasonCode('errors.something.new')).toBe('generic');
    expect(reasonCode(null)).toBe('generic');
  });
});

describe('a returned location review (S1.68c, R-1020)', () => {
  it('keeps only the open ones the reviewer sent back, and answers with a reason and the version it saw', async () => {
    const rows = readReturnedReviews({ items: [
      { id: 'x1', workDate: '2026-12-03', kind: 'outside_fence', status: 'open', reviewStatus: 'returned', reason: 'At client', rowVersion: 4 },
      { id: 'x2', workDate: '2026-12-04', kind: 'mock_suspected', status: 'open', reviewStatus: 'running', rowVersion: 1 },
      { id: 'x3', workDate: '2026-12-05', kind: 'outside_fence', status: 'approved', reviewStatus: 'returned', rowVersion: 1 },
    ] });
    expect(rows).toEqual([{ id: 'x1', workDate: '2026-12-03', kind: 'outside_fence', reason: 'At client', rowVersion: 4 }]);
    const sent: HttpRequest[] = [];
    const env: ClientEnvironment = {
      transport: async (request) => { sent.push(request); return json(202, { id: 'x1' }); },
      clock: { now: () => new Date('2026-12-15T06:20:00Z') },
      tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
      device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
      sha256: async () => 'x',
    };
    await answerReturnedReview(new ApiClient(env), rows[0] as never, '  Was at the site ');
    expect(sent[0]?.path).toBe('/api/hrm/attendance/location-exceptions/x1/resubmit');
    expect(JSON.parse(sent[0]?.body as string)).toEqual({ reason: 'Was at the site', rowVersion: 4 });
  });
});
