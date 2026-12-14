import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import { ApiError } from './errors.ts';

export interface SyncRow {
  id: string;
  changedAt: string;
  removed: boolean;
  data: Record<string, unknown> | null;
}

interface SyncPage {
  entity: string;
  reset: boolean;
  rows: SyncRow[];
  token: string;
  hasMore: boolean;
  serverTime: string;
}

/** Where pulled rows go: the encrypted database in the app, a recorder in the tests. A row already held (same id) is replaced: rows may repeat (runbook section 5). */
export interface SyncSink {
  /** Drop the entity's local copy first. */
  reset(entity: string): Promise<void>;
  apply(entity: string, rows: SyncRow[]): Promise<void>;
}

export interface SyncResult {
  entity: string;
  pages: number;
  rows: number;
  reset: boolean;
  serverTime: string | null;
}

const tokenKey = (entity: string) => `sync.token.${entity}`;

/**
 * Pulls an entity's changes page by page and keeps its token (S1.65a; FR-KRN-SYN-02, SYN-05, OFF-16). The token is saved after each page is applied,
 * so a restart of the engine, a lost connection or a killed app resumes from the last applied page and never skips one. A token the server refuses
 * (`errors.sync.token_invalid`) starts the entity again from the beginning.
 */
export class SyncEngine {
  constructor(
    private readonly api: ApiClient,
    private readonly store: KeyValueStore,
    private readonly sink: SyncSink,
  ) {}

  async entities(): Promise<{ entity: string; conflict: string; allowed: boolean; pageSize: number }[]> {
    const answer = await this.api.json<{ entity: string; conflict: string; allowed: boolean; pageSize: number }[]>('GET', '/api/sync/entities');
    return answer.body;
  }

  async pull(entity: string, limit?: number): Promise<SyncResult> {
    const result: SyncResult = { entity, pages: 0, rows: 0, reset: false, serverTime: null };
    let restarted = false;
    for (;;) {
      const token = await this.store.get(tokenKey(entity));
      const query = [token ? `token=${encodeURIComponent(token)}` : null, limit ? `limit=${limit}` : null].filter(Boolean).join('&');
      let page: SyncPage;
      try {
        page = (await this.api.json<SyncPage>('GET', `/api/sync/${encodeURIComponent(entity)}${query ? `?${query}` : ''}`, undefined, { headers: { 'accept-encoding': 'gzip' } })).body;
      } catch (error) {
        if (error instanceof ApiError && error.code === 'errors.sync.token_invalid' && !restarted) {
          restarted = true;
          await this.store.remove(tokenKey(entity));
          await this.sink.reset(entity);
          result.reset = true;
          continue;
        }
        throw error;
      }
      if (page.reset) {
        await this.sink.reset(entity);
        result.reset = true;
      }
      await this.sink.apply(entity, page.rows);
      await this.store.set(tokenKey(entity), page.token);
      result.pages += 1;
      result.rows += page.rows.length;
      result.serverTime = page.serverTime;
      if (!page.hasMore) {
        return result;
      }
    }
  }
}
