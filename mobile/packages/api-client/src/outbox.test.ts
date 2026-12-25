import { ApiClient, Outbox, OfflineStore, backoffMs, describeSync, outboxStoreOf, plainReason, refusedWords, serviceCommand, skewSeconds, tableOf, ticketCommand } from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, OutboxItem } from './index.ts';
import { sqlitePort } from '../../../tests/support/sqlPort.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown, headers: Record<string, string> = {}): HttpResponse => ({ status, headers, body: encoder.encode(JSON.stringify(body)) });

const receipt = (key: string, outcome: string, extra: Record<string, unknown> = {}) => ({ key, command: 'test.note', outcome, receivedAt: '2026-12-14T08:00:05Z', deviceTime: '2026-12-14T08:00:00Z', ...extra });

function rig(answers: (HttpResponse | Error | ((r: HttpRequest) => HttpResponse))[]) {
  const sent: HttpRequest[] = [];
  let now = new Date('2026-12-14T08:00:00Z');
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const next = answers.shift();
      if (next === undefined) throw new Error('no answer left');
      if (next instanceof Error) throw next;
      return typeof next === 'function' ? next(request) : next;
    },
    clock: { now: () => now },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const store = new OfflineStore(sqlitePort());
  let n = 0;
  const outbox = new Outbox(new ApiClient(env), outboxStoreOf(store), env.clock, () => `key-${String(++n).padStart(4, '0')}`);
  return { outbox, store, sent, advance: (ms: number) => { now = new Date(now.getTime() + ms); } };
}

describe('outbox (FR-HRM-OFF-03, OFF-05, OFF-07, OFF-09, OFF-14)', () => {
  it('OFF-05: a captured action is never shown as accepted until the server answers; the receipt makes it accepted', async () => {
    const r = rig([json(201, receipt('key-0001', 'accepted', { resultRef: 'note-1' }))]);
    await r.store.open();
    const item = await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: { title: 'a' } });
    expect(item.state).toBe('captured');
    expect(await r.outbox.unsynced()).toBe(1);
    const result = await r.outbox.flush();
    expect(result).toMatchObject({ sent: 1, accepted: 1, offline: false });
    const [after] = await r.outbox.list();
    expect(after).toMatchObject({ state: 'accepted', resultRef: 'note-1' });
    expect(await r.outbox.unsynced()).toBe(0);
    expect(r.sent[0]?.headers['idempotency-key']).toBe('key-0001');
    expect(r.sent[0]?.headers['x-captured-at']).toBe('2026-12-14T08:00:00.000Z');
  });

  it('S1.70a R-1233: an answer that is the module\'s own body with the receipt inside settles the item from the receipt and keeps none of the body', async () => {
    const r = rig([json(200, { id: 't1', title: 'Visit the depot', instructions: 'Private text', receipt: receipt('key-0001', 'accepted', { resultRef: 't1' }) })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: {} });
    expect(await r.outbox.flush()).toMatchObject({ accepted: 1, rejected: 0 });
    const [after] = await r.outbox.list();
    expect(after).toMatchObject({ state: 'accepted', resultRef: 't1', reason: null });
    expect(JSON.stringify(after)).not.toContain('Private text');
  });

  it('S1.70b: a module answer keeps only the fields the item asked for (a task event\'s location verdict) and the position leaves the phone\'s copy', async () => {
    const r = rig([json(201, { taskId: 't1', status: 'in_progress', location: { result: 'outside', flagged: true, distanceM: 150 }, instructions: 'Private', receipt: receipt('key-0001', 'accepted') })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: { location: { status: 'ok', latitude: 24.8612, longitude: 67.0099 } }, redactOnSettle: ['location'], keepFromAnswer: ['location'] });
    await r.outbox.flush();
    const [after] = await r.outbox.list();
    expect(after?.detail).toEqual({ location: { result: 'outside', flagged: true, distanceM: 150 } });
    expect(JSON.stringify(after)).not.toContain('24.8612');
    expect(JSON.stringify(after)).not.toContain('Private');
  });

  it('S1.70b OFF-13: an item that names evidence is prepared first; the prepared body is saved and sent; offline during the upload keeps it queued with its key', async () => {
    const r = rig([json(201, receipt('key-0001', 'accepted'))]);
    await r.store.open();
    let calls = 0;
    r.outbox.setPreparer(async (item) => {
      calls += 1;
      if (calls === 1) throw new (await import('./errors.ts')).OfflineError(new Error('no network'));
      return { ...(item.body as object), signatureFileId: 'f-1' };
    });
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: { summary: 'Done' }, evidence: ['ref-1'] });
    expect(await r.outbox.flush(true)).toMatchObject({ offline: true, accepted: 0 });
    expect((await r.outbox.list())[0]).toMatchObject({ state: 'captured', reason: 'errors.client.offline' });
    expect(r.sent).toHaveLength(0);
    expect(await r.outbox.flush(true)).toMatchObject({ accepted: 1 });
    const sentBody = r.sent[0]?.body;
    expect(JSON.parse(typeof sentBody === 'string' ? sentBody : new TextDecoder().decode(sentBody))).toEqual({ summary: 'Done', signatureFileId: 'f-1' });
    expect(r.sent[0]?.headers['idempotency-key']).toBe('key-0001');
  });

  it('S1.70b: a refused upload refuses the action with the upload\'s reason, never settles it by the upload\'s own receipt', async () => {
    const r = rig([]);
    await r.store.open();
    r.outbox.setPreparer(async () => {
      const { ApiError } = await import('./errors.ts');
      throw new ApiError(400, 'errors.sync.upload.too_large', { receipt: receipt('upload-key', 'rejected', { errorCode: 'errors.sync.upload.too_large' }) });
    });
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: {}, evidence: ['ref-1'] });
    expect(await r.outbox.flush(true)).toMatchObject({ rejected: 1 });
    const [after] = await r.outbox.list();
    expect(after).toMatchObject({ state: 'rejected', reason: 'errors.sync.upload.too_large', receivedAt: null });
    expect(r.sent).toHaveLength(0);
  });

  it('S1.70b review M2: while an earlier item of a group waits after a retryable failure, no later item of that group goes; another group\'s item still does', async () => {
    const r = rig([json(503, { title: 'errors.server.unavailable' }), json(201, receipt('key-0003', 'accepted'))]);
    await r.store.open();
    const at = (s: number) => new Date(Date.parse('2026-12-14T08:00:00Z') + s * 1000);
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/a/checkpoint', body: {}, capturedAt: at(1), orderGroup: 'task:A' });
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/a/submit', body: {}, capturedAt: at(2), orderGroup: 'task:A' });
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/b/start', body: {}, capturedAt: at(3), orderGroup: 'task:B' });
    const result = await r.outbox.flush(true);
    expect(r.sent.map((q) => q.path)).toEqual(['/api/test/a/checkpoint', '/api/test/b/start']);
    expect(result).toMatchObject({ sent: 2, accepted: 1 });
    const states = Object.fromEntries((await r.outbox.list()).map((i) => [i.path, i.state]));
    expect(states).toEqual({ '/api/test/a/checkpoint': 'captured', '/api/test/a/submit': 'captured', '/api/test/b/start': 'accepted' });
    // Not due yet (backing off): the group still waits in a run that is not forced.
    expect((await r.outbox.flush(false)).sent).toBe(0);
  });

  it('OFF-03, OFF-16: a lost connection keeps the item queued with the same key, backs off, and the retry sends that key again', async () => {
    const r = rig([new Error('network'), json(201, receipt('key-0001', 'accepted'))]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    expect(await r.outbox.flush()).toMatchObject({ offline: true, accepted: 0 });
    const [waiting] = await r.outbox.list();
    expect(waiting).toMatchObject({ state: 'captured', failures: 1, reason: 'errors.client.offline' });
    expect(waiting?.nextAttemptAt).toBe('2026-12-14T08:00:30.000Z');
    expect(await r.outbox.flush()).toMatchObject({ sent: 0 }); // not yet due
    r.advance(31_000);
    expect(await r.outbox.flush()).toMatchObject({ sent: 1, accepted: 1 });
    expect(r.sent.map((s) => s.headers['idempotency-key'])).toEqual(['key-0001', 'key-0001']);
  });

  it('OFF-16: an app killed while sending finds the item as uploading and sends the same key again', async () => {
    const r = rig([json(201, receipt('key-0001', 'accepted', { replayed: true }))]);
    await r.store.open();
    const item = await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    await outboxStoreOf(r.store).put({ ...item, state: 'uploading', attempts: 1 });
    expect(await r.outbox.unsynced()).toBe(1);
    expect(await r.outbox.recover()).toBe(1);
    expect(await r.outbox.flush()).toMatchObject({ accepted: 1 });
    expect(r.sent).toHaveLength(1);
  });

  it('OFF-09: after the configured number of failures the person is told sending keeps failing', async () => {
    const r = rig([json(503, { title: 'errors.http.503' }), json(503, { title: 'errors.http.503' }), json(503, { title: 'errors.http.503' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    for (let i = 0; i < 3; i++) { await r.outbox.flush(true); }
    const [item] = await r.outbox.list();
    expect(item?.failures).toBe(3);
    expect(r.outbox.isFailing(item as OutboxItem)).toBe(true);
    const status = describeSync({ items: [item as OutboxItem], lastSyncedAt: null, online: true, locked: false, sessionEnded: false, updateRequired: false });
    expect(status.reasons).toContain('failing');
    expect(status.upToDate).toBe(false);
  });

  it('S1.76a R-1792: a next try set by a wrong clock does not hold the action back once the clock is right again', async () => {
    const day = 24 * 3_600_000;
    const r = rig([new Error('down'), json(201, receipt('key-0001', 'accepted'))]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/api/test/sync/notes', body: {} });
    r.advance(day);
    expect((await r.outbox.flush()).offline).toBe(true);
    r.advance(-day);
    expect((await r.outbox.flush()).accepted).toBe(1);
  });

  it('S1.76a R-1792: actions of one group keep the order they were made in when the clock goes back between them, and each its own capture time (review L1)', async () => {
    const r = rig(['key-0003', 'key-0001', 'key-0002', 'key-0004'].map((key) => json(201, receipt(key, 'accepted'))));
    await r.store.open();
    const first = await r.outbox.enqueue({ command: 'test.note', path: '/first', body: {}, orderGroup: 'g' });
    r.advance(-40_000);
    const second = await r.outbox.enqueue({ command: 'test.note', path: '/second', body: {}, orderGroup: 'g' });
    const other = await r.outbox.enqueue({ command: 'test.note', path: '/other', body: {} });
    expect([first.capturedAt, second.capturedAt]).toEqual(['2026-12-14T08:00:00.000Z', '2026-12-14T07:59:20.000Z']); // what the server judges and records is never moved
    const third = await r.outbox.enqueue({ command: 'test.note', path: '/third', body: {}, orderGroup: 'g' });
    expect(third.capturedAt).toBe('2026-12-14T07:59:20.000Z');
    expect(other.capturedAt).toBe('2026-12-14T07:59:20.000Z');
    expect((await r.outbox.list()).filter((i) => i.group).map((i) => i.path)).toEqual(['/first', '/second', '/third']);
    expect((await r.outbox.flush()).accepted).toBe(4);
    expect(r.sent.map((s) => [s.path, s.headers['x-captured-at']])).toEqual([
      ['/other', '2026-12-14T07:59:20.000Z'], ['/first', '2026-12-14T08:00:00.000Z'], ['/second', '2026-12-14T07:59:20.000Z'], ['/third', '2026-12-14T07:59:20.000Z']]);
  });

  it('S1.76a R-1793: a ticket\'s words leave the phone once the server has taken them, and stay while it was refused', async () => {
    const r = rig([json(201, receipt('key-0001', 'accepted')), json(422, { title: 'errors.sync.outside_backdating_window', receipt: receipt('key-0002', 'rejected', { errorCode: 'errors.sync.outside_backdating_window' }) })]);
    await r.store.open();
    for (const subject of ['taken', 'refused']) await r.outbox.enqueue(ticketCommand('c1', subject, `${subject} text`));
    await r.outbox.flush();
    const [taken, refused] = (await r.outbox.list()) as [OutboxItem, OutboxItem];
    expect(taken.body).toEqual({ categoryId: 'c1', channel: 'mobile' });
    expect(refusedWords(taken)).toEqual([]);
    expect(refused.state).toBe('rejected');
    expect(refusedWords(refused)).toEqual(['refused', 'refused text']);
  });

  it('S1.76a R-1793 (review L3): a refusal without a receipt keeps the person\'s words but never a position', async () => {
    const r = rig([json(400, { title: 'errors.http.400' }), json(400, { title: 'errors.http.400' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'hrm.attendance.mobile_punch', path: '/punch', body: { direction: 'in', latitude: 24.8, longitude: 67 }, redactOnSettle: ['latitude', 'longitude'] });
    await r.outbox.enqueue(ticketCommand('c1', 'My payslip', 'It lacks the allowance.'));
    expect((await r.outbox.flush()).rejected).toBe(2);
    const [punch, ticket] = (await r.outbox.list()) as [OutboxItem, OutboxItem];
    expect(punch).toMatchObject({ state: 'rejected', body: { direction: 'in' } });
    expect(Object.keys(punch.body as object)).toEqual(['direction']);
    expect(refusedWords(ticket)).toEqual(['My payslip', 'It lacks the allowance.']);
  });

  it('S1.76a R-1793 (review L3): the words also go when the company reviews the action, for a service request\'s note too, and after a second try that is accepted', async () => {
    const r = rig([json(202, receipt('key-0001', 'in_review')), json(422, { title: 'errors.sync.capture_in_future', receipt: receipt('key-0002', 'rejected') }), json(201, receipt('key-0003', 'accepted'))]);
    await r.store.open();
    await r.outbox.enqueue(ticketCommand('c1', 'In review', 'Words'));
    await r.outbox.enqueue(serviceCommand('letter', 'For my bank', 'en'));
    await r.outbox.flush();
    const [reviewed, refused] = (await r.outbox.list()) as [OutboxItem, OutboxItem];
    expect(reviewed).toMatchObject({ state: 'in_review' });
    expect(JSON.stringify(reviewed)).not.toContain('Words');
    expect(refusedWords(refused)).toEqual(['For my bank']);
    await r.outbox.resubmit(refused.key);
    expect((await r.outbox.flush()).accepted).toBe(1);
    const again = (await r.outbox.list()).find((i) => i.key === 'key-0003')!;
    expect(again).toMatchObject({ state: 'accepted', body: { kind: 'letter', language: 'en' } });
    expect(JSON.stringify(again)).not.toContain('For my bank');
  });

  it('S1.76a R-1792 (review L3): a second try keeps its own capture time and its place before the later actions of its group', async () => {
    const r = rig([json(422, { title: 'errors.x', receipt: receipt('key-0001', 'rejected') })]);
    await r.store.open();
    const first = await r.outbox.enqueue({ command: 'test.note', path: '/first', body: {}, orderGroup: 'g' });
    await r.outbox.flush();
    r.advance(60_000);
    await r.outbox.enqueue({ command: 'test.note', path: '/later', body: {}, orderGroup: 'g' });
    const again = await r.outbox.resubmit(first.key);
    expect(again).toMatchObject({ capturedAt: first.capturedAt, group: 'g', replacesKey: first.key });
    expect((await r.outbox.list()).map((i) => i.path)).toEqual(['/first', '/later']);
  });

  // The three ways a whole customer is shut (TenantResolution.cs); not found is a host name the server no longer knows.
  for (const [status, code] of [[403, 'errors.tenant.locked'], [403, 'errors.licence.locked'], [403, 'errors.tenant.read_only'], [404, 'errors.tenant.not_found'], [426, 'errors.iam.device.update_required'],
    [403, 'errors.iam.device.blocked'], [403, 'errors.iam.device.not_licensed']] as const) {
    it(`S1.76a R-1970, R-1977: ${code} is about the customer or the phone, not the action: it waits with its key, its place and its position, and goes once the server looks at it`, async () => {
      const shut = () => json(status, { title: code });
      const r = rig([shut(), shut(), shut(), json(201, receipt('key-0003', 'accepted'))]);
      await r.store.open();
      const body = { latitude: 24.8, direction: 'in' };
      await r.outbox.enqueue({ command: 'hrm.task.start', path: '/api/a', body, orderGroup: 't1', redactOnSettle: ['latitude'] });
      await r.outbox.enqueue({ command: 'hrm.task.submit', path: '/api/b', body: {}, orderGroup: 't1' });
      await r.outbox.enqueue({ command: 'hrm.helpdesk.ticket', path: '/api/c', body: { text: 'words' }, redactOnAccept: ['text'] });
      expect(await r.outbox.flush()).toMatchObject({ sent: 2, accepted: 0, rejected: 0, offline: false }); // the timer; the later action of the group does not overtake
      expect(await r.outbox.flush()).toMatchObject({ sent: 0 }); // it backs off like after a server failure
      const byKey = (await r.outbox.list()).map((i) => [i.key, i.state, i.failures, i.reason]).sort();
      expect(byKey).toEqual([['key-0001', 'captured', 1, code], ['key-0002', 'captured', 0, null], ['key-0003', 'captured', 1, code]]);
      expect((await r.outbox.list())[0]?.body).toEqual(body);
      expect(await r.outbox.unsynced()).toBe(3);
      r.advance(30_000);
      expect(await r.outbox.flush()).toMatchObject({ sent: 2, rejected: 0 }); // still shut for the first, open for the last: tried again by itself after the wait
      expect((await r.outbox.list())[0]).toMatchObject({ key: 'key-0001', state: 'captured', failures: 2, body });
    });
  }

  it('S1.76a R-1970: once the customer is open again everything goes in order with its own key; another refusal without a receipt stays final', async () => {
    const r = rig([json(403, { title: 'errors.tenant.read_only' }), json(201, receipt('key-0001', 'accepted')), json(201, receipt('key-0002', 'accepted')), json(403, { title: 'errors.tenant_endpoint.other' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'c', path: '/api/a', body: { latitude: 24.8 }, orderGroup: 'g', redactOnSettle: ['latitude'] });
    await r.outbox.enqueue({ command: 'c', path: '/api/b', body: {}, orderGroup: 'g' });
    await r.outbox.flush(true); // a screen
    expect(await r.outbox.flush(true)).toMatchObject({ sent: 2, accepted: 2 });
    expect(r.sent.map((s) => [s.path, s.headers['idempotency-key']])).toEqual([['/api/a', 'key-0001'], ['/api/a', 'key-0001'], ['/api/b', 'key-0002']]);
    expect(JSON.parse(r.sent[1]?.body as string)).toEqual({ latitude: 24.8 });
    expect((await r.outbox.list())[0]?.body).toEqual({}); // the position leaves the phone with the answer
    await r.outbox.enqueue({ command: 'c', path: '/api/c', body: {} });
    expect(await r.outbox.flush(true)).toMatchObject({ rejected: 1 });
  });

  it('S1.76a R-1795: a refusal is told in the function\'s own words, else the app\'s, else plainly as a refusal; never as a raw code', () => {
    const known = (k: string) => ['att.reason.clock_ahead', 'att.reason.too_old', 'tf.reason.forbidden', 'errors.own.text', 'tf.reason.generic', 'att.reason.generic'].includes(k);
    const at = (command: string, reason: string | null, state: OutboxItem['state'] = 'rejected') => plainReason({ command, reason, state }, known);
    expect(at('hrm.attendance.mobile_punch', 'errors.sync.capture_in_future')).toBe('att.reason.clock_ahead');
    expect(at('hrm.task.start', 'errors.hrm.task.actor_not_allowed')).toBe('tf.reason.forbidden');
    // what every action can be refused for has words whatever the action is
    for (const command of ['hrm.attendance.mobile_punch', 'hrm.task.start', 'hrm.helpdesk.ticket']) {
      expect(at(command, 'errors.sync.outside_backdating_window')).toBe('att.reason.too_old');
      expect(at(command, 'errors.access.forbidden')).toBe('tf.reason.forbidden');
    }
    expect(at('hrm.helpdesk.ticket', 'errors.own.text')).toBe('errors.own.text');
    expect(at('hrm.task.start', 'errors.never.heard_of')).toBe('sync.item.refused');
    expect(at('hrm.attendance.mobile_punch', 'errors.never.heard_of')).toBe('sync.item.refused');
    expect(at('hrm.helpdesk.ticket', 'errors.sync.not_recorded', 'captured')).toBe('errors.client.unexpected');
  });

  it('S1.76a R-1977: an app that is too old says so at the waiting action; a refusal about the phone that names the action\'s own function stays final', async () => {
    const r = rig([json(426, { title: 'errors.iam.device.update_required', minVersion: '9.0.0' }), json(403, { title: 'errors.iam.device.not_trusted' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'hrm.helpdesk.ticket', path: '/api/a', body: {} });
    await r.outbox.enqueue({ command: 'hrm.helpdesk.ticket', path: '/api/b', body: {} });
    expect(await r.outbox.flush(true)).toMatchObject({ sent: 2, rejected: 1 });
    const [waiting, refused] = await r.outbox.list();
    expect([waiting?.state, refused?.state]).toEqual(['captured', 'rejected']);
    expect(plainReason(waiting!, (k) => k === 'sync.reason.update_required')).toBe('sync.reason.update_required');
  });

  it('S1.76a R-1978: every way a customer can be shut has words', () => {
    const known = (k: string) => ['errors.tenant.locked', 'errors.tenant.read_only', 'errors.tenant.unavailable'].includes(k);
    const at = (reason: string) => plainReason({ command: 'hrm.attendance.mobile_punch', reason, state: 'captured' }, known);
    expect(['locked', 'read_only', 'unavailable', 'maintenance', 'not_found'].map((s) => at(`errors.tenant.${s}`))).toEqual(
      ['errors.tenant.locked', 'errors.tenant.read_only', 'errors.tenant.unavailable', 'errors.tenant.unavailable', 'errors.tenant.unavailable']);
    expect(at('errors.licence.locked')).toBe('errors.tenant.locked');
  });

  it('a 429 waits as long as the server said', async () => {
    const r = rig([json(429, { title: 'errors.api.rate_limited', retryAfterSeconds: 90 }, { 'retry-after': '90' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    await r.outbox.flush();
    expect((await r.outbox.list())[0]?.nextAttemptAt).toBe('2026-12-14T08:01:30.000Z');
  });

  it('OFF-07: a conflict is shown with the server\'s choices and "resubmit" makes a new action with a new key', async () => {
    const conflict = receipt('key-0001', 'conflict', { errorCode: 'errors.sync.conflict', conflictRule: 'server_wins', choices: ['keep_server', 'resubmit'] });
    const r = rig([json(409, { title: 'errors.sync.conflict', receipt: conflict })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: { note: 'mine' }, ifMatch: 3 });
    await r.outbox.flush();
    const [rejected] = await r.outbox.list();
    expect(rejected).toMatchObject({ state: 'rejected', reason: 'errors.sync.conflict', conflict: { rule: 'server_wins', choices: ['keep_server', 'resubmit'] } });
    const fresh = await r.outbox.resubmit('key-0001', { body: { note: 'mine, explained' }, ifMatch: 4 });
    expect(fresh).toMatchObject({ key: 'key-0002', state: 'captured', ifMatch: 4, replacesKey: 'key-0001', body: { note: 'mine, explained' } });
    expect((await r.outbox.list()).map((i) => i.key)).toEqual(['key-0002']);
  });

  it('OFF-05: a refusal with a receipt is rejected with its code; a late capture sent for review is in_review', async () => {
    const r = rig([
      json(422, { title: 'errors.sync.outside_backdating_window', receipt: receipt('key-0001', 'rejected', { errorCode: 'errors.sync.outside_backdating_window' }) }),
      json(202, receipt('key-0002', 'in_review')),
    ]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    expect(await r.outbox.flush()).toMatchObject({ rejected: 1, inReview: 1 });
    const states = (await r.outbox.list()).map((i) => [i.key, i.state, i.reason]);
    expect(states).toEqual([['key-0001', 'rejected', 'errors.sync.outside_backdating_window'], ['key-0002', 'in_review', null]]);
    expect(await r.outbox.unsynced()).toBe(0); // refused and in-review items are not "unsynced": the server has decided
  });

  it('OFF-14: the clock difference of an action is worked out from the receipt and flagged when the server flagged it', async () => {
    expect(skewSeconds({ receivedAt: '2026-12-14T08:10:00Z', deviceTime: '2026-12-14T08:00:00Z' })).toBe(600);
    expect(skewSeconds({ receivedAt: '2026-12-14T08:00:00Z', deviceTime: undefined })).toBeNull();
    const r = rig([json(201, receipt('key-0001', 'accepted', { receivedAt: '2026-12-14T08:10:00Z', clockFlagged: true }))]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    await r.outbox.flush();
    const status = describeSync({ items: await r.outbox.list(), lastSyncedAt: null, online: true, locked: false, sessionEnded: false, updateRequired: false });
    expect(status).toMatchObject({ clockFlagged: true, clockSkewSeconds: 600 });
    expect(status.reasons).toContain('clock');
  });

  it('a 401 stops the run and leaves the item queued: the session, not the action, is the problem', async () => {
    const r = rig([json(401, { title: 'errors.iam.session.ended' })]);
    await r.store.open();
    await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    await expect(r.outbox.flush()).rejects.toMatchObject({ status: 401 });
    expect((await r.outbox.list())[0]).toMatchObject({ state: 'captured', attempts: 0 });
  });

  it('only a refused or finished item can be discarded; a waiting one never silently disappears', async () => {
    const r = rig([]);
    await r.store.open();
    const item = await r.outbox.enqueue({ command: 'test.note', path: '/p', body: {} });
    expect(await r.outbox.discard(item.key)).toBe(false);
    expect(await r.outbox.list()).toHaveLength(1);
  });

  it('backoff doubles from 30 seconds to 15 minutes', () => {
    expect([1, 2, 3, 4, 5, 6, 7, 8].map((n) => backoffMs(n) / 1000)).toEqual([30, 60, 120, 240, 480, 900, 900, 900]);
  });
});

describe('offline store (FR-HRM-OFF-01, OFF-02, OFF-15, FR-KRN-SYN-05)', () => {
  const entities = [
    { entity: 'hrm.my_tasks', conflict: 'merge_fields', allowed: true, pageSize: 100 },
    { entity: 'test.notes', conflict: 'server_wins', allowed: true, pageSize: 100 },
    { entity: 'hrm.secret', conflict: 'server_wins', allowed: false, pageSize: 100 },
  ];

  it('makes one table per allowed entity from the manifest and none for a forbidden one; drops an entity the person may no longer hold', async () => {
    const store = new OfflineStore(sqlitePort());
    await store.open();
    expect(await store.ensureEntities(entities)).toEqual({ created: ['hrm.my_tasks', 'test.notes'], dropped: [] });
    expect(await store.entityList()).toEqual(['hrm.my_tasks', 'test.notes']);
    await store.apply('test.notes', [{ id: 'n1', changedAt: '2026-12-14T08:00:00Z', removed: false, data: { title: 'x' } }]);
    await store.set('sync.token.test.notes', 'tok');
    expect(await store.ensureEntities(entities.filter((e) => e.entity !== 'test.notes'))).toEqual({ created: [], dropped: ['test.notes'] });
    expect(await store.get('sync.token.test.notes')).toBeNull();
    await expect(store.read('test.notes')).rejects.toThrow();
  });

  it('SYN-05: rows may repeat; an older copy never replaces a newer one; a removed row is deleted; a reset empties the entity', async () => {
    const store = new OfflineStore(sqlitePort());
    await store.open();
    await store.ensureEntities(entities);
    await store.apply('test.notes', [{ id: 'n1', changedAt: '2026-12-14T09:00:00Z', removed: false, data: { v: 2 } }]);
    await store.apply('test.notes', [{ id: 'n1', changedAt: '2026-12-14T08:00:00Z', removed: false, data: { v: 1 } }]);
    expect((await store.read('test.notes'))[0]?.data).toEqual({ v: 2 });
    await store.apply('test.notes', [{ id: 'n2', changedAt: '2026-12-14T10:00:00Z', removed: false, data: {} }, { id: 'n1', changedAt: '2026-12-14T11:00:00Z', removed: true, data: null }]);
    expect((await store.read('test.notes')).map((r) => r.id)).toEqual(['n2']);
    await store.reset('test.notes');
    expect(await store.count('test.notes')).toBe(0);
  });

  it('OFF-15: a policy limit keeps only the newest rows', async () => {
    const store = new OfflineStore(sqlitePort());
    await store.open();
    await store.ensureEntities(entities);
    await store.apply('test.notes', [1, 2, 3, 4, 5].map((n) => ({ id: `n${n}`, changedAt: `2026-12-14T0${n}:00:00Z`, removed: false, data: {} })));
    expect(await store.limit('test.notes', 2)).toBe(3);
    expect((await store.read('test.notes')).map((r) => r.id)).toEqual(['n5', 'n4']);
  });

  it('an entity code that is not a plain code never reaches SQL', () => {
    expect(tableOf('hrm.my_tasks')).toBe('e_hrm__my_tasks');
    for (const bad of ['x; drop table kv', 'Hrm.Tasks', '', '1abc', 'a b']) expect(() => tableOf(bad)).toThrow();
  });
});
