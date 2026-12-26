import type { ApiClient } from './client.ts';
import { ApiError, OfflineError, notJudged } from './errors.ts';
import type { Receipt } from './errors.ts';
import type { Clock } from './types.ts';

/**
 * The five states a person sees for an action made on the phone (FR-HRM-OFF-05). An item is `accepted` only after the server's receipt says so: a local
 * item is never shown as accepted before the server answers.
 */
export type OutboxState = 'captured' | 'uploading' | 'accepted' | 'rejected' | 'in_review';

export interface OutboxItem {
  /** The idempotency key: unique per action on this phone, kept until the receipt is known. */
  key: string;
  /** The module's mobile command code (`hrm.attendance.punch`). */
  command: string;
  method: 'POST' | 'PUT';
  path: string;
  body: unknown;
  /** When the person did it (ISO 8601). */
  capturedAt: string;
  /** Its place in the queue, where that is not its capture time: made after an earlier action of its group while the clock had gone back (R-1792). Never sent or shown. */
  order?: string;
  ifMatch?: number;
  /** References to evidence (a photo's local name) that must be uploaded before or with the action; shown, never read here. */
  evidence: string[];
  state: OutboxState;
  /** Sends tried, and the ones that failed (no answer, a server failure or a call limit). */
  attempts: number;
  failures: number;
  nextAttemptAt: string | null;
  /** The stable error code of the last refusal or failure, for the plain-language reason. */
  reason: string | null;
  /** Set when the server found a conflict: its rule and the choices (`keep_server`, `resubmit`). */
  conflict: { rule: string | null; choices: string[] } | null;
  receivedAt: string | null;
  /** The phone clock was off by more than the server tolerates (OFF-14). */
  clockFlagged: boolean;
  /** Seconds the server's time was ahead (+) of the phone's clock when the action was sent (OFF-14). */
  skewSeconds: number | null;
  resultRef: string | null;
  /** The key this one replaces after a "resubmit". */
  replacesKey: string | null;
  /**
   * What the command answered besides the receipt (S1.68a, R-1013): for a phone punch its `punch` (result, distance, flag, review), for a refusal the problem's extensions
   * (`result`, `distanceM`, `mode`). Shown to the person; never a position (the server never answers one). Absent on items queued by an older app.
   */
  detail?: Record<string, unknown> | null;
  /** Body fields removed once the server has answered (review S1.68 M2: a punch's coordinates are needed only to send it, never kept after). */
  redact?: string[];
  /** Body fields removed once the server has taken the action; a refused one keeps them until the person removes it, or their words would be gone unseen (S1.76a, R-1793). */
  redactAccepted?: string[];
  /**
   * Fields of a module's own answer kept in `detail` when the receipt is nested in it (S1.70b: a task event's `location` verdict: result, flag and distance, never a position). The rest of
   * such an answer is still not kept (R-1233).
   */
  keep?: string[];
  /** The ordering group (`EnqueueRequest.orderGroup`, review S1.70b M2). */
  group?: string;
}

/**
 * Prepares an item that names evidence (`evidence` is not empty) just before it is sent (S1.70b; FR-HRM-OFF-13): uploads the files the phone holds for it and answers the body to send
 * (for example with the signature's file id), or `undefined` to send the body as it is. It throws like a send: an `OfflineError` or a server failure keeps the item waiting with its
 * key; a refusal of the upload refuses the item with that reason. A preparer must be safe to run again (an upload resumes by its name).
 */
export type OutboxPreparer = (item: OutboxItem) => Promise<unknown>;

/** The body without the fields the item says to drop once the server has answered (or, for some, once it has taken the action). */
function redacted(item: OutboxItem, taken: boolean): unknown {
  const drop = new Set([...(item.redact ?? []), ...(taken ? (item.redactAccepted ?? []) : [])]);
  if (drop.size === 0 || typeof item.body !== 'object' || item.body === null) return item.body;
  return Object.fromEntries(Object.entries(item.body as Record<string, unknown>).filter(([field]) => !drop.has(field)));
}

/** The fields of a module's own answer the item asked to keep (S1.70b); null when none is there. */
function kept(item: OutboxItem, body: unknown): Record<string, unknown> | null {
  if (!item.keep?.length || typeof body !== 'object' || body === null) return null;
  const out: Record<string, unknown> = {};
  for (const field of item.keep) if ((body as Record<string, unknown>)[field] !== undefined) out[field] = (body as Record<string, unknown>)[field];
  return Object.keys(out).length > 0 ? out : null;
}

/** Fields of a receipt and of problem details that are not the command's own answer. */
const NOT_DETAIL = new Set(['key', 'command', 'outcome', 'resultRef', 'errorCode', 'receivedAt', 'capturedAt', 'deviceTime', 'clockFlagged', 'conflictRule', 'choices', 'replayed',
  'receipt', 'type', 'title', 'detail', 'instance', 'traceId']);

/** The command's own answer beside its receipt (S1.68a): what a screen shows about the result. Null when there is none. */
export function detailOf(source: unknown): Record<string, unknown> | null {
  if (typeof source !== 'object' || source === null) return null;
  const out: Record<string, unknown> = {};
  // `status` of a problem is the HTTP number; a module's own `status` word (a task's current status, S1.70a) is its answer and is kept.
  for (const [k, v] of Object.entries(source as Record<string, unknown>)) if (!NOT_DETAIL.has(k) && !(k === 'status' && typeof v === 'number')) out[k] = v;
  return Object.keys(out).length > 0 ? out : null;
}

/** The order the queue is sent and shown in: as captured, except that actions of one group keep the order they were made in. */
export const inOrder = (a: OutboxItem, b: OutboxItem): number => (a.order ?? a.capturedAt).localeCompare(b.order ?? b.capturedAt) || a.key.localeCompare(b.key);

/** Where the queue is kept: the encrypted database in the app, a list in the tests. */
export interface OutboxStore {
  all(): Promise<OutboxItem[]>;
  put(item: OutboxItem): Promise<void>;
  remove(key: string): Promise<void>;
}

export interface OutboxOptions {
  /** Failures after which the person is told plainly that sending keeps failing (OFF-09). Configurable; default 3. */
  failureNoticeAfter: number;
  baseDelayMs: number;
  maxDelayMs: number;
}

export const defaultOutboxOptions: OutboxOptions = { failureNoticeAfter: 3, baseDelayMs: 30_000, maxDelayMs: 15 * 60_000 };

export interface EnqueueRequest {
  command: string;
  method?: 'POST' | 'PUT';
  path: string;
  body: unknown;
  capturedAt?: Date;
  ifMatch?: number;
  evidence?: string[];
  /** Body fields to drop from the phone's copy once the server has answered (S1.68a: a punch's coordinates). */
  redactOnSettle?: string[];
  /** Body fields to drop from the phone's copy once the server has taken the action; a refused one keeps them (S1.76a, R-1793: a ticket's words). */
  redactOnAccept?: string[];
  /** Fields of the module's own answer to keep in the item's `detail` (S1.70b). */
  keepFromAnswer?: string[];
  /**
   * Items of one group are sent strictly in capture order (S1.70b review M2: the actions on one task): while an earlier item of the group waits (not due yet, or a retryable failure
   * in this run), no later item of the group is sent. Items of other groups, and items without a group, still go.
   */
  orderGroup?: string;
}

export interface FlushResult {
  sent: number;
  accepted: number;
  rejected: number;
  inReview: number;
  /** Stopped because the network did not answer. */
  offline: boolean;
}

/** The wait before the next try after `failures` failures in a row: 30 s, 1, 2, 4 minutes ... at most 15 (pure; no randomness, so tests are exact). */
export function backoffMs(failures: number, options: Pick<OutboxOptions, 'baseDelayMs' | 'maxDelayMs'> = defaultOutboxOptions): number {
  if (failures <= 0) return 0;
  return Math.min(options.baseDelayMs * 2 ** (failures - 1), options.maxDelayMs);
}

/**
 * The outbox (S1.65c item 17; FR-HRM-OFF-03, OFF-05, OFF-07, OFF-09, OFF-10, OFF-14, FR-HRM-SSP-13). Every action a person makes without a connection is a row with its
 * own idempotency key and capture time; sending it again after a lost answer is safe because the server answers the first result for a key. It holds no business rule:
 * the server decides, the outbox reports the receipt's word.
 */
export class Outbox {
  private flushing: Promise<FlushResult> | null = null;
  private preparer: OutboxPreparer | null = null;

  constructor(
    private readonly api: ApiClient,
    private readonly store: OutboxStore,
    private readonly clock: Clock,
    private readonly newKey: () => string,
    private readonly options: OutboxOptions = defaultOutboxOptions,
  ) {}

  /** The function that prepares an item naming evidence before it is sent (S1.70b); the app's runtime sets it once per session. */
  setPreparer(preparer: OutboxPreparer | null): void {
    this.preparer = preparer;
  }

  async enqueue(request: EnqueueRequest, replaces: OutboxItem | null = null): Promise<OutboxItem> {
    const capturedAt = (request.capturedAt ?? this.clock.now()).toISOString();
    let order = replaces?.order ?? capturedAt;
    if (request.orderGroup && !replaces) {
      // Actions of one group go in the order they were made, whatever the clock did in between (S1.76a, R-1792: a clock set back a little, then a restart, sent a start before its acceptance).
      // Only the place in the queue moves: the capture time is what the server judges and records (review L1).
      for (const other of await this.store.all()) {
        if (other.group !== request.orderGroup || (other.state !== 'captured' && other.state !== 'uploading')) continue;
        const before = other.order ?? other.capturedAt;
        if (before >= order) order = new Date(Date.parse(before) + 1).toISOString();
      }
    }
    const item: OutboxItem = {
      key: this.newKey(),
      command: request.command,
      method: request.method ?? 'POST',
      path: request.path,
      body: request.body,
      capturedAt,
      ...(order === capturedAt ? {} : { order }),
      ifMatch: request.ifMatch,
      evidence: request.evidence ?? [],
      state: 'captured',
      attempts: 0,
      failures: 0,
      nextAttemptAt: null,
      reason: null,
      conflict: null,
      receivedAt: null,
      clockFlagged: false,
      skewSeconds: null,
      resultRef: null,
      replacesKey: replaces?.key ?? null,
      ...(request.redactOnSettle?.length ? { redact: [...request.redactOnSettle] } : {}),
      ...(request.redactOnAccept?.length ? { redactAccepted: [...request.redactOnAccept] } : {}),
      ...(request.keepFromAnswer?.length ? { keep: [...request.keepFromAnswer] } : {}),
      ...(request.orderGroup ? { group: request.orderGroup } : {}),
    };
    await this.store.put(item);
    return item;
  }

  /** Everything, oldest capture first. */
  async list(): Promise<OutboxItem[]> {
    return (await this.store.all()).sort(inOrder);
  }

  /** Actions captured on this phone and not yet accepted or refused by the server: what a wipe or sign-out warns about (OFF-12). */
  async unsynced(): Promise<number> {
    return (await this.store.all()).filter((i) => i.state === 'captured' || i.state === 'uploading').length;
  }

  /**
   * After the app was killed halfway: an item left `uploading` is `captured` again. Sending it again is safe (same key): the server answers the first result.
   */
  async recover(): Promise<number> {
    let n = 0;
    for (const item of await this.store.all()) {
      if (item.state === 'uploading') {
        await this.store.put({ ...item, state: 'captured' });
        n += 1;
      }
    }
    return n;
  }

  /** Sends what is due, oldest first, one at a time. Two calls at once share one run. `force` ignores the waiting time (the person pressed "sync now", OFF-10). */
  flush(force = false): Promise<FlushResult> {
    this.flushing ??= this.run(force).finally(() => {
      this.flushing = null;
    });
    return this.flushing;
  }

  /**
   * Whether the item's next try is still ahead. No wait is longer than `maxDelayMs`, so a time further away was set by a clock that has been corrected since: the item is due (S1.76a,
   * R-1792: before, an action that failed once under a wrong clock waited until the real time reached it, days later).
   */
  private waits(item: OutboxItem): boolean {
    if (item.nextAttemptAt === null) return false;
    const left = Date.parse(item.nextAttemptAt) - this.clock.now().getTime();
    return left > 0 && left <= this.options.maxDelayMs;
  }

  private async run(force: boolean): Promise<FlushResult> {
    const result: FlushResult = { sent: 0, accepted: 0, rejected: 0, inReview: 0, offline: false };
    const held = new Set<string>(); // groups whose earlier item still waits: their later items wait too (review S1.70b M2)
    for (const item of await this.list()) {
      if (item.group && (item.state === 'uploading' || item.state === 'captured') && held.has(item.group)) continue;
      if (item.state !== 'captured') {
        if (item.state === 'uploading' && item.group) held.add(item.group); // being sent by another run: nothing after it goes first
        continue;
      }
      if (!force && this.waits(item)) {
        if (item.group) held.add(item.group);
        continue;
      }
      let sending: OutboxItem = { ...item, state: 'uploading', attempts: item.attempts + 1 };
      await this.store.put(sending); // saved before the send: a killed app finds it and sends the same key again
      result.sent += 1;
      try {
        if (sending.evidence.length > 0 && this.preparer) {
          // The evidence first (S1.70b): the files the action names reach the server before the action, and the prepared body is saved before it is sent, so a replay sends the same body.
          const prepared = await this.preparer(sending).catch((error: unknown) => {
            // An upload's refusal carries the upload's own receipt, not this action's: the action is refused with the reason, never settled by another key's receipt.
            if (error instanceof ApiError && error.receipt) {
              const rest = Object.fromEntries(Object.entries(error.extensions).filter(([field]) => field !== 'receipt'));
              throw new ApiError(error.status === 409 ? 400 : error.status, error.code, rest);
            }
            throw error;
          });
          if (prepared !== undefined) {
            sending = { ...sending, body: prepared };
            await this.store.put(sending);
          }
        }
        const answer = await this.api.command(item.method, item.path, sending.body, {
          idempotencyKey: item.key,
          capturedAt: new Date(item.capturedAt),
          ifMatch: item.ifMatch,
        });
        // A module may answer with its own body and the receipt inside it (field tasks, S1.67a: the task with `receipt`); the receipt is what settles the item, and the rest of that body is
        // not kept on the phone (S1.70a, R-1233).
        const body = answer.body as Receipt & { receipt?: Receipt };
        const nested = body.outcome === undefined && body.receipt?.outcome !== undefined;
        const settled = await this.settle(sending, nested ? (body.receipt as Receipt) : body, undefined, nested ? kept(sending, body) : null);
        if (settled.state === 'accepted') result.accepted += 1;
        else if (settled.state === 'in_review') result.inReview += 1;
        else result.rejected += 1;
      } catch (error) {
        if (error instanceof ApiError && error.receipt) {
          const settled = await this.settle(sending, error.receipt, error);
          if (settled.state === 'rejected') result.rejected += 1;
          continue;
        }
        if (error instanceof ApiError && error.status === 401) {
          await this.store.put({ ...sending, state: 'captured', attempts: item.attempts }); // not the action's fault: the session decides (sign-in, wipe)
          throw error;
        }
        if (error instanceof ApiError && error.status >= 400 && error.status < 500 && error.status !== 429 && error.status !== 409 && error.status !== 408 && !notJudged(error)) {
          // A refusal without a receipt (an unreadable request, a command the server does not know): final, shown with its reason.
          await this.store.put({ ...sending, body: redacted(sending, false), state: 'rejected', reason: error.code, detail: detailOf(error.extensions), nextAttemptAt: null });
          result.rejected += 1;
          continue;
        }
        // No answer, a server failure, a call limit, "still being decided" or turned away unread (R-1970, R-1977): try again later with the same key.
        const failures = sending.failures + 1;
        const wait = error instanceof ApiError && error.retryAfterSeconds !== undefined ? Math.min(error.retryAfterSeconds * 1000, this.options.maxDelayMs) : backoffMs(failures, this.options);
        await this.store.put({
          ...sending,
          state: 'captured',
          failures,
          reason: error instanceof ApiError ? error.code : 'errors.client.offline',
          nextAttemptAt: new Date(this.clock.now().getTime() + wait).toISOString(),
        });
        if (sending.group) held.add(sending.group);
        if (error instanceof OfflineError) {
          result.offline = true;
          break; // the rest would fail the same way
        }
      }
    }
    return result;
  }

  private async settle(item: OutboxItem, receipt: Receipt, error?: ApiError, extra: Record<string, unknown> | null = null): Promise<OutboxItem> {
    const own = detailOf(error ? error.extensions : receipt);
    const base: OutboxItem = {
      ...item,
      body: redacted(item, receipt.outcome === 'accepted' || receipt.outcome === 'duplicate' || receipt.outcome === 'in_review'),
      detail: extra ? { ...(own ?? {}), ...extra } : own,
      receivedAt: receipt.receivedAt ?? null,
      clockFlagged: receipt.clockFlagged === true,
      skewSeconds: skewSeconds(receipt),
      resultRef: receipt.resultRef ?? null,
      nextAttemptAt: null,
    };
    let next: OutboxItem;
    switch (receipt.outcome) {
      case 'accepted':
      case 'duplicate':
        next = { ...base, state: 'accepted', reason: null };
        break;
      case 'in_review':
        next = { ...base, state: 'in_review', reason: receipt.errorCode ?? null };
        break;
      case 'conflict':
        next = { ...base, state: 'rejected', reason: receipt.errorCode ?? 'errors.sync.conflict', conflict: { rule: receipt.conflictRule ?? null, choices: receipt.choices ?? ['keep_server', 'resubmit'] } };
        break;
      default:
        next = { ...base, state: 'rejected', reason: receipt.errorCode ?? error?.code ?? 'errors.sync.not_recorded' };
    }
    await this.store.put(next);
    return next;
  }

  /**
   * "Resubmit" after a conflict or refusal (OFF-07): a new action with a new key, optionally with the corrected body and the version the person now sees; the earlier one is
   * removed from the queue because it is replaced. The person's explanation travels in the body the screen builds.
   */
  async resubmit(key: string, changes: { body?: unknown; ifMatch?: number } = {}): Promise<OutboxItem | null> {
    const old = (await this.store.all()).find((i) => i.key === key);
    if (!old || old.state !== 'rejected') return null;
    const fresh = await this.enqueue({
      command: old.command, method: old.method, path: old.path, body: changes.body ?? old.body, capturedAt: new Date(old.capturedAt), ifMatch: changes.ifMatch ?? old.ifMatch, evidence: old.evidence,
      orderGroup: old.group, keepFromAnswer: old.keep, redactOnSettle: old.redact, redactOnAccept: old.redactAccepted,
    }, old);
    await this.store.remove(old.key);
    return fresh;
  }

  /** "Keep the server's version" or give up on a refused action: only a refused one may be discarded; a waiting one never silently disappears. */
  async discard(key: string): Promise<boolean> {
    const item = (await this.store.all()).find((i) => i.key === key);
    if (!item || (item.state !== 'rejected' && item.state !== 'accepted')) return false;
    await this.store.remove(key);
    return true;
  }

  /** Removes every action of one command, also those not sent yet: the person took back their agreement to it, or the company may no longer have it (S1.81e, R-2269). */
  async forget(command: string): Promise<void> {
    for (const item of await this.store.all()) if (item.command === command) await this.store.remove(item.key);
  }

  /** Forgets accepted items older than the given age; the rest stays until the person or the server settles it. */
  async purgeAccepted(olderThanMs: number): Promise<number> {
    const limit = this.clock.now().getTime() - olderThanMs;
    let n = 0;
    for (const item of await this.store.all()) {
      if (item.state === 'accepted' && item.receivedAt !== null && Date.parse(item.receivedAt) < limit) {
        await this.store.remove(item.key);
        n += 1;
      }
    }
    return n;
  }

  /** Deletes the whole queue (a wipe: the policy rule decides before, OFF-12). */
  async clear(): Promise<void> {
    for (const item of await this.store.all()) await this.store.remove(item.key);
  }

  /** Whether sending keeps failing for this item: shown to the person after the configured number of failures (OFF-09). */
  isFailing(item: OutboxItem): boolean {
    return item.state === 'captured' && item.failures >= this.options.failureNoticeAfter;
  }
}

/** Seconds the server's clock was ahead of the phone's when the action was sent: `receivedAt - deviceTime`. Null when either is missing. */
export function skewSeconds(receipt: Pick<Receipt, 'receivedAt' | 'deviceTime'>): number | null {
  if (!receipt.receivedAt || !receipt.deviceTime) return null;
  const diff = Date.parse(receipt.receivedAt) - Date.parse(receipt.deviceTime);
  return Number.isFinite(diff) ? Math.round(diff / 1000) : null;
}
