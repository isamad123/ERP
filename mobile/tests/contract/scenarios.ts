// The scenarios of the contract tests (S1.65a item 4). Each is self-contained and uses only the baseline surface of the client layer
// (ApiClient, SyncEngine, Uploader), so the same file runs against the current client and the pinned previous release (ROA-02).
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { key } from './harness.ts';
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
    assert.ok(answer.accessToken && answer.refreshToken, 'tokens come back');
    assert.ok(w.tokens.current.accessToken, 'tokens are handed to the token store');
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
    const bytes = new Uint8Array(randomBytes(chunk * 3 + 100));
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
};
