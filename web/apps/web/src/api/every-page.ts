// Every page of a list (gap part G2): a list to choose from is read to its end, never cut at the first page. The server answers at most 200 rows with `next`, the cursor of the rows that follow.
import { requestJson, sendText } from './client';

export const PAGE_SIZE = 200;
/** A guard against a cursor that never ends; far above any list a person chooses from. */
const MAX_PAGES = 500;

export interface PageAsk { limit: number; after?: string }

export async function everyPage<T>(page: (ask: PageAsk) => Promise<{ items: T[]; next?: string | null }>): Promise<T[]> {
  const all: T[] = [];
  let after: string | undefined;
  for (let n = 0; n < MAX_PAGES; n++) {
    const answer = await page({ limit: PAGE_SIZE, ...(after ? { after } : {}) });
    all.push(...answer.items);
    if (!answer.next) return all;
    after = answer.next;
  }
  throw new Error('the list did not end');
}

/** Every row of a list address (with its filters, without limit and cursor). `read` turns the answer's text into the page: pass the reader that keeps money exact where the rows carry amounts. */
export const everyRow = <T>(path: string, signal?: AbortSignal, read?: (text: string) => { items: T[]; next?: string | null }): Promise<T[]> =>
  everyPage<T>(async ({ limit, after }) => {
    const url = `${path}${path.includes('?') ? '&' : '?'}limit=${limit}${after ? `&after=${encodeURIComponent(after)}` : ''}`;
    return read ? read(await sendText('GET', url, undefined, signal)) : requestJson<{ items: T[]; next?: string | null }>('GET', url, signal ? { signal } : {});
  });

/** The same for a list that answers `{total, items}` by page number (`page` and `pageSize`, at most 200 rows). */
export async function allNumbered<T, A extends { total: number; items: T[] }>(page: (ask: { page: number; pageSize: number }) => Promise<A>): Promise<A> {
  const first = await page({ page: 1, pageSize: PAGE_SIZE });
  const items = [...first.items];
  for (let n = 2; items.length < first.total && n <= MAX_PAGES; n++) {
    const next = await page({ page: n, pageSize: PAGE_SIZE });
    if (next.items.length === 0) break;
    items.push(...next.items);
  }
  return { ...first, items };
}

/** The same for a list that pages by `offset` and answers only the rows: a short page is the last one. */
export async function byOffset<T>(page: (offset: number) => Promise<{ items: T[] }>, size: number): Promise<T[]> {
  const all: T[] = [];
  for (let n = 0; n < MAX_PAGES; n++) {
    const { items } = await page(all.length);
    all.push(...items);
    if (items.length < size) break;
  }
  return all;
}
