// The staff directory controller (slice S1.71a Build item 3; FR-HRM-MOB-141, OFF-01). The last unsearched page is kept for reading without a connection. Who may see the directory and which
// details a phone shows are the server's answers; a company that switched it off takes the kept copy away.
import { ApiError, DirectoryCache, SEARCH_MIN, fetchDirectory } from '@erp/mobile-api-client';
import type { ApiClient, Directory, KeyValueStore } from '@erp/mobile-api-client';
import { OfflineError } from '@erp/mobile-api-client';
import { refusalCode } from '../work/base';

export type DirectoryResult = { kind: 'server'; value: Directory } | { kind: 'kept'; value: Directory } | { kind: 'denied' } | { kind: 'offline' } | { kind: 'error'; code: string };

export class DirectoryController {
  constructor(private readonly d: { api(): ApiClient | null; store(): KeyValueStore | null }) {}

  async find(search: string): Promise<DirectoryResult> {
    const store = this.d.store();
    const cache = store ? new DirectoryCache(store) : null;
    const api = this.d.api();
    const unsearched = search.trim().length < SEARCH_MIN;
    try {
      if (!api) throw new OfflineError(null);
      const value = await fetchDirectory(api, search);
      if (!value.enabled) await cache?.clear();
      else if (unsearched) await cache?.save(value);
      return { kind: 'server', value };
    } catch (error) {
      if (error instanceof OfflineError) {
        const kept = unsearched ? await cache?.load() : null;
        return kept ? { kind: 'kept', value: kept } : { kind: 'offline' };
      }
      if (error instanceof ApiError && error.status === 403) {
        await cache?.clear();
        return { kind: 'denied' };
      }
      return { kind: 'error', code: refusalCode(error) };
    }
  }
}
