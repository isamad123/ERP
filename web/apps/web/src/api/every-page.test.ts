// R-3255: a list to choose from is read to its end, whichever way the address pages.
import { describe, expect, it } from 'vitest';
import { allNumbered, byOffset, everyPage } from './every-page';

const ALL = Array.from({ length: 450 }, (_, i) => i);

describe('R-3255 every page of a list', () => {
  it('follows the cursor until there is none', async () => {
    const got = await everyPage<number>(async ({ limit, after }) => {
      const from = Number(after ?? 0);
      return { items: ALL.slice(from, from + limit), next: from + limit < ALL.length ? String(from + limit) : null };
    });
    expect(got).toEqual(ALL);
  });

  it('counts page numbers up to the total', async () => {
    const got = await allNumbered<number, { total: number; items: number[] }>(async ({ page, pageSize }) => ({ total: ALL.length, items: ALL.slice((page - 1) * pageSize, page * pageSize) }));
    expect(got.items).toEqual(ALL);
    expect(got.total).toBe(450);
  });

  it('moves the offset until a short page', async () => {
    const offsets: number[] = [];
    const got = await byOffset<number>(async (offset) => { offsets.push(offset); return { items: ALL.slice(offset, offset + 200) }; }, 200);
    expect(got).toEqual(ALL);
    expect(offsets).toEqual([0, 200, 400]);
  });
});
