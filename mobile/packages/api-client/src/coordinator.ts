import { ApiError, OfflineError, customerShut } from './errors.ts';
import type { ApiClient } from './client.ts';
import type { Outbox } from './outbox.ts';
import type { OfflineStore } from './store.ts';
import { SyncEngine } from './sync.ts';
import { describeSync } from './syncStatus.ts';
import type { SyncStatus } from './syncStatus.ts';
import type { Clock } from './types.ts';

export interface SyncOutcome {
  /** `done` = reached the server and finished; `offline` = no answer; `session` = the session ended (sign-in again) or the customer is shut (`status()` says which); `wipe` = the server ordered a wipe; `update` = the app is too old; `locked` = the policy's offline limit locked the data; `busy` = a run was already going. */
  result: 'done' | 'offline' | 'session' | 'wipe' | 'update' | 'locked';
  pulled: number;
  sent: number;
  /** Entities that failed to pull (the rest still synced). */
  failedEntities: string[];
}

const LAST_SYNC = 'sync.last_at';
const KEEP_ACCEPTED_MS = 7 * 24 * 3_600_000;

/**
 * One synchronisation (S1.65c item 17; FR-HRM-OFF-10): ask the server which entities the person may hold and make their tables, pull each (delta, resumable), send the outbox, and record
 * the time the server last answered. It decides nothing: the server's answers do (an entity not allowed gets no table, a refused action stays visible with its reason).
 */
export class SyncCoordinator {
  private running: Promise<SyncOutcome> | null = null;
  private online = true;
  private sessionEnded = false;
  private shut = false;
  private updateRequired = false;
  private locked = false;
  private listeners = new Set<() => void>();

  constructor(
    private readonly api: ApiClient,
    private readonly store: OfflineStore,
    private readonly outbox: Outbox,
    private readonly clock: Clock,
    /** Selective limit per entity from the policy (OFF-15); absent = no limit. */
    private readonly limitOf: (entity: string) => number | null = () => null,
  ) {}

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  }

  private changed(): void {
    for (const l of this.listeners) l();
  }

  setLocked(locked: boolean): void {
    this.locked = locked;
    this.changed();
  }

  sync(force = false): Promise<SyncOutcome> {
    if (this.locked) return Promise.resolve({ result: 'locked', pulled: 0, sent: 0, failedEntities: [] });
    this.running ??= this.run(force).finally(() => {
      this.running = null;
      this.changed();
    });
    return this.running;
  }

  private async run(force: boolean): Promise<SyncOutcome> {
    const out: SyncOutcome = { result: 'done', pulled: 0, sent: 0, failedEntities: [] };
    try {
      await this.outbox.recover();
      const engine = new SyncEngine(this.api, this.store, this.store);
      let entities: Awaited<ReturnType<SyncEngine['entities']>> = [];
      let refused: ApiError | null = null;
      try {
        entities = await engine.entities();
        await this.store.ensureEntities(entities);
      } catch (error) {
        // The person may no longer read here (a role taken away while the phone was offline). What they did before that is still judged by their rights of that day (OFF-04), so the queue
        // goes first and the refusal is reported after (S1.76a, R-1794). Only this one answer is about the person: a suspended customer, a locked licence, a blocked phone or a gateway refuses
        // everything without a receipt, so the queue stays: it would be sent for nothing or, behind a blocked phone or a gateway, settled as refused for good (review H1).
        if (!(error instanceof ApiError && error.code === 'errors.access.forbidden')) throw error;
        refused = error;
      }
      // Send first: what the person made here is then in the server's answer to the pull, not one round late.
      const flushed = await this.outbox.flush(force);
      out.sent = flushed.sent;
      if (flushed.offline) throw new OfflineError(new Error('send failed'));
      if (refused) throw refused;
      for (const e of entities.filter((x) => x.allowed)) {
        try {
          const pulled = await engine.pull(e.entity, e.pageSize);
          out.pulled += pulled.rows;
          const max = this.limitOf(e.entity);
          if (max !== null) await this.store.limit(e.entity, max);
        } catch (error) {
          if (isFatal(error)) throw error;
          out.failedEntities.push(e.entity);
        }
      }
      await this.outbox.purgeAccepted(KEEP_ACCEPTED_MS);
      await this.store.set(LAST_SYNC, this.clock.now().toISOString());
      this.online = true;
      this.sessionEnded = false;
      this.shut = false;
      this.updateRequired = false;
    } catch (error) {
      return this.fail(error, out);
    }
    return out;
  }

  private fail(error: unknown, out: SyncOutcome): SyncOutcome {
    if (error instanceof OfflineError) {
      this.online = false;
      return { ...out, result: 'offline' };
    }
    if (error instanceof ApiError) {
      this.online = true; // the server answered
      if (error.code === 'errors.iam.device.wipe_required') return { ...out, result: 'wipe' };
      if (error.status === 426) {
        this.updateRequired = true;
        this.shut = false;
        return { ...out, result: 'update' };
      }
      if (error.status === 401 || error.status === 403) {
        this.shut = customerShut(error);
        this.sessionEnded = !this.shut;
        return { ...out, result: 'session' };
      }
    }
    this.online = false; // a server failure or anything unreadable: treated as "cannot reach", the queue stays
    return { ...out, result: 'offline' };
  }

  async lastSyncedAt(): Promise<Date | null> {
    const raw = await this.store.get(LAST_SYNC);
    return raw && !Number.isNaN(Date.parse(raw)) ? new Date(raw) : null;
  }

  async status(): Promise<SyncStatus> {
    return describeSync({
      items: await this.outbox.list(),
      lastSyncedAt: await this.lastSyncedAt(),
      online: this.online,
      locked: this.locked,
      sessionEnded: this.sessionEnded,
      shut: this.shut,
      updateRequired: this.updateRequired,
    });
  }
}

const isFatal = (error: unknown): boolean =>
  error instanceof OfflineError || (error instanceof ApiError && (error.status === 401 || error.status === 403 || error.status === 426 || error.code === 'errors.iam.device.wipe_required'));
