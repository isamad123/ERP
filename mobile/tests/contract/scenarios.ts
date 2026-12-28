// The scenarios of the contract tests (S1.65a item 4). Each is self-contained. The baseline scenarios use only the surface of the client layer the
// previous release has (ApiClient, SyncEngine, Uploader), so the same file runs against the current client and the pinned previous release (ROA-02);
// the S1.65b scenarios (`currentOnly`) use what part b added and run with the current client until a release pins it as the previous one.
import assert from 'node:assert/strict';
import { key } from './harness.ts';
import { attendanceScenarios } from './attendance.ts';
import { leaveScenarios } from './leave.ts';
import { workScenarios } from './work.ts';
import { workspaceScenarios } from './workspace.ts';
import { engageScenarios } from './engage.ts';
import { exitScenarios } from './exit.ts';
import { profileScenarios } from './profile.ts';
import { trailScenarios } from './trails.ts';
import { taskScenarios } from './tasks.ts';
import { payScenarios } from './pay.ts';
import type { World } from './harness.ts';

const Created = [201, 202];

async function signedIn(w: World) {
  const api = w.newApi();
  await api.signIn(w.login, w.password);
  return api;
}

export const scenarios: Record<string, (w: World) => Promise<void>> = {
  // FR-HRM-MOB-20, MOB-24: sign-in registers the phone; the policy answer and a refresh follow.
  async sign_in_policy_and_refresh(w) {
    const api = w.newApi();
    const answer = await api.signIn(w.login, w.password);
    // The 1.1.0 client returned the tokens; since S1.65b the client keeps them in the token store only and reports `signedIn`.
    assert.ok(answer.signedIn === true || (answer.accessToken && answer.refreshToken), 'the sign-in completed');
    assert.ok(w.tokens.current.accessToken && w.tokens.current.refreshToken, 'tokens are handed to the token store');
    // R-1802: whose data the phone may keep is decided by the user id the token names; if the server ever put something else there, every opening would erase the phone.
    if (w.client.subjectOf) assert.equal(answer.userId, (await api.json('GET', '/api/kernel/me')).body.userId, 'the token names the signed-in user');
    const policy = await api.policy();
    assert.equal(policy.status, 200);
    assert.equal(typeof policy.body, 'object');
    const before = w.tokens.current.refreshToken;
    const renewed = await api.refresh();
    assert.notEqual(renewed.refreshToken, before, 'the refresh token rotates');
    assert.equal((await api.policy()).status, 200, 'the new token works');
    // Two refreshes at once make one call: the server rotates the token, a second use would end the session (R-645).
    const sentBefore = w.network.sent;
    const [a, b] = await Promise.all([api.refresh(), api.refresh()]);
    assert.equal(a.refreshToken, b.refreshToken);
    assert.equal(w.network.sent - sentBefore, 1);
  },

  // FR-HRM-API-03, OFF-03, OFF-16: a lost connection mid-send, then the retry with the same key: one result.
  async idempotent_command_survives_a_lost_connection(w) {
    const api = await signedIn(w);
    const k = key();
    w.network.cut();
    await assert.rejects(() => api.command('POST', '/api/test/sync/notes', { title: 'offline note' }, { idempotencyKey: k }), (e: Error) => e instanceof w.client.OfflineError);
    w.network.restore();
    const first = await api.command('POST', '/api/test/sync/notes', { title: 'offline note' }, { idempotencyKey: k });
    assert.ok(Created.includes(first.status));
    assert.equal(first.body.outcome, 'accepted');
    const again = await api.command('POST', '/api/test/sync/notes', { title: 'offline note' }, { idempotencyKey: k });
    assert.equal(again.headers['idempotent-replayed'], 'true');
    assert.equal(again.body.resultRef, first.body.resultRef, 'the same result, not a second note');
    // Lost answer: the receipt is asked for by key.
    const receipts = await api.receipts([k]);
    assert.equal(receipts.length, 1);
    assert.equal(receipts[0].resultRef, first.body.resultRef);
    // The same key with another body is refused with its stable code.
    await assert.rejects(() => api.command('POST', '/api/test/sync/notes', { title: 'different' }, { idempotencyKey: k }),
      (e: any) => e instanceof w.client.ApiError && e.status === 422 && e.code === 'errors.sync.idempotency_key_reused');
  },

  // FR-HRM-OFF-14, SYN-10: the capture time and the phone's clock go with the action; a clock change is recorded, not trusted.
  async clock_change_is_reported_with_the_action(w) {
    const api = await signedIn(w);
    w.clock.offsetMs = 2 * 60 * 60 * 1000; // the person set the phone's clock two hours ahead
    const captured = new Date(Date.now() - 60 * 1000);
    const answer = await api.command('POST', '/api/test/sync/notes', { title: 'clock' }, { idempotencyKey: key(), capturedAt: captured });
    assert.equal(answer.body.outcome, 'accepted');
    assert.ok(answer.body.deviceTime, 'the receipt names the phone clock as sent');
    assert.equal(answer.body.clockFlagged, true, 'a two hour difference is flagged');
    assert.ok(answer.headers['x-received-at'], 'the server stamps its own receipt time');
    w.clock.offsetMs = 0;
  },

  // FR-KRN-SYN-02, SYN-05, OFF-16: delta sync with a token kept across restarts of the engine; a bad token starts the entity again.
  async delta_sync_resumes_after_a_restart_and_after_a_bad_token(w) {
    const api = await signedIn(w);
    for (const title of ['one', 'two', 'three']) {
      await api.command('POST', '/api/test/sync/notes', { title }, { idempotencyKey: key() });
    }
    const held = new Map<string, any>();
    const sink = {
      async reset() { held.clear(); },
      async apply(_entity: string, rows: any[]) { for (const r of rows) held.set(r.id, r); },
    };
    const first = await new w.client.SyncEngine(api, w.kv, sink).pull('test.notes', 2);
    assert.ok(first.pages >= 1);
    assert.ok(held.size >= 3);
    assert.ok([...held.values()].every((r) => r.data && !('internal' in r.data) && r.data.body !== 'secret body'), 'undeclared and masked fields never arrive');
    // The app is killed and started again: a new engine over the same saved token pulls only what is new.
    await api.command('POST', '/api/test/sync/notes', { title: 'four' }, { idempotencyKey: key() });
    const restarted = await new w.client.SyncEngine(await signedIn(w), w.kv, sink).pull('test.notes');
    assert.equal(restarted.reset, false, 'the saved token was used, nothing started again');
    assert.ok([...held.values()].some((r) => r.data?.title === 'four'), 'the change arrived');
    assert.equal(held.size, 4, 'rows that repeat (the settle overlap) replace what is held, they are not added twice');
    // A token the server does not accept (stored by an older install) starts the entity from the beginning.
    await w.kv.set('sync.token.test.notes', 'not-a-token');
    held.set('stale', { id: 'stale' });
    const again = await new w.client.SyncEngine(api, w.kv, sink).pull('test.notes');
    assert.equal(again.reset, true);
    assert.equal(held.has('stale'), false, 'the local copy was dropped first');
    assert.ok(held.size >= 4);
  },

  // FR-KRN-SYN-07, OFF-13, OFF-16: an upload cut halfway resumes with only the missing pieces and ends with the checksum verified.
  async interrupted_upload_resumes_and_completes(w) {
    const api = await signedIn(w);
    const policy = (await api.policy()).body as any;
    const chunk: number = policy?.sync?.uploadChunkBytes ?? 65536;
    const bytes = Uint8Array.from({ length: chunk * 3 + 100 }, (_, i) => (i * 7 + (i >> 8)) % 251); // the same in every run, so the call can be frozen (S1.76a)
    bytes.set([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a], 0);
    const request = { ownerType: 'test.records', ownerId: w.recordId, fileName: 'photo.png', isSensitive: false, bytes };
    const uploader = () => new w.client.Uploader(api, w.kv, w.sha256, chunk, key);
    w.network.cutAfter(3); // open, status, one piece … then the connection is gone
    await assert.rejects(() => uploader().run('photo', request), (e: Error) => e instanceof w.client.OfflineError);
    w.network.restore();
    assert.ok(w.kv.map.has('upload.photo'), 'the upload id and key were saved before the first piece');
    const resumed = await uploader().run('photo', request);
    assert.ok(resumed.fileId, 'the file is attached');
    assert.ok(resumed.sent < 4, `only the missing pieces were sent (sent ${resumed.sent} of 4)`);
    assert.equal(w.kv.map.has('upload.photo'), false);
  },

  // FR-KRN-NTF-08: no provider ships, so the answer is the stable code the app turns into "notifications not enabled by your company".
  async push_registration_without_a_provider_is_a_stable_refusal(w) {
    const api = await signedIn(w);
    await assert.rejects(() => api.registerPushToken('fcm', 'token-' + key()),
      (e: any) => e instanceof w.client.ApiError && e.status === 400 && e.code === 'errors.ntf.push.provider_unknown');
    const ok = await api.registerPushToken('test_push', 'token-' + key());
    assert.equal(ok.status, 200);
  },

  // FR-HRM-MOB-28, OFF-11: a revoked phone is told to erase its data on the next request, confirms the wipe, and is refused afterwards.
  async revoked_phone_is_told_to_wipe_and_can_confirm(w) {
    const api = await signedIn(w);
    const refresh = w.tokens.current.refreshToken as string;
    await w.ask('revoke_device', { login: w.login });
    await assert.rejects(() => api.policy(), (e: any) => e instanceof w.client.ApiError && e.status === 401 && e.code === 'errors.iam.device.wipe_required');
    assert.equal(w.wiped, 1, 'the app was told to erase the customer data');
    await api.confirmWipe(refresh);
    await assert.rejects(() => api.policy(), (e: any) => e instanceof w.client.ApiError && e.status === 401);
  },

  // FR-HRM-MOB-08: below the minimum version the server answers 426 and names it; the app is told once.
  async minimum_version_is_reported(w) {
    const api = await signedIn(w);
    await w.ask('set_min_version', { version: '9.0.0' });
    try {
      await assert.rejects(() => api.policy(), (e: any) => e instanceof w.client.ApiError && e.status === 426 && e.code === 'errors.iam.device.update_required');
      assert.deepEqual(w.updateRequired, ['9.0.0']);
    } finally {
      await w.ask('set_min_version', { version: '' });
    }
  },

  // ---------------------------------------------------------------- S1.65b (current client only)

  // FR-HRM-MOB-01 (S1.65b item 6, R-850): the company code gives the customer's host on the control-plane host; an unknown code one fixed answer.
  async endpoint_lookup_gives_the_customer_host(w) {
    const host = await w.client.lookupTenantEndpoint(w.lookup, w.code.toUpperCase());
    assert.equal(host, w.baseHost);
    await assert.rejects(() => w.client.lookupTenantEndpoint(w.lookup, 'zz' + w.code + 'nobody'), (e: any) => e instanceof w.client.ApiError && e.status === 404 && e.code === 'errors.tenant_endpoint.not_found');
    // The host found is the one the phone then signs in to (D-02: the customer comes from the host name only).
    const api = w.newApi();
    const step = await api.signIn(w.login, w.password);
    assert.equal(step.signedIn, true);
    assert.equal(JSON.stringify(step).includes(w.tokens.current.accessToken), false, 'a sign-in step never hands a token to the screen');
  },

  // FR-HRM-MSEC-09, MOB-26 (items 7 and 9): step-up proves the password again; sign-out ends the session on the server, not only on the phone.
  async step_up_then_sign_out_ends_the_session(w) {
    const api = await signedIn(w);
    const proof = await api.stepUp({ password: w.password });
    assert.ok(Date.parse(proof.until) > Date.now(), 'the step-up holds for a while');
    await assert.rejects(() => api.stepUp({ password: w.password + 'x' }), (e: any) => e instanceof w.client.ApiError && e.status === 400);
    const kept = { ...w.tokens.current };
    await api.signOut();
    assert.equal(w.tokens.current, null, 'the phone forgot the tokens');
    w.tokens.current = kept; // a copy taken before the sign-out is worth nothing now
    await assert.rejects(() => w.newApi().policy(), (e: any) => e instanceof w.client.ApiError && e.status === 401);
    // R-1802 (review M2): behind the lock only the refresh token is kept; signing out with that alone ends the session just the same.
    w.tokens.current = null;
    const locked = await signedIn(w);
    const open = { ...w.tokens.current };
    assert.equal((await locked.policy()).status, 200);
    w.tokens.current = { ...open, accessToken: '' };
    await locked.signOut();
    w.tokens.current = open;
    await assert.rejects(() => w.newApi().policy(), (e: any) => e instanceof w.client.ApiError && e.status === 401);
  },

  // FR-HRM-MOB-25 (item 8): a new phone that waits for approval is told so by the policy until an administrator trusts it.
  async device_approval_is_reported_until_trusted(w) {
    await w.ask('new_device_approval', { on: true });
    try {
      const api = await signedIn(w);
      const waiting = w.client.readPolicy((await api.policy()).body);
      assert.equal(waiting.deviceTrust, 'pending');
      assert.equal(w.client.needsApproval(waiting), true);
      await w.ask('trust_device', { login: w.login });
      const trusted = w.client.readPolicy((await api.policy()).body);
      assert.equal(trusted.deviceTrust, 'trusted');
      assert.equal(w.client.needsApproval(trusted), false);
    } finally {
      await w.ask('new_device_approval', { on: false });
    }
  },

  // FR-HRM-MOB-28, OFF-12 (S1.99): the session had ended before the phone was removed. The next request renews it, and the answer to that refresh is the order the app obeys and confirms.
  async phone_whose_session_ended_before_its_removal_obeys_at_the_refresh(w) {
    const api = await signedIn(w);
    const refresh = w.tokens.current.refreshToken as string;
    await w.ask('end_sessions', { login: w.login });
    await w.ask('revoke_device', { login: w.login });
    await assert.rejects(() => api.refresh(), (e: any) => e instanceof w.client.ApiError && e.status === 401 && e.code === 'errors.iam.device.wipe_required');
    assert.equal(w.wiped, 1, 'the app was told to erase the customer data');
    assert.equal(await w.newApi().confirmWipeAnswer(refresh), 'confirmed');
    assert.equal(await w.newApi().confirmWipeAnswer(refresh), 'refused', 'a confirmation is accepted once');
  },

  // FR-HRM-MOB-28, OFF-12 (items 10 and 11): a revoked phone erases everything, then confirms with the ended session's token; a revoked phone is refused.
  async revoked_phone_wipes_everything_then_confirms(w) {
    const erased: string[] = [];
    let pending: string | null = null;
    const api = w.newApi({ onWipe: async () => {
      const outcome = await w.client.wipeDevice('revoked', {
        unsynced: async () => 1,
        refreshToken: async () => w.tokens.current?.refreshToken ?? null,
        eraseDatabase: async () => { erased.push('database'); },
        eraseFiles: async () => { erased.push('files'); },
        eraseKeys: async () => { erased.push('keys'); await w.tokens.clear(); },
        confirm: (token: string) => w.newApi().confirmWipeAnswer(token),
        keepPendingConfirmation: async (token: string | null) => { pending = token; },
      });
      w.wiped += outcome.confirmed ? 1 : 0;
    } });
    await api.signIn(w.login, w.password);
    const refresh = w.tokens.current.refreshToken as string;
    await w.ask('revoke_device', { login: w.login });
    await assert.rejects(() => api.policy(), (e: any) => e instanceof w.client.ApiError && e.status === 401 && e.code === 'errors.iam.device.wipe_required');
    assert.deepEqual(erased, ['database', 'files', 'keys']);
    assert.equal(w.wiped, 1, 'the server accepted the confirmation');
    assert.equal(pending, null);
    assert.equal(w.tokens.current, null);
    assert.equal(await w.newApi().confirmWipeAnswer(refresh), 'refused', 'a confirmation is accepted once');
    // The same installation cannot sign in again: a revoked registration is final (S1.61a).
    await assert.rejects(() => w.newApi().signIn(w.login, w.password), (e: any) => e instanceof w.client.ApiError && e.status >= 400 && e.status < 500);
  },
  // FR-HRM-OFF-03, OFF-05, OFF-10, OFF-16, FR-KRN-SYN-05 (S1.65c): actions captured with no connection wait in the outbox, survive a restart of the app, and one synchronisation makes the
  // offline tables from the server's manifest, pulls the data, sends the queue and records the receipts; nothing is shown as accepted before the server's receipt.
  async outbox_and_offline_store_sync_against_a_real_host(w) {
    const api = await signedIn(w);
    const { DatabaseSync } = await import('node:sqlite');
    const db = new DatabaseSync(':memory:');
    const port: any = {
      async run(sql: string, params: unknown[] = []) { db.prepare(sql).run(...(params as never[])); },
      async all(sql: string, params: unknown[] = []) { return db.prepare(sql).all(...(params as never[])) as never[]; },
      async transaction<T>(steps: (tx: unknown) => Promise<T>) { db.exec('begin'); try { const r = await steps(port); db.exec('commit'); return r; } catch (e) { db.exec('rollback'); throw e; } },
    };
    const store = new w.client.OfflineStore!(port);
    await store.open();
    const outboxOver = () => new w.client.Outbox!(api, w.client.outboxStoreOf!(store), w.clock, key);
    const before = outboxOver();
    w.network.cut();
    const titles = ['offline one ' + key(), 'offline two ' + key()];
    for (const [i, title] of titles.entries()) await before.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: { title }, capturedAt: new Date(w.clock.now().getTime() - 1000 + i) });
    const down = await before.flush(true);
    assert.equal(down.offline, true);
    assert.equal(await before.unsynced(), 2, 'both actions wait on the phone');
    assert.ok((await before.list()).every((i: { state: string }) => i.state === 'captured'), 'nothing is shown as accepted before the server answers');
    w.network.restore();
    // The app was killed and started again: a new outbox over the same database sends the same keys.
    const coordinator = new w.client.SyncCoordinator!(api, store, outboxOver(), w.clock);
    const outcome = await coordinator.sync(true);
    assert.equal(outcome.result, 'done');
    const items = await outboxOver().list();
    assert.deepEqual(items.map((i: { state: string }) => i.state), ['accepted', 'accepted']);
    assert.ok(items.every((i: { resultRef: unknown }) => i.resultRef), 'the receipt names what was made');
    assert.ok((await store.entityList()).includes('test.notes'), 'the table was made from the manifest');
    const held = (await store.read('test.notes', 500)).map((r: { data: unknown }) => (r.data as { title?: string }).title);
    for (const title of titles) assert.ok(held.includes(title), 'the pulled data holds what was sent');
    const status = await coordinator.status();
    assert.equal(status.waiting, 0);
    assert.ok(status.lastSyncedAt);
    // Another run sends nothing again (the accepted items are not queued any more).
    assert.equal((await coordinator.sync(true)).sent, 0);
  },
};

/** Scenarios that need the client layer of S1.65b or later. */
// S1.68a: the attendance scenarios (run by AttendanceContractTests against a customer set up for phone punches).
Object.assign(scenarios, attendanceScenarios);
// S1.68b: the leave scenarios (run by LeaveContractTests against a customer with an employee, a line manager and a leave type).
Object.assign(scenarios, leaveScenarios);
Object.assign(scenarios, workScenarios);
Object.assign(scenarios, workspaceScenarios); // S1.69d: the workspaces (WorkspaceContractTests)
Object.assign(scenarios, engageScenarios);
Object.assign(scenarios, exitScenarios); // S1.71c: exit, own grievances and own assets (ExitContractTests)
Object.assign(scenarios, profileScenarios);
Object.assign(scenarios, payScenarios);
// S1.70a: the field task scenarios (run by TaskContractTests against a customer with a manager, an employee, a colleague and tasks).
Object.assign(scenarios, taskScenarios);
Object.assign(scenarios, trailScenarios); // S1.81e: the work-time trail (TrailContractTests)

export const currentOnly = new Set([...Object.keys(trailScenarios), ...Object.keys(attendanceScenarios), ...Object.keys(leaveScenarios), ...Object.keys(workScenarios), ...Object.keys(profileScenarios), ...Object.keys(taskScenarios), ...Object.keys(payScenarios), ...Object.keys(engageScenarios), ...Object.keys(exitScenarios), ...Object.keys(workspaceScenarios), 'endpoint_lookup_gives_the_customer_host', 'step_up_then_sign_out_ends_the_session', 'device_approval_is_reported_until_trusted', 'revoked_phone_wipes_everything_then_confirms', 'phone_whose_session_ended_before_its_removal_obeys_at_the_refresh', 'outbox_and_offline_store_sync_against_a_real_host']);
