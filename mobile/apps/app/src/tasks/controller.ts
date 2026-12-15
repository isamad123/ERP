// The field task controller of the app (slice S1.70a Build items 1 to 5; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, -44, MOB-90, OFF-01, OFF-03, OFF-05, OFF-07, ONB-15; R-1230 to R-1239).
// It reads the person's list and tasks (from the server, or the phone's copy without a connection, labelled as such), queues the assignee's actions in the outbox and sends them
// at once when there is a connection, and reports what happened. It decides nothing the server decides: whether a move is allowed, whether a submission is complete and whether a
// task changed meanwhile are the server's answers, shown in plain words. No position and no evidence is taken here (S1.70b).
import {
  OfflineError, TaskCache, acknowledgeRequest, cannotPerformRequest, checkpointRequest, claimClearance, fetchBlockers, fetchClearance, fetchMyTasks, fetchTaskDetail, fetchTaskHistory, markClearanceDone,
  progressGaps, progressRequest, queuedTaskItems, reworkRequest, startRequest, submitGaps, submitRequest,
} from '@erp/mobile-api-client';
import type {
  ApiClient, Blocker, ClearanceList, ClearanceTask, Clock, EnqueueRequest, KeyValueStore, Outbox, OutboxItem, ProgressInput, QueuedView, SubmitGap, SubmitInput, TaskDetail, TaskHistoryEntry, TaskRow,
} from '@erp/mobile-api-client';
import { refusalCode } from '../leave/controller';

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
}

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
  /** Captured on the phone; `view` is how the server answered when it did, else the waiting state. */
  | { kind: 'sent'; view: QueuedView | null };

export class TasksController {
  private readonly busy = new Set<string>();
  private lastCapturedMs = 0;

  constructor(private readonly d: TasksDeps) {}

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
  private async send(taskId: string, tag: string, request: EnqueueRequest): Promise<SendOutcome> {
    const outbox = this.d.outbox();
    if (!outbox) return { kind: 'unavailable' };
    const guard = `${taskId}:${tag}`;
    if (this.busy.has(guard)) return { kind: 'busy' }; // a second tap while one is being captured makes no second action
    this.busy.add(guard);
    try {
      // The queue replays oldest capture first: two actions on one task never share a capture time, so a chain (accept, start, submit) always replays in the order it was made.
      const capturedMs = Math.max(this.d.clock.now().getTime(), this.lastCapturedMs + 1);
      this.lastCapturedMs = capturedMs;
      const item = await outbox.enqueue({ ...request, capturedAt: new Date(capturedMs) });
      await this.d.changed();
      await this.flush(outbox);
      const after = (await outbox.list()).find((i: OutboxItem) => i.key === item.key) ?? item;
      return { kind: 'sent', view: queuedTaskItems([after])[0] ?? null };
    } finally {
      this.busy.delete(guard);
    }
  }

  acknowledge(taskId: string): Promise<SendOutcome> {
    return this.send(taskId, 'acknowledge', acknowledgeRequest(taskId));
  }

  start(taskId: string): Promise<SendOutcome> {
    return this.send(taskId, 'start', startRequest(taskId));
  }

  async progress(taskId: string, input: ProgressInput): Promise<SendOutcome> {
    const gaps = progressGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.send(taskId, 'progress', progressRequest(taskId, input));
  }

  checkpoint(taskId: string, checkpointId: string, note: string): Promise<SendOutcome> {
    return this.send(taskId, `checkpoint:${checkpointId}`, checkpointRequest(taskId, checkpointId, note));
  }

  /** Submits for review. Required checkpoints, the texts the task's rules ask for and the evidence this version cannot collect are found first; the server checks again, also on a replay. */
  async submit(task: TaskDetail, input: SubmitInput, queued: readonly QueuedView[]): Promise<SendOutcome> {
    const queuedCheckpoints = queued.filter((q) => q.checkpointId !== null && (q.state === 'waiting' || q.state === 'sending')).map((q) => q.checkpointId as string);
    const gaps: SubmitGap[] = submitGaps(task, input, queuedCheckpoints);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.send(task.id, 'submit', submitRequest(task.id, input));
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
    return this.clearanceCall((api) => (task.unclaimed ? claimClearance(api, task.id).then(() => markClearanceDone(api, { id: task.id, rowVersion: null }, note)) : markClearanceDone(api, task, note)));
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
