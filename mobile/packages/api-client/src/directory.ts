// The staff directory and global search (slice S1.71a Build items 3 and 4; FR-HRM-MOB-141, MUX-11, finding 4 and 6). No business rule: the server decides who may see the directory, which
// details a phone shows and what a search finds. The last unsearched page of the directory is kept for reading without a connection; recent searches are kept only on the phone and go
// with the encrypted store at sign-out.
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import { list, obj, str, yes } from './read.ts';

export const SEARCH_MIN = 2;
/** The most rows a phone asks for (finding 4). */
export const DIRECTORY_LIMIT = 25;

export interface Colleague {
  id: string;
  name: string | null;
  nameLocal: string | null;
  employeeNo: string | null;
  title: string | null;
  unit: string | null;
  location: string | null;
  workPhone: string | null;
  workEmail: string | null;
}

export interface Directory {
  /** False when the company switched the phone directory off. */
  enabled: boolean;
  more: boolean;
  people: Colleague[];
}

const personOf = (p: Record<string, unknown>): Colleague => ({
  id: str(p.employmentId) ?? str(p.id) ?? '', name: str(p.name), nameLocal: str(p.nameLocal), employeeNo: str(p.employeeNo), title: str(p.title),
  unit: str(p.unit) ?? str(obj(p.unit).name), location: str(p.location) ?? str(obj(p.location).name), workPhone: str(p.workPhone), workEmail: str(p.workEmail),
});

export function readDirectory(raw: unknown): Directory {
  const body = obj(raw);
  return { enabled: body.enabled !== false, more: yes(body.more), people: list(body.people).map(personOf) };
}

export async function fetchDirectory(api: ApiClient, search: string): Promise<Directory> {
  const term = search.trim();
  const query = `?limit=${DIRECTORY_LIMIT}${term.length >= SEARCH_MIN ? `&search=${encodeURIComponent(term)}` : ''}`;
  return readDirectory((await api.json('GET', `/api/hrm/directory${query}`)).body);
}

export class DirectoryCache {
  static readonly key = 'hrm.directory';

  constructor(private readonly kv: KeyValueStore) {}

  async save(value: Directory): Promise<void> {
    await this.kv.set(DirectoryCache.key, JSON.stringify(value));
  }

  async load(): Promise<Directory | null> {
    try {
      const raw = JSON.parse((await this.kv.get(DirectoryCache.key)) ?? 'null') as unknown;
      return raw === null ? null : readDirectory(raw);
    } catch {
      return null;
    }
  }

  async clear(): Promise<void> {
    await this.kv.remove(DirectoryCache.key);
  }
}

export interface SearchHit {
  id: string;
  title: string;
  detail: string | null;
}

export interface SearchGroup {
  kind: string;
  items: SearchHit[];
}

export async function fetchSearch(api: ApiClient, q: string): Promise<SearchGroup[]> {
  const body = obj((await api.json('GET', `/api/hrm/me/search?q=${encodeURIComponent(q.trim())}`)).body);
  return list(body.groups).map((g) => ({ kind: str(g.kind) ?? '', items: list(g.items).map((i) => ({ id: str(i.id) ?? '', title: str(i.title) ?? '', detail: str(i.detail) })) }));
}

export class RecentSearches {
  static readonly key = 'hrm.search.recent';

  constructor(private readonly kv: KeyValueStore) {}

  async list(): Promise<string[]> {
    try {
      const raw = JSON.parse((await this.kv.get(RecentSearches.key)) ?? '[]') as unknown;
      return Array.isArray(raw) ? raw.filter((x): x is string => typeof x === 'string') : [];
    } catch {
      return [];
    }
  }

  async add(q: string): Promise<void> {
    const term = q.trim();
    if (term.length < SEARCH_MIN) return;
    await this.kv.set(RecentSearches.key, JSON.stringify([term, ...(await this.list()).filter((x) => x !== term)].slice(0, 5)));
  }

  async clear(): Promise<void> {
    await this.kv.remove(RecentSearches.key);
  }
}
