// The work-time trail scenarios of the contract tests (slice S1.81e; CR-199 Part B2; docs/runbooks/mobile-api.md section 22), run by tests/Erp.IntegrationTests/Mobile/TrailContractTests.cs against a
// real host of a company that records trails. They use the app's real client layer: the person's page and answer, the punches, the batch builder, the outbox and the offline store. What the phone's
// service would hold is given by the scenario; the phone's clock is set to the server's (a test clock) and, in one scenario, two hours wrong.
import assert from 'node:assert/strict';
import { key } from './harness.ts';
import type { World } from './harness.ts';

interface Setup {
  token: string; sessionId: string; companyId: string; serverNow: string; day: string;
  otherToken: string; otherSessionId: string;
  inside: { latitude: number; longitude: number };
}

const MIN = 60_000;

async function trailWorld(w: World, setup: Record<string, unknown> = {}) {
  const s = (await w.ask('trail_setup', setup)) as Setup;
  const skewMs = Number(setup.clockWrongMs ?? 0);
  const clockTo = (now: string) => { w.clock.offsetMs = Date.parse(now) - Date.now() + skewMs; };
  clockTo(s.serverNow);
  const as = (token: string, session: string) => { w.tokens.current = { accessToken: token, refreshToken: 'contract-no-refresh', sessionId: session }; };
  as(s.token, s.sessionId);
  const api = w.newApi();
  const { DatabaseSync } = await import('node:sqlite');
  const db = new DatabaseSync(':memory:');
  const port: any = {
    async run(sql: string, params: unknown[] = []) { db.prepare(sql).run(...(params as never[])); },
    async all(sql: string, params: unknown[] = []) { return db.prepare(sql).all(...(params as never[])) as never[]; },
    async transaction<T>(steps: (tx: unknown) => Promise<T>) { db.exec('begin'); try { const r = await steps(port); db.exec('commit'); return r; } catch (e) { db.exec('rollback'); throw e; } },
  };
  const store = new w.client.OfflineStore!(port);
  await store.open();
  const c = w.client as any;
  const outbox = new c.Outbox(api, c.outboxStoreOf(store), w.clock, key);
  const send = async (request: any) => {
    const item = await outbox.enqueue(request);
    await outbox.flush(true);
    return (await outbox.list()).find((i: any) => i.key === item.key);
  };
  const punch = (direction: string) => send(c.punchRequest({ companyId: s.companyId, direction, location: { ...s.inside, accuracyM: 8, mock: false }, offline: false }));
  /** Moves the server's clock and the phone's with it. */
  const later = async (hhmm: string) => clockTo((await w.ask('trail_clock', { at: hhmm }) as { serverNow: string }).serverNow);
  /** A point as the phone's service holds it: `ago` minutes before now on the phone's own clock, `north` metres on. */
  const point = (session: string, ago: number, north: number) => ({ session, at: w.clock.now().getTime() - ago * MIN, latitude: s.inside.latitude + north / 111_320, longitude: s.inside.longitude, accuracyM: 8, mock: false });
  const gap = (session: string, kind: string, from: number, to: number) => ({ session, at: w.clock.now().getTime() - from * MIN, kind, to: w.clock.now().getTime() - to * MIN });
  const dump = () => JSON.stringify(db.prepare('select name from sqlite_master where type = \'table\'').all().map((t: any) => db.prepare(`select * from "${t.name}"`).all()));
  return { s, api, c, outbox, send, punch, later, point, gap, as, dump };
}

export const trailScenarios: Record<string, (w: World) => Promise<void>> = {
  async trail_notice_is_answered_then_a_check_in_opens_a_session_for_this_phone_only(w) {
    const { s, api, c, punch, later, as } = await trailWorld(w);
    let my = await c.fetchMyTrail(api, 'ur');
    assert.deepEqual([my.why, my.decision, my.session, my.recorded], ['not_answered', null, null, false]);
    assert.ok(my.notice.whoSees.en.length > 0 && my.notice.whoSees.ur.length > 0, 'who will see the trail comes with the notice, in both languages');
    assert.ok(my.viewers.length > 0 && my.viewers[0].en && my.viewers[0].ur);
    assert.equal((await punch('in')).state, 'accepted');
    assert.equal((await c.fetchMyTrail(api, 'en')).session, null, 'no yes, no session');
    await later('08:10');
    await punch('out');
    await assert.rejects(() => c.decideTrail(api, s.companyId, my.notice.versionNo + 1, 'en', 'accepted'), (e: any) => e.code === 'errors.hrm.trail.notice.not_current');
    await c.decideTrail(api, s.companyId, my.notice.versionNo, 'ur', 'accepted');
    assert.deepEqual([(await c.fetchMyTrail(api, 'en')).why, (await c.fetchMyTrail(api, 'en')).session], [null, null]);
    await later('08:20'); // a second punch within minutes would be a double of the first
    assert.equal((await punch('in')).state, 'accepted');
    my = await c.fetchMyTrail(api, 'en');
    assert.equal(my.session.thisPhone, true);
    assert.ok(my.session.remainingMs > 8 * 60 * MIN && my.session.agoMs < 5 * MIN);
    assert.deepEqual([my.rules.intervalMinutes, my.rules.pauseMinutes, my.rules.pausesPerDay, my.rules.batteryFloor], [5, 30, 2, 15]);
    // the person's other phone sees that a trail runs, and that it is not the one to record it; it can send nothing for it either
    as(s.otherToken, s.otherSessionId);
    assert.equal((await c.fetchMyTrail(api, 'en')).session.thisPhone, false);
  },

  async trail_points_and_gaps_reach_the_server_once_and_leave_the_phone(w) {
    const { api, s, c, send, punch, later, point, gap, dump } = await trailWorld(w, { accept: true });
    await punch('in');
    const { session } = await c.fetchMyTrail(api, 'en');
    await later('10:00');
    const held = [point(session.id, 110, 50), point(session.id, 100, 200), gap(session.id, 'pause', 90, 70), point(session.id, 60, 400), point(session.id, 58, 600)];
    const { request, used } = c.trailBatch(held);
    assert.equal(used, 5);
    const first = await send(request);
    assert.equal(first.state, 'accepted');
    assert.deepEqual([first.detail.trail.stored, first.detail.trail.refused, first.detail.trail.open], [3, { too_soon: 1 }, true]);
    // handed over a second time (the app was killed between the two): refused as doubles, stored nothing twice
    const again = await send(c.trailBatch(held).request);
    assert.deepEqual([again.detail.trail.stored, again.detail.trail.refused.duplicate], [0, 3]);
    assert.doesNotMatch(dump(), /24\.8/, 'no position is left in the phone\'s store once the server has answered');
    const day = await c.fetchMyTrailDay(api, s.companyId, s.day);
    assert.deepEqual([day.sessions.length, day.sessions[0].marks.length, day.sessions[0].gaps.map((g: any) => g.kind), day.sessions[0].closedAt], [1, 3, ['pause'], null]);
    // what is left is taken after the check-out as long as it lies inside the session, and the answer says that it is over
    await later('11:00');
    await punch('out');
    const last = await send(c.trailBatch([point(session.id, 20, 900), point(session.id, -1, 1200)]).request);
    assert.deepEqual([last.detail.trail.stored, c.trailOver(last.detail)], [1, true]);
    assert.equal((await c.fetchMyTrail(api, 'en')).session, null);
    assert.equal((await c.fetchMyTrailDay(api, s.companyId, s.day)).sessions[0].closeReason, 'check_out');
  },

  async trail_batch_queued_offline_by_a_phone_with_a_wrong_clock_is_judged_by_the_real_times(w) {
    const { api, s, c, outbox, punch, later, point } = await trailWorld(w, { accept: true, clockWrongMs: 120 * MIN });
    await punch('in');
    const { session } = await c.fetchMyTrail(api, 'en');
    assert.ok(session.remainingMs > 8 * 60 * MIN && session.remainingMs < 10 * 60 * MIN, 'the latest end is reckoned from the server\'s time');
    await later('09:30');
    await outbox.enqueue(c.trailBatch([point(session.id, 60, 100), point(session.id, 30, 300)]).request); // no connection now
    await later('15:00');
    await outbox.flush(true);
    const [item] = (await outbox.list()).filter((i: any) => i.command === c.TRAIL_COMMAND);
    assert.deepEqual([item.state, item.detail.trail.stored], ['accepted', 2]);
    const { marks } = (await c.fetchMyTrailDay(api, s.companyId, s.day)).sessions[0];
    assert.deepEqual(marks.map((m: any) => m.at.slice(11, 16)), ['03:30', '04:00']); // 08:30 and 09:00 in the company, not two hours later
  },

  // Why the phone keeps to a check-out the server never took (R-2275, review M4 and M5): the session stays open, is hidden while a new notice waits, and comes back with the answer.
  async trail_late_check_out_is_refused_and_a_hidden_session_comes_back(w) {
    const { api, s, c, outbox, punch, later } = await trailWorld(w, { accept: true });
    await punch('in');
    const { session } = await c.fetchMyTrail(api, 'en');
    await w.ask('trail_no_offline_time');
    await later('09:00');
    await outbox.enqueue(c.punchRequest({ companyId: s.companyId, direction: 'out', location: { ...s.inside, accuracyM: 8, mock: false }, offline: true })); // no connection now
    await later('09:30');
    await outbox.flush(true);
    const out = (await outbox.list()).pop();
    assert.deepEqual([out.state, out.reason], ['rejected', 'errors.sync.online_only']);
    assert.equal((await c.fetchMyTrail(api, 'en')).session.id, session.id);
    await w.ask('trail_new_notice');
    const hidden = await c.fetchMyTrail(api, 'en');
    assert.deepEqual([hidden.why, hidden.session], ['not_answered', null]);
    await c.decideTrail(api, s.companyId, hidden.notice.versionNo, 'en', 'accepted');
    const back = await c.fetchMyTrail(api, 'en');
    assert.deepEqual([back.why, back.session.id, back.session.thisPhone], [null, session.id, true]);
  },

  async trail_taken_back_or_switched_off_refuses_what_the_phone_still_holds(w) {
    const { api, s, c, send, punch, later, point } = await trailWorld(w, { accept: true });
    await punch('in');
    const { session, notice } = await c.fetchMyTrail(api, 'en');
    await later('09:00');
    await c.decideTrail(api, s.companyId, notice.versionNo, 'en', 'withdrawn');
    const refused = await send(c.trailBatch([point(session.id, 30, 100)]).request);
    assert.deepEqual([refused.state, refused.reason, c.trailRefused(refused.reason)], ['rejected', 'errors.hrm.trail.no_consent', true]);
    assert.deepEqual([(await c.fetchMyTrail(api, 'en')).why, (await c.fetchMyTrail(api, 'en')).session], ['withdrawn', null]);
    await assert.rejects(() => c.decideTrail(api, s.companyId, notice.versionNo, 'en', 'withdrawn'), (e: any) => e.status === 409);
    await c.decideTrail(api, s.companyId, notice.versionNo, 'en', 'accepted');
    await w.ask('trail_switch_off');
    const off = await send(c.trailBatch([point(session.id, 40, 100)]).request);
    assert.deepEqual([off.reason, c.trailRefused(off.reason), (await c.fetchMyTrail(api, 'en')).why], ['errors.hrm.trail.off', true, 'off']);
    const unknown = await send(c.trailBatch([point('01900000-0000-7000-8000-000000000000', 40, 100)]).request);
    assert.deepEqual([unknown.reason, c.trailRefused(unknown.reason)], ['errors.hrm.trail.session_unknown', true]);
    await w.ask('trail_licence', { on: false });
    try {
      await assert.rejects(() => c.fetchMyTrail(api, 'en'), (e: any) => e.status === 404 && !c.notJudged(e));
      const gone = await send(c.trailBatch([point(session.id, 40, 100)]).request);
      assert.deepEqual([gone.state, c.trailRefused(gone.reason)], ['rejected', true]);
    } finally {
      await w.ask('trail_licence', { on: true });
    }
  },
};
