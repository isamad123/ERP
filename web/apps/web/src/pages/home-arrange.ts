// The order of the home tiles a role's set-up names (slice S1.91, R-2742): named tiles in their order, hidden ones left out, and any tile the
// set-up does not name (added later) after them in the product's order.
import type { HomeTile } from '../api/home';

export function arrange<T extends { id: string }>(items: readonly T[], tiles: readonly HomeTile[] | undefined): T[] {
  if (!tiles || tiles.length === 0) return [...items];
  const named = new Map(tiles.map((t, i) => [t.id, { i, shown: t.shown }]));
  return items
    .map((item, order) => ({ item, order, rule: named.get(item.id) }))
    .filter((x) => x.rule?.shown !== false)
    .sort((a, b) => (a.rule?.i ?? tiles.length) - (b.rule?.i ?? tiles.length) || a.order - b.order)
    .map((x) => x.item);
}
