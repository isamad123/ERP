// The global search controller (slice S1.71a Build item 4; FR-HRM-MUX-11). The server searches only what the person may see; recent searches stay on the phone and go at sign-out.
import { RecentSearches, SEARCH_MIN, fetchSearch } from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore, SearchGroup } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Loaded } from '../work/base';

/** Where a hit of each source opens. The id is carried only where the screen can show that record. */
export function linkOf(kind: string, id: string): string {
  switch (kind) {
    case 'people':
      return 'erpmobile://directory';
    case 'tasks':
      return `erpmobile://tasks/${id}`;
    case 'helpdesk':
      return `erpmobile://requests/${id}`;
    case 'requests':
      return 'erpmobile://requests';
    case 'letters':
      return 'erpmobile://documents.letters';
    default:
      return 'erpmobile://documents';
  }
}

export class SearchController extends Guarded {
  constructor(private readonly d: { api(): ApiClient | null; store(): KeyValueStore | null; open(link: string): void }) {
    super(d.api);
  }

  private recent(): RecentSearches | null {
    const store = this.d.store();
    return store ? new RecentSearches(store) : null;
  }

  async history(): Promise<string[]> {
    return (await this.recent()?.list()) ?? [];
  }

  async forget(): Promise<void> {
    await this.recent()?.clear();
  }

  async search(q: string): Promise<Loaded<SearchGroup[]> | null> {
    if (q.trim().length < SEARCH_MIN) return null;
    const loaded = await this.read((api) => fetchSearch(api, q));
    if (loaded.kind === 'server') await this.recent()?.add(q);
    return loaded;
  }

  open(kind: string, id: string): void {
    this.d.open(linkOf(kind, id));
  }
}
