// The field task controller of the app (slice S1.70a Build items 1 to 5; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, -44, MOB-90, OFF-01, OFF-03, OFF-05, OFF-07, ONB-15; R-1230 to R-1239).
// It reads the person's list and tasks (from the server, or the phone's copy without a connection, labelled as such), queues the assignee's actions in the outbox and sends them
// at once when there is a connection, and reports what happened. It decides nothing the server decides: whether a move is allowed, whether a submission is complete and whether a
// task changed meanwhile are the server's answers, shown in plain words.
// S1.70b (Build items 7 to 12; FR-HRM-MOB-91 to -93, TFA-29, -31, -35, -37 to -43, OFF-13; R-1430 to R-1449): photographs from the in-app camera, documents from the system picker and the
// recipient's signature wait in the encrypted store as drafts of the task and go with the next action (uploaded just before it, `evidencePreparer`); a position is taken in the foreground,
// once, only at the events the task's type names and only after the company's location notice was accepted. Nothing is judged here: the server decides inside or outside.
import {
  acknowledgeNotice, countEvidence, DOCUMENT_MAX_BYTES, DOCUMENT_TYPES, EvidenceShelf, fetchMyTaskPoints, fetchNotice, isSignature, listFiles, needsNotice, PHOTO_TARGET_BYTES, readNotice, signaturePng,
  TASK_OWNER_TYPE, taskLocationBody,
  OfflineError, TaskCache, acknowledgeRequest, cannotPerformRequest, checkpointRequest, closeClearance, fetchBlockers, fetchClearance, fetchMyTasks, fetchTaskDetail, fetchTaskHistory,
  progressGaps, progressRequest, queuedTaskItems, reworkRequest, startRequest, submitGaps, submitRequest,
} from '@erp/mobile-api-client';
import type {
  ActionExtras, FileInfo, Fix, MyTaskPoint, NoFix, NoticeView, Point, ShelfItem, TaskEvent,
  ApiClient, Blocker, ClearanceList, ClearanceTask, Clock, EnqueueRequest, KeyValueStore, Outbox, OutboxItem, ProgressInput, QueuedView, SubmitGap, SubmitInput, TaskDetail, TaskHistoryEntry, TaskRow,
} from '@erp/mobile-api-client';
import { refusalCode } from '../leave/controller';
import { FIX_TIMEOUT_MS, goodEnoughM } from '../attendance/controller';
import type { LocationPort } from '../attendance/location';
import type { FilePort } from '../files/port';

export { refusalCode };

export interface TasksDeps {
  api(): ApiClient | null;
  outbox(): Outbox | null;
  store(): KeyValueStore | null;
  clock: Clock;
  /** The company's time zone (`GET /api/kernel/me`), to name today's calendar day. */
  timeZone(): string;
  /** The outbox changed: the shell refreshes its status. */
  changed(): Promise<void>;
  // S1.70b: the phone's parts for evidence and location (absent in a part-a test: evidence and positions are then not offered).
  /** The foreground location of the app's own native module (no Play services, never background, R-1015). */
  location?: LocationPort;
  language?(): string;
  /** The in-app camera and the system file chooser (S1.68c kit). */
  files?: FilePort;
  /** A random name for a file kept on the phone. */
  newRef?(): string;
}

/** The size of the signature picture in pixels (wide and low, like a line on a paper form). */
export const SIGNATURE_WIDTH = 600;
export const SIGNATURE_HEIGHT = 240;

/** Where a position comes from for one event: none is taken (the event takes none, location is off), the notice must be accepted first, or what was found. */
export type LocationStep = { kind: 'none' } | { kind: 'notice'; notice: NoticeView } | { kind: 'location'; body: Record<string, unknown>; noFix: NoFix | null };

export type EvidenceOutcome = { kind: 'added'; item: ShelfItem } | { kind: 'cancelled' } | { kind: 'denied' } | { kind: 'too_large' } | { kind: 'failed' } | { kind: 'full' } | { kind: 'unavailable' };

/** Where an answer came from: the server just now, or the phone's own copy taken at `at` (shown to the person as such, OFF-01). */
export type Loaded<T> =
  | { kind: 'server'; value: T }
  | { kind: 'cache'; value: T; at: string }
  | { kind: 'offline' }
  | { kind: 'error'; code: string };

export type SendOutcome =
  | { kind: 'busy' }
  /** The offline limit locked the phone's data (or the session is not running): nothing can be captured. */
  | { kind: 'unavailable' }
  | { kind: 'gaps'; gaps: string[] }
  /** The company's location notice must be read and accepted before the position of this event is taken (TFA-35). */
  | { kind: 'notice'; notice: NoticeView }
  /** Captured on the phone; `view` is how the server answered when it did, else the waiting state. `noFix` says why an event that takes a position went without one. */
  | { kind: 'sent'; view: QueuedView | null; noFix?: NoFix | null };

export class TasksController {
  private readonly busy = new Set<string>();
  private lastCapturedMs = 0;
  private readonly notices = new Map<string, NoticeView>();

  constructor(private readonly d: TasksDeps) {}

  /** The files waiting on this phone (null while the offline limit locks the data). */
  shelf(): EvidenceShelf | null {
    const store = this.d.store();
    return store ? new EvidenceShelf(store) : null;
  }

  private cache(): TaskCache | null {
    const store = this.d.store();
    return store ? new TaskCache(store) : null;
  }

  /** The company's calendar day as `yyyy-MM-dd` (the badges "due today" compare it with the server's due day). */
  today(): string {
    try {
      return new Intl.DateTimeFormat('en-CA', { timeZone: this.d.timeZone(), year: 'numeric', month: '2-digit', day: '2-digit' }).format(this.d.clock.now());
    } catch {
      return this.d.clock.now().toISOString().slice(0, 10);
    }
  }

  // ---------------------------------------------------------------- reads (items 1, 2, 5)
  /** The person's tasks: from the server and kept for the next time; without a connection the phone's copy with the time it was taken. */
  async list(): Promise<Loaded<TaskRow[]>> {
    const api = this.d.api();
    const cache = this.cache();
    if (api) {
      try {
        const page = await fetchMyTasks(api);
        await cache?.putList(page.items, this.d.clock.now());
        return { kind: 'server', value: page.items };
      } catch (error) {
        if (!(error instanceof OfflineError)) {
          const kept = await cache?.list();
          return kept ? { kind: 'cache', value: kept.items, at: kept.at } : { kind: 'error', code: refusalCode(error) };
        }
      }
    }
    const kept = await cache?.list();
    return kept ? { kind: 'cache', value: kept.items, at: kept.at } : { kind: 'offline' };
  }

  async open(id: string): Promise<Loaded<TaskDetail>> {
    const api = this.d.api();
    const cache = this.cache();
    if (api) {
      try {
        const task = await fetchTaskDetail(api, id);
        await cache?.putTask(task, this.d.clock.now());
        return { kind: 'server', value: task };
      } catch (error) {
        if (!(error instanceof OfflineError)) return { kind: 'error', code: refusalCode(error) };
      }
    }
    const kept = await cache?.task(id);
    return kept ? { kind: 'cache', value: kept.task, at: kept.at } : { kind: 'offline' };
  }

  /** The task's history (TFA-33): the server's, never kept on the phone. */
  async history(id: string): Promise<Loaded<TaskHistoryEntry[]>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchTaskHistory(api, id) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  /** The reasons for "cannot be performed": the server's list, kept so the form works without a connection. */
  async blockers(): Promise<Blocker[]> {
    const api = this.d.api();
    const cache = this.cache();
    if (api) {
      try {
        const items = await fetchBlockers(api);
        await cache?.putBlockers(items);
        return items;
      } catch {
        // offline, or the person may not read the list: the phone's copy
      }
    }
    return (await cache?.blockers()) ?? [];
  }

  // ---------------------------------------------------------------- what is waiting on this phone (OFF-05)
  async queued(taskId?: string): Promise<QueuedView[]> {
    return queuedTaskItems((await this.d.outbox()?.list()) ?? [], taskId);
  }

  /** Sends what is waiting now (the person pressed "send now", or the screen came back online). */
  async sendNow(): Promise<void> {
    const outbox = this.d.outbox();
    if (!outbox) return;
    await this.flush(outbox);
  }

  private async flush(outbox: Outbox): Promise<void> {
    try {
      await outbox.flush(true);
    } catch {
      // 401: the session flow takes over; the items stay queued with their keys
    }
    await this.d.changed();
  }

  /** Removes a refused or "changed" action from the list (the server's version stays; the person's text was kept by the server as a comment). */
  async discard(key: string): Promise<void> {
    await this.d.outbox()?.discard(key);
    await this.d.changed();
  }

  // ---------------------------------------------------------------- the assignee's actions (items 2 to 4); each is a queued command with its own idempotency key
  private async send(taskId: string, tag: string, request: EnqueueRequest | ((extras: ActionExtras) => EnqueueRequest), event: TaskEvent | null = null, task: TaskDetail | null = null,
    options: { reason?: string | null; replaces?: string | null; evidence?: 'photos' | 'all' } = {}): Promise<SendOutcome> {
    const outbox = this.d.outbox();
    if (!outbox) return { kind: 'unavailable' };
    const guard = `${taskId}:${tag}`;
    if (this.busy.has(guard)) return { kind: 'busy' }; // a second tap while one is being captured makes no second action
    this.busy.add(guard);
    try {
      const step = task && event ? await this.locate(task, event, options.reason ?? null) : { kind: 'none' as const };
      if (step.kind === 'notice') return step;
      const evidence = options.evidence ? await this.draftRefs(taskId, options.evidence === 'all') : [];
      if (options.replaces) await outbox.discard(options.replaces); // the refused capture is replaced by this one (a reason added, R-1438)
      request = typeof request === 'function' ? request({ location: step.kind === 'location' ? step.body : null, evidence }) : request;
      // The queue replays oldest capture first: two actions on one task never share a capture time, so a chain (accept, start, submit) always replays in the order it was made.
      const capturedMs = Math.max(this.d.clock.now().getTime(), this.lastCapturedMs + 1);
      this.lastCapturedMs = capturedMs;
      const item = await outbox.enqueue({ ...request, capturedAt: new Date(capturedMs) });
      await this.d.changed();
      await this.flush(outbox);
      const after = (await outbox.list()).find((i: OutboxItem) => i.key === item.key) ?? item;
      return { kind: 'sent', view: queuedTaskItems([after])[0] ?? null, noFix: step.kind === 'location' ? step.noFix : null };
    } finally {
      this.busy.delete(guard);
    }
  }

  acknowledge(taskId: string): Promise<SendOutcome> {
    return this.send(taskId, 'acknowledge', acknowledgeRequest(taskId));
  }

  /** The start; with the task, the position when its type takes one at the start (S1.70b). `reason` explains an event outside the place; `replaces` is the refused capture it follows. */
  start(task: TaskDetail | string, options: { reason?: string | null; replaces?: string | null } = {}): Promise<SendOutcome> {
    const id = typeof task === 'string' ? task : task.id;
    return this.send(id, 'start', (x) => startRequest(id, undefined, x), 'start', typeof task === 'string' ? null : task, options);
  }

  /** Progress, with the photographs and documents waiting for the task and the position when its type takes one at progress. */
  async progress(task: TaskDetail | string, input: ProgressInput, options: { reason?: string | null; replaces?: string | null } = {}): Promise<SendOutcome> {
    const id = typeof task === 'string' ? task : task.id;
    const gaps = progressGaps(input);
    if (gaps.length > 0 && (gaps.includes('minutes') || (await this.draftRefs(id, false)).length === 0)) return { kind: 'gaps', gaps };
    return this.send(id, 'progress', (x) => progressRequest(id, input, x), 'progress', typeof task === 'string' ? null : task, { ...options, evidence: 'photos' });
  }

  checkpoint(task: TaskDetail | string, checkpointId: string, note: string, options: { reason?: string | null; replaces?: string | null } = {}): Promise<SendOutcome> {
    const id = typeof task === 'string' ? task : task.id;
    return this.send(id, `checkpoint:${checkpointId}`, (x) => checkpointRequest(id, checkpointId, note, undefined, x), 'checkpoint', typeof task === 'string' ? null : task, { ...options, evidence: 'photos' });
  }

  /**
   * Submits for review with its completion details (TFA-31): summary, time, the photographs, documents and signature waiting for the task, the recipient's typed name. Required checkpoints,
   * the texts and the evidence the rules ask for are counted first (the files on the phone and, with a connection, those the server holds); the server checks again, also on a replay.
   */
  async submit(task: TaskDetail, input: SubmitInput, queued: readonly QueuedView[], options: { reason?: string | null; replaces?: string | null } = {}): Promise<SendOutcome> {
    const queuedCheckpoints = queued.filter((q) => q.checkpointId !== null && (q.state === 'waiting' || q.state === 'sending')).map((q) => q.checkpointId as string);
    const gaps: SubmitGap[] = submitGaps(task, input, queuedCheckpoints, await this.counted(task.id));
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.send(task.id, 'submit', (x) => submitRequest(task.id, input, x), 'submission', task, { ...options, evidence: 'all' });
  }

  // ---------------------------------------------------------------- location events (S1.70b item 9; TFA-35, -37 to -43, MOB-91)
  /** Another person uses the phone now: the notices the last one accepted count for nobody else (R-1802). */
  forget(): void {
    this.notices.clear();
  }

  /** The company's location notice: the server's when it answers (kept for the next time), else the copy. One per company. */
  async notice(companyId: string | null): Promise<NoticeView | null> {
    const key = `hrm.tasks.notice.${companyId ?? 'own'}`;
    const api = this.d.api();
    if (api) {
      try {
        const fresh = await fetchNotice(api, this.d.language?.() ?? 'en', companyId);
        this.notices.set(key, fresh);
        await this.d.store()?.set(key, JSON.stringify(fresh));
        return fresh;
      } catch {
        // offline: the copy below
      }
    }
    const known = this.notices.get(key);
    if (known) return known;
    const raw = await this.d.store()?.get(key);
    if (!raw) return null;
    try {
      return readNotice(JSON.parse(raw));
    } catch {
      return null;
    }
  }

  /** The person accepted the notice they were shown (online only). */
  async acceptNotice(notice: NoticeView): Promise<'acknowledged' | 'changed' | 'offline'> {
    const api = this.d.api();
    if (!api) return 'offline';
    try {
      const answer = await acknowledgeNotice(api, notice, this.d.language?.() ?? 'en');
      if (answer === 'acknowledged') this.notices.set(`hrm.tasks.notice.${notice.companyId ?? 'own'}`, { ...notice, acknowledged: true });
      return answer;
    } catch (error) {
      if (error instanceof OfflineError) return 'offline';
      throw error;
    }
  }

  /**
   * The position of one event (Build item 9). Only when the task's type names the event (otherwise nothing is asked of the phone at all), only while the company takes positions, and
   * only after its notice was accepted; then the foreground permission is asked if needed and one fix is taken (until the accuracy the type or policy asks for, 20 s at most). When the
   * company's choice is not known on this phone, or it has published no notice yet (R-1805), no position is taken and the event says so (the server's policy decides). Never in the background.
   */
  async locate(task: TaskDetail, event: TaskEvent, reason: string | null = null): Promise<LocationStep> {
    if (!task.locationEvents.includes(event)) return { kind: 'none' };
    const notice = await this.notice(task.companyId);
    if (notice && !notice.locationEnabled) return { kind: 'none' };
    if (notice && needsNotice(notice)) return { kind: 'notice', notice };
    const l = this.d.location;
    let found: Fix | NoFix = 'not_asked';
    if (notice?.notice && l) found = await this.fix(l, task.locationPolicy.accuracyThresholdM ?? notice.accuracyThresholdM);
    const noFix = typeof found === 'object' ? null : found;
    return { kind: 'location', body: taskLocationBody(noFix === 'not_asked' ? 'permission_denied' : found, reason), noFix };
  }

  private async fix(l: LocationPort, threshold: number | null): Promise<Fix | NoFix> {
    if (!(await l.servicesEnabled())) return 'services_disabled';
    let permission = await l.permission();
    if (permission !== 'granted') permission = (await l.request()) === 'granted' ? 'granted' : 'denied';
    if (permission !== 'granted') return 'permission_denied';
    return (await l.fix(FIX_TIMEOUT_MS, goodEnoughM(threshold))) ?? 'no_fix';
  }

  /** Location is off or not allowed: the phone's settings page. */
  openLocationSettings(): void {
    this.d.location?.openSettings();
  }

  // ---------------------------------------------------------------- evidence (S1.70b items 7, 8, 11; MOB-93, TFA-29, OFF-13)
  /** The files of a task on this phone: drafts the next action will carry, and those already queued with an action (settled ones are dropped first). */
  async evidence(taskId: string): Promise<{ drafts: ShelfItem[]; queued: ShelfItem[] }> {
    const shelf = this.shelf();
    if (!shelf) return { drafts: [], queued: [] };
    const items = (await this.d.outbox()?.list()) ?? [];
    await shelf.prune(items);
    const drafts = await shelf.drafts(taskId, items);
    return { drafts, queued: (await shelf.of(taskId)).filter((i) => !drafts.some((d) => d.ref === i.ref)) };
  }

  private async draftRefs(taskId: string, all: boolean): Promise<string[]> {
    return (await this.evidence(taskId)).drafts.filter((i) => all || i.kind !== 'signature').map((i) => i.ref);
  }

  /** The evidence a submission brings: the files on the phone and, with a connection, the task's files on the server (each file counted once). */
  private async counted(taskId: string) {
    const shelf = this.shelf();
    const mine = shelf ? await shelf.of(taskId) : [];
    return countEvidence(mine, (await this.serverFiles(taskId)).filter((f) => !mine.some((m) => m.fileId === f.id)));
  }

  /** The task's files the server holds (online only; a help for the count and the list, never a decision). */
  async serverFiles(taskId: string): Promise<FileInfo[]> {
    const api = this.d.api();
    if (!api) return [];
    try {
      return await listFiles(api, TASK_OWNER_TYPE, taskId);
    } catch {
      return [];
    }
  }

  /** A photograph from the in-app camera (live capture only, R-1435), made smaller on the phone until it fits; kept in the encrypted store as a draft of the task. */
  async takePhoto(taskId: string, checkpointId: string | null = null): Promise<EvidenceOutcome> {
    const files = this.d.files;
    if (!files) return { kind: 'unavailable' };
    return this.keep(taskId, 'photo', checkpointId, () => files.capture(PHOTO_TARGET_BYTES));
  }

  /** A document (a PDF or a picture) from the system's file chooser. */
  async pickDocument(taskId: string): Promise<EvidenceOutcome> {
    const files = this.d.files;
    if (!files) return { kind: 'unavailable' };
    return this.keep(taskId, 'document', null, () => files.pick(DOCUMENT_TYPES, DOCUMENT_MAX_BYTES));
  }

  private async keep(taskId: string, kind: 'photo' | 'document', checkpointId: string | null, take: () => ReturnType<FilePort['capture']>): Promise<EvidenceOutcome> {
    const shelf = this.shelf();
    const newRef = this.d.newRef;
    if (!shelf || !newRef) return { kind: 'unavailable' };
    const picked = await take();
    if (picked.kind !== 'file') return picked;
    const contentType = picked.file.contentType ?? (picked.file.name.toLowerCase().endsWith('.pdf') ? 'application/pdf' : 'image/jpeg');
    const ref = newRef();
    const item = { ref, ownerType: TASK_OWNER_TYPE, ownerId: taskId, kind, name: picked.file.name, contentType, takenAt: this.d.clock.now().toISOString(), checkpointId };
    if (!(await shelf.add(item, picked.file.bytes))) return { kind: 'full' };
    return { kind: 'added', item: { ...item, size: picked.file.bytes.length, fileId: null } };
  }

  /** The recipient's signature drawn on the pad, kept as a PNG draft of this task only (finding 5: never reused); a new one replaces the waiting one. */
  async saveSignature(taskId: string, strokes: readonly (readonly Point[])[]): Promise<EvidenceOutcome> {
    const shelf = this.shelf();
    const newRef = this.d.newRef;
    if (!shelf || !newRef) return { kind: 'unavailable' };
    if (!isSignature(strokes)) return { kind: 'cancelled' };
    for (const old of (await this.evidence(taskId)).drafts.filter((i) => i.kind === 'signature')) await shelf.remove(old.ref);
    const bytes = signaturePng(strokes, SIGNATURE_WIDTH, SIGNATURE_HEIGHT);
    const item = { ref: newRef(), ownerType: TASK_OWNER_TYPE, ownerId: taskId, kind: 'signature' as const, name: 'signature.png', contentType: 'image/png', takenAt: this.d.clock.now().toISOString(), checkpointId: null };
    if (!(await shelf.add(item, bytes))) return { kind: 'full' };
    return { kind: 'added', item: { ...item, size: bytes.length, fileId: null } };
  }

  /** Removes (or, before a retake, drops) a draft: it leaves the phone; one already queued with an action is not removed (it goes with the action). */
  async removeEvidence(taskId: string, ref: string): Promise<void> {
    const shelf = this.shelf();
    if (!shelf) return;
    if ((await this.evidence(taskId)).drafts.some((d) => d.ref === ref)) await shelf.remove(ref);
  }

  /** A waiting file's bytes, for its preview (only while it is still on the phone; in memory only). */
  async preview(ref: string): Promise<Uint8Array | null> {
    return (await this.shelf()?.bytes(ref)) ?? null;
  }

  // ---------------------------------------------------------------- the task map (S1.70b item 10, finding 6)
  /** The person's own recorded points of this task (online only, never kept on the phone; the server logs the read). */
  async myPoints(taskId: string): Promise<Loaded<MyTaskPoint[]>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await fetchMyTaskPoints(api, taskId) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  async cannotPerform(taskId: string, blocker: string, comment: string): Promise<SendOutcome> {
    const gaps: string[] = [];
    if (!blocker) gaps.push('blocker');
    if (!comment.trim()) gaps.push('comment');
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.send(taskId, 'cannot_perform', cannotPerformRequest(taskId, blocker, comment));
  }

  rework(taskId: string, comment: string): Promise<SendOutcome> {
    return this.send(taskId, 'rework', reworkRequest(taskId, comment));
  }

  // ---------------------------------------------------------------- the exit checklist (ONB-15): online, the S1.25a endpoints
  /** The person's open handover and clearance tasks; the tab is shown only when there are some. Without a connection there is nothing to show (the list is the company's). */
  async clearance(): Promise<ClearanceList | null> {
    const api = this.d.api();
    if (!api) return null;
    try {
      const list = await fetchClearance(api);
      return list.items.length > 0 ? list : null;
    } catch {
      return null;
    }
  }

  async markClearance(task: ClearanceTask, note: string): Promise<{ kind: 'done' } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    return this.clearanceCall((api) => closeClearance(api, task, note));
  }

  private async clearanceCall(call: (api: ApiClient) => Promise<void>): Promise<{ kind: 'done' } | { kind: 'offline' } | { kind: 'refused'; code: string }> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      await call(api);
      return { kind: 'done' };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    }
  }
}
