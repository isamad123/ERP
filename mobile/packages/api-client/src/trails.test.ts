// The client layer of the work-time trail (slice S1.81e, CR-199 Part B2; R-2262, R-2264, R-2269, R-2270; FR-HRM-ATT-72, FR-HRM-OFF-03, FR-HRM-PRV-02): what the server says is read as it is meant, a
// batch keeps the server's limits, and the refusals after which nothing may stay on the phone are told apart.
import { ApiClient, OfflineStore, Outbox, outboxStoreOf, readMyTrail, trailBatch, trailOver, trailRefused } from './index';
import type { ClientEnvironment, HeldRecord, HttpResponse } from './index';
import { sqlitePort } from '../../../tests/support/sqlPort';

const T0 = Date.parse('2026-12-28T03:00:00Z');
const point = (minute: number, session = 's1'): HeldRecord => ({ session, at: T0 + minute * 60_000, latitude: 24.86123456789, longitude: 67.01, accuracyM: 8.04, mock: false });
const gap = (minute: number, session = 's1'): HeldRecord => ({ session, at: T0 + minute * 60_000, kind: 'pause', to: T0 + (minute + 5) * 60_000 });
const answer = {
  companyId: 'c1', asOf: '2026-12-28T04:00:00Z', recorded: true, why: null, assigned: true, assignedUntil: '2027-01-31', decision: 'accepted',
  notice: { versionNo: 3, title: 'Your way', body: 'What is recorded', whoSees: { en: 'Your manager', ur: 'آپ کا مینیجر' } }, viewers: [{ role: 'line_manager', text: { en: 'Your direct manager', ur: 'مینیجر' } }],
  rules: { sampleIntervalMinutes: 5, minMovementM: 20, accuracyCeilingM: 100, maxPointsPerDay: 60, maxMinutesPerDay: 600, retentionDays: 30, batteryFloorPercent: 15, pauseAllowed: false, pausesPerDay: 2, pauseMaxMinutes: 30 },
  session: { sessionId: 's1', openedAt: '2026-12-28T03:00:00Z', mustCloseAt: '2026-12-28T12:30:00Z', thisPhone: true },
};

describe('the person\'s own page of the server', () => {
  it('R-2264, R-2270: how long a session may still run is worked out from the server\'s own time, so a wrong phone clock changes nothing', () => {
    expect(readMyTrail(answer).session).toMatchObject({ id: 's1', thisPhone: true, remainingMs: 8.5 * 3_600_000, agoMs: 3_600_000 });
    expect(readMyTrail({ ...answer, asOf: undefined }).session).toBeNull();
    expect(readMyTrail({ ...answer, session: { ...answer.session, thisPhone: undefined } }).session?.thisPhone).toBe(false);
    expect(readMyTrail({ ...answer, session: null }).session).toBeNull();
  });

  it('R-2266: a pause exists only while the rules allow it; R-1949: who sees the trail comes with the notice in both languages', () => {
    expect(readMyTrail(answer).rules).toMatchObject({ pauseMinutes: 0, pausesPerDay: 0, batteryFloor: 15 });
    expect(readMyTrail({ ...answer, rules: { ...answer.rules, pauseAllowed: true } }).rules).toMatchObject({ pauseMinutes: 30, pausesPerDay: 2 });
    expect(readMyTrail(answer).notice?.whoSees).toEqual({ en: 'Your manager', ur: 'آپ کا مینیجر' });
    expect(readMyTrail(null)).toMatchObject({ why: null, notice: null, rules: null, session: null, viewers: [], recorded: false });
  });
});

describe('batches', () => {
  it('holds one session, at most 500 points and 100 gaps, in the order they were made, and counts unreadable records', () => {
    const { request, used } = trailBatch([null, point(1), gap(2), null, point(9), point(12, 's2')]);
    expect(used).toBe(5);
    expect(request?.body).toEqual({
      sessionId: 's1',
      points: [{ at: '2026-12-28T03:01:00.000Z', latitude: 24.861235, longitude: 67.01, accuracyM: 8, mock: false }, { at: '2026-12-28T03:09:00.000Z', latitude: 24.861235, longitude: 67.01, accuracyM: 8, mock: false }],
      gaps: [{ kind: 'pause', from: '2026-12-28T03:02:00.000Z', to: '2026-12-28T03:07:00.000Z' }],
    });
    expect(trailBatch(Array.from({ length: 501 }, (_, i) => point(i))).used).toBe(500);
    expect(trailBatch(Array.from({ length: 101 }, (_, i) => gap(i))).used).toBe(100);
    expect(request?.orderGroup).toBe('trail:s1'); // batches of one session go in order; those of another do not wait for them
    expect(trailBatch([null, null])).toEqual({ request: null, used: 2 });
    expect(trailBatch([])).toEqual({ request: null, used: 0 });
  });

  it('R-2262, FR-HRM-PRV-02: no position is left in the phone\'s queue once the server has answered, accepted or refused', async () => {
    let status = 200;
    const env: ClientEnvironment = {
      transport: async (): Promise<HttpResponse> => ({
        status, headers: {}, body: new TextEncoder().encode(JSON.stringify(status === 200
          ? { key: 'k', command: 'hrm.trail.points', outcome: 'accepted', receivedAt: '2026-12-28T04:00:00Z', trail: { sessionId: 's1', stored: 1, refused: { accuracy: 1 }, open: false } }
          : { title: 'errors.hrm.trail.off', receipt: { key: 'k', command: 'hrm.trail.points', outcome: 'rejected', errorCode: 'errors.hrm.trail.off', receivedAt: '2026-12-28T04:00:00Z' } })),
      }),
      clock: { now: () => new Date(T0) }, tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
      device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' }, sha256: async () => 'x',
    };
    const store = new OfflineStore(sqlitePort());
    await store.open();
    let n = 0;
    const outbox = new Outbox(new ApiClient(env), outboxStoreOf(store), env.clock, () => `key-${++n}-0000`);
    for (status of [200, 409]) {
      await outbox.enqueue(trailBatch([point(n * 10)]).request!);
      expect(JSON.stringify(await outbox.list())).toContain('24.86');
      await outbox.flush(true);
      expect(JSON.stringify(await outbox.list())).not.toContain('24.86');
    }
    const [ok, refused] = await outbox.list();
    expect([ok?.state, trailOver(ok?.detail), refused?.state, trailRefused(refused?.reason ?? null)]).toEqual(['accepted', true, 'rejected', true]);
    // the person took their yes back: what waits goes too, and nothing of another function
    await outbox.enqueue(trailBatch([point(99)]).request!);
    await outbox.enqueue({ command: 'hrm.service.request', path: '/x', body: {} });
    await outbox.forget('hrm.trail.points');
    expect((await outbox.list()).map((i) => i.command)).toEqual(['hrm.service.request']);
  });

  it('R-2150, R-2269: which refusals mean "stop and delete"', () => {
    for (const code of ['errors.hrm.trail.off', 'errors.hrm.trail.no_consent', 'errors.hrm.trail.session_unknown', 'errors.http.404']) expect(trailRefused(code)).toBe(true);
    for (const code of [null, 'errors.sync.outside_backdating_window', 'errors.hrm.trail.batch_invalid', 'errors.tenant.not_found', 'errors.http.500']) expect(trailRefused(code)).toBe(false);
    expect([trailOver(null), trailOver({ trail: { sessionId: 's1', open: true } }), trailOver({ trail: { sessionId: 's1', open: false } })]).toEqual([false, false, true]);
  });
});
