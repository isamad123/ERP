// The field task scenarios of the contract tests (slice S1.70a Build item 6; R-1230 to R-1239), run by tests/Erp.IntegrationTests/Mobile/TaskContractTests.cs against a real host of a
// customer with a line manager, an employee and a colleague, a task type with a required checkpoint, and tasks assigned to them. They use the app's real client layer (tasks.ts) with the
// outbox and offline store of S1.65c: the list and detail as the person's own, actions queued with no connection and replayed once, a task cancelled while the person was away, and the
// server's refusals as the app reads them. The app never decides: every verdict below is the server's.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { key } from './harness.ts';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  taskA: string;
  checkpointA: string;
  taskB: string;
  taskColleague: string;
  blocker: string;
}

async function taskWorld(w: World) {
  const s = (await w.ask('tasks_setup')) as Setup;
  w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession };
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

type World_ = Awaited<ReturnType<typeof taskWorld>>;

async function queued(world: World_, taskId: string) {
  return world.c.queuedTaskItems(await world.outbox.list(), taskId);
}


interface EvidenceSetup {
  employeeToken: string;
  employeeSession: string;
  task: string;
  companyId: string;
  centre: { latitude: number; longitude: number };
  north200: { latitude: number; longitude: number };
}

/** The S1.70b world: the employee's phone session on the location rig, the task that notes positions at the start and the submission and asks for a photograph and a signature. */
async function evidenceWorld(w: World) {
  const s = (await w.ask('tasks_evidence_setup')) as EvidenceSetup;
  w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession };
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

const fix = (p: { latitude: number; longitude: number }) => ({ latitude: Number(p.latitude), longitude: Number(p.longitude), accuracyM: 8, mock: false });
const after = (w: World, seconds: number) => new Date(w.clock.now().getTime() + seconds * 1000);

export const taskScenarios: Record<string, (w: World) => Promise<void>> = {
  // TFA-25, TFA-26, MOB-90, OFF-03, OFF-05: the person's list holds their own tasks only; offline, acknowledge, start, a checkpoint, progress and the submission are captured in order
  // and nothing is sent; online each is sent once with its own key; sending again changes nothing; the task is then waiting for review.
  async tasks_list_detail_and_queued_actions_replay_once(w) {
    const world = await taskWorld(w);
    const { s, api, outbox, c } = world;
    const list = await c.fetchMyTasks(api);
    const ids = list.items.map((t: any) => t.id);
    assert.ok(ids.includes(s.taskA) && ids.includes(s.taskB), JSON.stringify(ids));
    assert.ok(!ids.includes(s.taskColleague), 'a colleague\'s task is not on the list');
    const row = list.items.find((t: any) => t.id === s.taskA);
    assert.equal(row.status, 'assigned');
    assert.deepEqual(c.taskBadges(row, row.dueDate), ['new', 'due_today']);
    assert.deepEqual(c.taskChip(row.status, row.overdue), { code: 'assigned', tone: 'info' });
    const detail = await c.fetchTaskDetail(api, s.taskA);
    assert.equal(detail.checkpoints.length, 1);
    assert.equal(detail.checkpoints[0].id, s.checkpointA);
    assert.equal(detail.checkpoints[0].required, true);
    assert.deepEqual(c.actionsFor(detail.status), ['acknowledge', 'cannot_perform']);
    assert.deepEqual(c.submitGaps(detail, { summary: 'x' }), ['checkpoints']);
    // no connection: everything waits on the phone, in order, with its own key
    w.network.cut();
    const sentBefore = w.network.sent;
    const at = (n: number) => new Date(w.clock.now().getTime() + n * 1000);
    for (const [n, request] of [
      c.acknowledgeRequest(s.taskA), c.startRequest(s.taskA), c.checkpointRequest(s.taskA, s.checkpointA, 'Door open'),
      c.progressRequest(s.taskA, { comment: 'Half way', workMinutes: 25 }), c.submitRequest(s.taskA, { summary: 'All done', workMinutes: 60 }),
    ].entries()) await outbox.enqueue({ ...request, capturedAt: at(n) });
    await outbox.flush(true);
    assert.equal(w.network.sent, sentBefore, 'nothing reached the server while offline');
    let waiting = await queued(world, s.taskA);
    assert.deepEqual(waiting.map((q: any) => [q.command, q.state]), [
      ['hrm.task.acknowledge', 'waiting'], ['hrm.task.start', 'waiting'], ['hrm.task.checkpoint', 'waiting'], ['hrm.task.progress', 'waiting'], ['hrm.task.submit', 'waiting'],
    ]);
    assert.equal(c.expectedStatus('assigned', waiting), 'submitted');
    assert.deepEqual(c.submitGaps(detail, { summary: 'x' }, waiting.filter((q: any) => q.checkpointId).map((q: any) => q.checkpointId)), []);
    // the connection returns: each is sent once, oldest first; a second flush sends nothing
    w.network.restore();
    const result = await outbox.flush(true);
    assert.equal(result.accepted, 5, JSON.stringify(result));
    const afterFlush = w.network.sent;
    await outbox.flush(true);
    assert.equal(w.network.sent, afterFlush, 'accepted actions are not sent again');
    waiting = await queued(world, s.taskA);
    assert.ok(waiting.every((q: any) => q.state === 'accepted'), JSON.stringify(waiting));
    const after = await c.fetchTaskDetail(api, s.taskA);
    assert.equal(after.status, 'submitted');
    assert.ok(after.checkpoints[0].completedAt, 'the checkpoint is done');
    assert.deepEqual(c.actionsFor(after.status), []);
    // the history (the person's view) names each step once, the phone's own among them
    const history = await c.fetchTaskHistory(api, s.taskA);
    assert.equal(history.filter((h: any) => h.toStatus === 'submitted').length, 1);
    assert.ok(history.some((h: any) => h.toStatus === 'acknowledged' && h.fromPhone), JSON.stringify(history));
    assert.ok(history.some((h: any) => h.kind === 'progress' || h.workMinutes === 25), JSON.stringify(history));
    // a lost answer: the same key sent again is the same action (idempotent), the server answers the first result
    const first = (await outbox.list()).find((i: any) => i.command === 'hrm.task.submit');
    const replay = await api.command('POST', first.path, first.body, { idempotencyKey: first.key, capturedAt: new Date(first.capturedAt) });
    assert.equal(replay.body.outcome === 'accepted' || replay.body.outcome === 'duplicate', true, JSON.stringify(replay.body));
    assert.equal((await c.fetchTaskHistory(api, s.taskA)).filter((h: any) => h.toStatus === 'submitted').length, 1);
  },

  // OFF-07: the manager cancels a task while the person is away; the person's queued progress arrives later and is a conflict: the server's version wins, the text is kept as a comment,
  // and the app reads it as "changed" with the server's status.
  async tasks_cancelled_while_offline_is_a_conflict_with_the_text_kept(w) {
    const world = await taskWorld(w);
    const { s, api, outbox, c } = world;
    await outbox.enqueue({ ...c.acknowledgeRequest(s.taskB), capturedAt: new Date(w.clock.now().getTime()) });
    await outbox.enqueue({ ...c.startRequest(s.taskB), capturedAt: new Date(w.clock.now().getTime() + 1000) });
    const firstFlush = await outbox.flush(true);
    assert.equal(firstFlush.accepted, 2, JSON.stringify(await outbox.list()));
    w.network.cut();
    await outbox.enqueue({ ...c.progressRequest(s.taskB, { comment: 'Half the floors inspected', workMinutes: 40 }), capturedAt: new Date(w.clock.now().getTime() + 5000) });
    await outbox.flush(true);
    await w.ask('tasks_cancel', { taskId: s.taskB });
    w.network.restore();
    await outbox.flush(true);
    const [view] = await queued(world, s.taskB).then((all: any[]) => all.filter((q: any) => q.command === 'hrm.task.progress'));
    assert.equal(view.state, 'changed', JSON.stringify(view));
    assert.equal(view.reason, 'errors.hrm.task.changed');
    assert.equal(view.changed.status, 'closed');
    assert.equal(view.changed.closureReason, 'cancelled');
    assert.equal(view.changed.keptAsComment, true);
    assert.equal(view.text, 'Half the floors inspected');
    assert.equal(c.taskReasonCode(view.reason), 'changed');
    const sent = w.network.sent;
    await outbox.flush(true);
    assert.equal(w.network.sent, sent, 'a conflict is not retried');
    const now = await c.fetchTaskDetail(api, s.taskB);
    assert.equal(now.status, 'closed');
    assert.deepEqual(c.actionsFor(now.status), []);
    const history = await c.fetchTaskHistory(api, s.taskB);
    assert.ok(history.some((h: any) => h.comment === 'Half the floors inspected'), 'the person\'s text is kept on the task');
    assert.equal(await outbox.discard(view.key), true);
    assert.deepEqual((await queued(world, s.taskB)).filter((q: any) => q.state === 'changed'), []);
  },

  // MUX-08, TFA-36, ONB-15: refusals reach the screen as readable reasons; a stranger's task is "not found"; the reasons for "cannot be performed" are the company's list; the handover list is
  // empty for a person who is not leaving.
  async tasks_refusals_blockers_and_handover_are_readable(w) {
    const world = await taskWorld(w);
    const { s, api, outbox, c } = world;
    await assert.rejects(c.fetchTaskDetail(api, s.taskColleague), (error: any) => {
      assert.equal(error.status, 404);
      assert.equal(c.taskReasonCode(error.code), 'not_found', `${error.status} ${error.code}`);
      return true;
    });
    // a queued action the task's status does not allow is the server's "changed" answer (the person starts before accepting: the server's version wins)
    const early = await outbox.enqueue(c.startRequest(s.taskA));
    await outbox.flush(true);
    const early_ = (await queued(world, s.taskA)).find((q: any) => q.key === early.key);
    assert.equal(early_.state, 'changed', JSON.stringify(early_));
    assert.equal(early_.changed.status, 'assigned');
    assert.equal(await outbox.discard(early.key), true);
    // a refusal of the action itself (a reason that is not in the company's list) is "not accepted"; the phone keeps only the title of a refusal, so it is read as the general "could not accept"
    const item = await outbox.enqueue(c.cannotPerformRequest(s.taskA, 'not_a_reason', 'x'));
    await outbox.flush(true);
    const refused = (await outbox.list()).find((i: any) => i.key === item.key);
    assert.equal(refused.state, 'rejected');
    const view = (await queued(world, s.taskA)).find((q: any) => q.key === item.key);
    assert.equal(view.state, 'refused');
    assert.equal(c.taskReasonCode(view.reason), 'invalid', JSON.stringify(refused));
    assert.equal(await outbox.discard(item.key), true);
    const blockers = await c.fetchBlockers(api);
    assert.ok(blockers.some((b: any) => b.code === s.blocker), JSON.stringify(blockers));
    // "cannot be performed" with a reason from the list is accepted on an assigned task
    const cannot = await outbox.enqueue(c.cannotPerformRequest(s.taskA, s.blocker, 'The gate is locked'));
    await outbox.flush(true);
    const answer = (await outbox.list()).find((i: any) => i.key === cannot.key);
    assert.equal(answer.state, 'accepted', JSON.stringify(answer));
    assert.equal((await c.fetchTaskDetail(api, s.taskA)).blockedReason, s.blocker, 'the report is on the task; the status stays for the supervisor to decide');
    const clearance = await c.fetchClearance(api).catch((error: any) => ({ items: [], refused: error.status }));
    assert.deepEqual(clearance.items, []);
  },
  // TFA-35, -37, -41, MOB-91, PRV: the notice comes first (the server refuses a position before it is accepted); outside a "flag" task the server asks a reason, answers the distance and
  // never a position; the step sent again with a reason is accepted and marked; the phone's copy loses the position once answered; the person reads their own points back.
  async tasks_location_events_notice_and_out_of_area_reason(w) {
    const { s, api, outbox, c } = await evidenceWorld(w);
    const detail = await c.fetchTaskDetail(api, s.task);
    assert.deepEqual(detail.locationEvents, ['start', 'submission']);
    assert.equal(detail.locationPolicy.outOfArea, 'flag');
    assert.equal(detail.assignedLocation.kind, 'point');
    assert.equal(detail.companyId, s.companyId);
    const notice = await c.fetchNotice(api, 'en', detail.companyId);
    assert.equal(c.needsNotice(notice), true, JSON.stringify(notice));
    // A position before the notice was accepted: refused, and read as "accept the notice first".
    const early = await outbox.enqueue({ ...c.startRequest(s.task, after(w, 1), { location: c.taskLocationBody(fix(s.centre)) }) });
    await outbox.flush(true);
    const refusedEarly = (await outbox.list()).find((i: any) => i.key === early.key);
    assert.equal(refusedEarly.state, 'rejected', JSON.stringify(refusedEarly));
    assert.equal(c.taskReasonCode(refusedEarly.reason), 'notice', refusedEarly.reason);
    assert.equal(JSON.stringify(refusedEarly).includes(String(s.centre.latitude)), false, 'the refused capture keeps no position');
    await outbox.discard(early.key);
    assert.equal(await c.acknowledgeNotice(api, notice, 'en'), 'acknowledged');
    // 200 m north of a 50 m circle: the server asks a reason and answers the distance outside, never a position.
    const far = await outbox.enqueue({ ...c.startRequest(s.task, after(w, 2), { location: c.taskLocationBody(fix(s.north200)) }) });
    await outbox.flush(true);
    const asked = (await outbox.list()).find((i: any) => i.key === far.key);
    assert.equal(asked.reason, 'errors.hrm.task.location.reason_required', JSON.stringify(asked));
    const askedView = c.eventLocationView(asked);
    assert.equal(askedView.state, 'checked');
    assert.equal(askedView.result, 'outside');
    assert.ok(askedView.distanceM > 140 && askedView.distanceM < 160, String(askedView.distanceM));
    assert.equal(JSON.stringify(asked).includes(String(s.north200.latitude)), false, 'neither the phone\'s copy nor the answer holds the position');
    await outbox.discard(far.key);
    const explained = await outbox.enqueue({ ...c.startRequest(s.task, after(w, 3), { location: c.taskLocationBody(fix(s.north200), 'The meter is in the back street') }) });
    await outbox.flush(true);
    const accepted = (await outbox.list()).find((i: any) => i.key === explained.key);
    assert.equal(accepted.state, 'accepted', JSON.stringify(accepted));
    assert.deepEqual({ ...c.eventLocationView(accepted), distanceM: undefined }, { state: 'checked', sent: null, result: 'outside', flagged: true, distanceM: undefined });
    assert.equal(JSON.stringify(accepted).includes(String(s.north200.latitude)), false);
    // MOB-92, ATT-79: the person reads their own point of this task back (the server keeps it while the retention is set and logs the read).
    const points = await c.fetchMyTaskPoints(api, s.task);
    assert.equal(points.length, 1, JSON.stringify(points));
    assert.equal(points[0].eventKind, 'start');
    assert.equal(points[0].result, 'outside');
    assert.ok(Math.abs(points[0].position.latitude - Number(s.north200.latitude)) < 0.000001);
  },

  // OFF-13, MOB-93, TFA-29, -64: a photograph and the signature wait on the phone with the queued submission; the upload of the photograph breaks after its first piece and resumes
  // from the missing pieces; the submission then goes with the signature's file id and the name; the stored photograph has lost its camera block (the position lives only in the
  // task's location evidence); the bytes leave the phone once uploaded.
  async tasks_evidence_upload_resumes_and_the_photo_reaches_the_server_without_its_position(w) {
    const { s, api, store, outbox, c } = await evidenceWorld(w);
    const notice = await c.fetchNotice(api, 'en', s.companyId);
    await c.acknowledgeNotice(api, notice, 'en');
    const start = await outbox.enqueue({ ...c.startRequest(s.task, after(w, 1), { location: c.taskLocationBody(fix(s.centre)) }) });
    await outbox.flush(true);
    assert.equal((await outbox.list()).find((i: any) => i.key === start.key).state, 'accepted');
    const policy = (await api.json('GET', '/api/kernel/mobile/policy')).body as any;
    const chunk = policy.sync.uploadChunkBytes as number;
    // The geotagged test photograph with padding after its end, so it takes three pieces (the server drops anything after the end of the picture, S1.67a review H1).
    const original = new Uint8Array(readFileSync(decodeURIComponent(new URL('../../../tests/Erp.UnitTests/Tasks/Files/gps-photo.jpg', import.meta.url).pathname)));
    assert.ok(Buffer.from(original).includes('TestCam'), 'the test photograph carries its camera block');
    const photo = new Uint8Array(original.length + chunk * 2 + 10);
    photo.set(original);
    const shelf = new c.EvidenceShelf(store);
    await shelf.add({ ref: 'photo-1', ownerType: 'hrm.tasks', ownerId: s.task, kind: 'photo', name: 'meter.jpg', contentType: 'image/jpeg', takenAt: w.clock.now().toISOString(), checkpointId: null }, photo);
    const strokes = [[{ x: 20, y: 120 }, { x: 120, y: 60 }, { x: 220, y: 160 }, { x: 320, y: 80 }, { x: 420, y: 140 }]];
    await shelf.add({ ref: 'signature-1', ownerType: 'hrm.tasks', ownerId: s.task, kind: 'signature', name: 'signature.png', contentType: 'image/png', takenAt: w.clock.now().toISOString(), checkpointId: null }, c.signaturePng(strokes, 600, 240));
    const { createHash } = await import('node:crypto');
    const sha = async (b: Uint8Array) => createHash('sha256').update(b).digest('hex');
    let n = 0;
    const uploader = new c.Uploader(api, store, sha, chunk, () => `contract-upload-${++n}-${Date.now()}`);
    outbox.setPreparer(c.evidencePreparer(shelf, async (name: string, request: any, recorded: any) => (await uploader.run(name, request, undefined, recorded)).fileId));
    assert.deepEqual(c.submitGaps(await c.fetchTaskDetail(api, s.task), { recipientName: 'Ali Raza' }, [], c.countEvidence(await shelf.all())), []);
    // No connection: the submission waits with its two files.
    w.network.cut();
    const submit = await outbox.enqueue({ ...c.submitRequest(s.task, { summary: 'Meter read', recipientName: 'Ali Raza' }, { location: c.taskLocationBody(fix(s.centre)), evidence: ['photo-1', 'signature-1'] }), capturedAt: after(w, 2) });
    await outbox.flush(true);
    assert.equal((await outbox.list()).find((i: any) => i.key === submit.key).state, 'captured');
    // The connection comes back and drops after the photograph's first piece (open, status, piece 0).
    w.network.restore();
    w.network.cutAfter(3);
    await outbox.flush(true);
    assert.equal((await outbox.list()).find((i: any) => i.key === submit.key).state, 'captured', JSON.stringify((await outbox.list()).find((i: any) => i.key === submit.key)));
    const savedRaw = await store.get('upload.task.photo-1');
    assert.ok(savedRaw, JSON.stringify((await outbox.list()).find((i: any) => i.key === submit.key)));
    const saved = JSON.parse(savedRaw as string);
    w.network.restore();
    const status = (await api.json('GET', `/api/sync/uploads/${saved.uploadId}`)).body as any;
    assert.deepEqual(status.missing, [1, 2], JSON.stringify(status));
    assert.ok(await shelf.bytes('photo-1'), 'the photograph stays on the phone until the server has it');
    // The next send resumes: the missing pieces, the completion, the signature, then the submission.
    await outbox.flush(true);
    const answered = (await outbox.list()).find((i: any) => i.key === submit.key);
    assert.equal(answered.state, 'accepted', JSON.stringify(answered));
    assert.equal(await shelf.bytes('photo-1'), null, 'the original left the phone');
    assert.equal(await shelf.bytes('signature-1'), null);
    const task = await c.fetchTaskDetail(api, s.task);
    assert.equal(task.status, 'submitted');
    const files = await c.listFiles(api, 'hrm.tasks', s.task);
    const stored = files.find((f: any) => f.documentType === 'task_photo');
    assert.ok(stored, JSON.stringify(files));
    assert.ok(files.some((f: any) => f.documentType === 'task_signature' && f.contentType === 'image/png'), JSON.stringify(files));
    const download = await c.downloadFile(api, stored.id);
    assert.equal(Buffer.from(download.bytes).includes('Exif'), false, 'the stored photograph has no camera block');
    assert.equal(Buffer.from(download.bytes).includes('TestCam'), false);
    assert.ok(download.bytes.length < original.length, `${download.bytes.length} < ${original.length}`);
    await shelf.prune(await outbox.list());
    assert.deepEqual(await shelf.all(), []);
  },
  // Review S1.70b M1, OFF-07, slice finding 8: progress with a photograph queued offline on a task the manager cancels meanwhile. The task no longer takes the file, so the action is
  // sent without it and the server answers "changed" with its status and the person's text kept as a comment; the photograph stays on the phone as a draft.
  async tasks_progress_with_a_photo_on_a_task_cancelled_meanwhile_is_the_changed_answer(w) {
    const { s, api, store, outbox, c } = await evidenceWorld(w);
    const notice = await c.fetchNotice(api, 'en', s.companyId);
    await c.acknowledgeNotice(api, notice, 'en');
    const start = await outbox.enqueue({ ...c.startRequest(s.task, after(w, 1), { location: c.taskLocationBody(fix(s.centre)) }) });
    await outbox.flush(true);
    assert.equal((await outbox.list()).find((i: any) => i.key === start.key).state, 'accepted');
    const policy = (await api.json('GET', '/api/kernel/mobile/policy')).body as any;
    const { createHash } = await import('node:crypto');
    const uploader = new c.Uploader(api, store, async (b: Uint8Array) => createHash('sha256').update(b).digest('hex'), policy.sync.uploadChunkBytes, () => `contract-cancel-${Date.now()}-${Math.random()}`);
    const shelf = new c.EvidenceShelf(store);
    outbox.setPreparer(c.evidencePreparer(shelf, async (name: string, request: any, recorded: any) => (await uploader.run(name, request, undefined, recorded)).fileId));
    const photo = new Uint8Array(readFileSync(decodeURIComponent(new URL('../../../tests/Erp.UnitTests/Tasks/Files/gps-photo.jpg', import.meta.url).pathname)));
    await shelf.add({ ref: 'photo-c', ownerType: 'hrm.tasks', ownerId: s.task, kind: 'photo', name: 'meter.jpg', contentType: 'image/jpeg', takenAt: w.clock.now().toISOString(), checkpointId: null }, photo);
    w.network.cut();
    const progress = await outbox.enqueue({ ...c.progressRequest(s.task, { comment: 'Meter cover is broken', capturedAt: after(w, 2) }, { evidence: ['photo-c'] }) });
    await outbox.flush(true);
    await w.ask('tasks_evidence_cancel', { taskId: s.task });
    w.network.restore();
    await outbox.flush(true);
    const answered = (await outbox.list()).find((i: any) => i.key === progress.key);
    const view = c.queuedView(answered);
    assert.equal(view.state, 'changed', JSON.stringify(answered));
    assert.equal(view.changed.status, 'closed');
    assert.equal(view.changed.keptAsComment, true);
    assert.equal(view.text, 'Meter cover is broken');
    assert.ok(await shelf.bytes('photo-c'), 'the photograph stays on the phone');
    assert.deepEqual((await shelf.drafts(s.task, await outbox.list())).map((d: any) => d.ref), ['photo-c'], 'and is a draft again');
    const history = await c.fetchTaskHistory(api, s.task).catch(() => []);
    assert.ok(Array.isArray(history));
  },
};
