// The attendance scenarios of the contract tests (slice S1.68a Build item 6; R-1019), run by tests/Erp.IntegrationTests/Mobile/AttendanceContractTests.cs against a real host of a
// customer set up for phone punches. They use the app's real client layer: the attendance functions, the outbox and the offline store of S1.65c. The phone's position is the
// fixed point the test gives (the phone's fake location provider); its clock is set to the server's (a frozen test clock) at the start.
import assert from 'node:assert/strict';
import { key } from './harness.ts';
import type { World } from './harness.ts';

interface Setup {
  token: string;
  sessionId: string;
  companyId: string;
  serverNow: string;
  captureAt: string | null;
  today: string;
  yesterday: string;
  inside: { latitude: number; longitude: number };
  far: { latitude: number; longitude: number };
}

async function attendanceWorld(w: World, setup: Record<string, unknown>) {
  const s = (await w.ask('attendance_setup', setup)) as Setup;
  w.clock.offsetMs = Date.parse(s.serverNow) - Date.now();
  w.tokens.current = { accessToken: s.token, refreshToken: 'contract-no-refresh', sessionId: s.sessionId };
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
  const outbox = new w.client.Outbox!(api, w.client.outboxStoreOf!(store), w.clock, key);
  return { s, api, store, outbox, c: w.client as any };
}

const fix = (p: { latitude: number; longitude: number }) => ({ latitude: p.latitude, longitude: p.longitude, accuracyM: 8, mock: false });

/** The notice as the app handles it: fetched, shown, accepted once; then it is no longer asked. */
async function acceptNotice(c: any, api: any) {
  const notice = await c.fetchNotice(api, 'en');
  assert.equal(notice.locationEnabled, true);
  assert.equal(c.needsNotice(notice), true, 'the notice comes before the first punch with a position');
  assert.ok(notice.notice.title.length > 0 && notice.notice.body.length > 0);
  assert.equal(await c.acknowledgeNotice(api, notice, 'en'), 'acknowledged');
  const again = await c.fetchNotice(api, 'en');
  assert.equal(c.needsNotice(again), false);
  return again;
}

/** Captures a punch through the outbox, sends it, and gives the item as the server left it. */
async function punch(world: Awaited<ReturnType<typeof attendanceWorld>>, direction: string, where: { latitude: number; longitude: number } | string, options: { capturedAt?: Date; offline?: boolean } = {}) {
  const { c, outbox, s } = world;
  const item = await outbox.enqueue(c.punchRequest({ companyId: s.companyId, direction, location: typeof where === 'string' ? where : fix(where), offline: options.offline ?? false, capturedAt: options.capturedAt }));
  await outbox.flush(true);
  return (await outbox.list()).find((i: { key: string }) => i.key === item.key);
}

export const attendanceScenarios: Record<string, (w: World) => Promise<void>> = {
  // BR-ATT-B, ATT-36, MOB-46: mode A refuses a punch 400 m away with the server's distance; inside the fence it is accepted. The app never decides.
  async attendance_mode_a_refuses_far_and_accepts_inside(w) {
    const world = await attendanceWorld(w, { mode: 'A' });
    await acceptNotice(world.c, world.api);
    const far = world.c.punchView(await punch(world, 'in', world.s.far));
    assert.equal(far.state, 'rejected');
    assert.equal(far.reason, 'errors.hrm.location.outside');
    assert.equal(world.c.reasonCode(far.reason), 'outside');
    assert.ok(far.distanceM > 299 && far.distanceM < 301, `the server's distance, got ${far.distanceM}`);
    const inside = world.c.punchView(await punch(world, 'in', world.s.inside));
    assert.equal(inside.state, 'accepted');
    assert.equal(inside.result, 'inside');
    assert.equal(inside.locationChecked, true);
  },

  // ATT-36, ATT-57: mode B keeps the same far punch, flagged, routed by distance to the manager (400 m), with the distance; shown as "accepted, to be reviewed".
  async attendance_mode_b_keeps_a_far_punch_flagged_for_review(w) {
    const world = await attendanceWorld(w, { mode: 'B' });
    await acceptNotice(world.c, world.api);
    const view = world.c.punchView(await punch(world, 'in', world.s.far));
    assert.equal(view.state, 'flagged');
    assert.equal(view.tone, 'info');
    assert.equal(view.result, 'outside');
    assert.equal(view.exceptionKind, 'outside_fence');
    assert.equal(view.review, 'manager');
    assert.ok(view.distanceM > 299);
  },

  // Mode C keeps every place without a flag; a punch without a position (permission refused) is kept too, time and device only.
  async attendance_mode_c_keeps_every_place(w) {
    const world = await attendanceWorld(w, { mode: 'C' });
    await acceptNotice(world.c, world.api);
    const far = world.c.punchView(await punch(world, 'in', world.s.far));
    assert.equal(far.state, 'accepted');
    assert.equal(far.result, 'outside');
    const none = world.c.punchView(await punch(world, 'out', 'permission_denied'));
    assert.notEqual(none.state, 'rejected');
  },

  // Mode D: a punch away from the person's sites and field assignments (none here) waits for a review as field duty; inside a site it is accepted.
  async attendance_mode_d_flags_a_punch_outside_sites_and_assignments(w) {
    const world = await attendanceWorld(w, { mode: 'D' });
    await acceptNotice(world.c, world.api);
    const view = world.c.punchView(await punch(world, 'in', world.s.far));
    assert.ok(view.state === 'flagged' || view.state === 'in_review', `got ${view.state}`);
    assert.equal(view.exceptionKind, 'field_duty_outside');
    const inside = world.c.punchView(await punch(world, 'out', world.s.inside));
    assert.equal(inside.state, 'accepted');
  },

  // OFF-03, OFF-05, OFF-08: a punch captured at 08:58 with no connection stays captured on the phone; sent at 11:20 it is accepted with both times, and the day shows it.
  async attendance_offline_punch_keeps_both_times(w) {
    const world = await attendanceWorld(w, { mode: 'C', acknowledged: true, at: '11:20', capture: '08:58' });
    const captured = new Date(world.s.captureAt as string);
    w.network.cut();
    const item = await world.outbox.enqueue(world.c.punchRequest({ companyId: world.s.companyId, direction: 'in', location: fix(world.s.inside), offline: true, capturedAt: captured }));
    const down = await world.outbox.flush(true);
    assert.equal(down.offline, true);
    const waiting = world.c.punchView((await world.outbox.list())[0]);
    assert.equal(waiting.state, 'captured', 'never shown as accepted before the server answers');
    w.network.restore();
    await world.outbox.flush(true);
    const done = world.c.punchView((await world.outbox.list()).find((i: { key: string }) => i.key === item.key));
    assert.equal(done.state, 'accepted');
    assert.equal(done.capturedAt, captured.toISOString());
    assert.equal(Date.parse(done.receivedAt), Date.parse(world.s.serverNow), 'received at the server\'s 11:20');
    assert.equal(done.sentLater, true);
    const day = await world.c.fetchDay(world.api, world.s.today);
    const event = day.events.find((e: { source: string }) => e.source === 'mobile');
    assert.ok(event, 'the day lists the punch');
    assert.equal(Date.parse(event.at), captured.getTime(), 'counted at its capture time');
    assert.equal(Date.parse(event.receivedAt), Date.parse(world.s.serverNow));
  },

  // OFF-06, API-03: the same capture sent again (a lost answer) is the same punch; a second tap a moment later under a new key is matched as a duplicate and kept once.
  async attendance_replayed_and_doubled_punch_is_kept_once(w) {
    const world = await attendanceWorld(w, { mode: 'C', acknowledged: true });
    const queued = await world.outbox.enqueue(world.c.punchRequest({ companyId: world.s.companyId, direction: 'in', location: fix(world.s.inside), offline: false }));
    const sentBody = queued.body; // as sent: the phone's copy drops the coordinates once answered (review S1.68 M2)
    await world.outbox.flush(true);
    const first = (await world.outbox.list()).find((i: { key: string }) => i.key === queued.key);
    assert.equal(first.state, 'accepted');
    assert.equal(first.body.latitude, undefined, 'no coordinate is kept after the answer');
    const again = await world.api.command('POST', world.c.PUNCH_PATH, sentBody, { idempotencyKey: first.key, capturedAt: new Date(first.capturedAt) });
    assert.equal(again.headers['idempotent-replayed'], 'true');
    assert.equal(again.body.resultRef, first.resultRef, 'the same punch, not a second one');
    const doubled = world.c.punchView(await punch(world, 'in', world.s.inside));
    assert.equal(doubled.state, 'accepted');
    assert.equal(doubled.duplicate, true);
    const day = await world.c.fetchDay(world.api, world.s.today);
    assert.equal(day.events.filter((e: { duplicate: boolean }) => !e.duplicate).length, 1, 'one punch counts');
  },

  // MOB-42, ATT-63, OFF-03: a correction of a day with no punch is written without a connection, sent later as the regularization command, and the month shows it waiting.
  async attendance_correction_queued_offline_then_synced(w) {
    const world = await attendanceWorld(w, { mode: 'C', acknowledged: true });
    w.network.cut();
    const item = await world.outbox.enqueue(world.c.regularizationRequest({ workDate: world.s.yesterday, inTime: '09:00', outTime: '17:00', reason: 'Forgot my phone at home' }));
    assert.equal((await world.outbox.flush(true)).offline, true);
    w.network.restore();
    await world.outbox.flush(true);
    const sent = (await world.outbox.list()).find((i: { key: string }) => i.key === item.key);
    assert.equal(sent.state, 'accepted');
    assert.ok(sent.resultRef);
    const month = await world.c.fetchMonth(world.api, world.s.yesterday.slice(0, 7));
    const day = month.days.find((d: { date: string }) => d.date === world.s.yesterday);
    assert.ok(day.flags.includes('request_pending'));
    assert.ok(month.requests.some((r: { id: string; status: string }) => r.id === sent.resultRef && r.status === 'submitted'));
    // G25: the coming four weeks from today, each day with its plan or `none` (a client older than the function has no such call).
    if (world.c.fetchPlanned) {
      const plan = await world.c.fetchPlanned(world.api);
      assert.deepEqual([plan.of, plan.days.length, plan.days[0].date], [null, 28, world.s.today]); // their own
    }
  },

  // MUX-08 (review S1.68 M1): a correction the server refuses for a field (time out before time in) reaches the phone with that reason, not a generic one.
  async attendance_correction_field_refusal_is_readable(w) {
    const world = await attendanceWorld(w, { mode: 'C', acknowledged: true });
    await world.outbox.enqueue(world.c.regularizationRequest({ workDate: world.s.yesterday, inTime: '17:00', outTime: '09:00', reason: 'Wrong order' }));
    await world.outbox.flush(true);
    const refused = (await world.outbox.list())[0];
    assert.equal(refused.state, 'rejected');
    assert.equal(refused.reason, 'errors.hrm.attendance.request.times_order');
    assert.equal(world.c.reasonCode(refused.reason), 'times_order');
  },

  // FR-XM-26: a locked day is flagged; its correction is refused by the server and shown in plain words; a punch is still kept (HR adjusts a locked day) and the day says it is closed.
  async attendance_locked_day_refuses_a_correction(w) {
    const world = await attendanceWorld(w, { mode: 'C', acknowledged: true });
    await w.ask('lock_period');
    const month = await world.c.fetchMonth(world.api, world.s.yesterday.slice(0, 7));
    assert.ok(month.days.find((d: { date: string }) => d.date === world.s.yesterday).flags.includes('locked'));
    await world.outbox.enqueue(world.c.regularizationRequest({ workDate: world.s.yesterday, outTime: '18:00', reason: 'Left later' }));
    await world.outbox.flush(true);
    const refused = (await world.outbox.list())[0];
    assert.equal(refused.state, 'rejected');
    assert.equal(world.c.reasonCode(refused.reason), 'period_locked');
    const late = world.c.punchView(await punch(world, 'in', world.s.inside));
    assert.notEqual(late.state, 'rejected', 'a punch is kept for HR (S1.31 late event); the locked result does not change');
    assert.equal((await world.c.fetchDay(world.api, world.s.yesterday)).locked, true);
  },
};
