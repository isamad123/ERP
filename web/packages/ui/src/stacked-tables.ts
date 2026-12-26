import { useEffect } from 'react';

const NARROW = '(max-width: 63.99rem)'; // where tables.css turns the rows of an `erp-table-stack` table into cards

/** Gives every value of a stacked table the name of its column, which its card shows before the value (tables.css): a card has no heading row, and a bare number says nothing. */
export function labelStackedTables(root: ParentNode): void {
  for (const table of root.querySelectorAll<HTMLTableElement>('table.erp-table-stack')) {
    const names = [...(table.tHead?.rows[0]?.cells ?? [])].flatMap((h) => {
      const name = h.querySelector('.erp-visually-hidden') ? '' : (h.textContent ?? '').trim(); // a column of buttons needs no name
      return Array.from({ length: h.colSpan }, () => name);
    });
    for (const body of table.tBodies) {
      for (const row of body.rows) {
        let column = 0;
        for (const cell of row.cells) {
          const name = cell.tagName === 'TD' && cell.colSpan === 1 && (cell.textContent ?? '').trim() !== '' ? names[column] : '';
          column += cell.colSpan;
          if ((cell.dataset.column ?? '') === (name ?? '')) continue;
          if (name) cell.dataset.column = name;
          else delete cell.dataset.column;
        }
      }
    }
  }
}

/** Keeps the labels right on every screen and in every dialog, while the window is narrow (S1.74d2, FR-ADM-UXA-06). */
export function useStackedTableLabels(): void {
  useEffect(() => {
    const narrow = typeof window.matchMedia === 'function' ? window.matchMedia(NARROW) : null;
    if (!narrow) return undefined;
    let frame = 0;
    const label = () => { frame = 0; labelStackedTables(document); };
    const soon = () => { if (narrow.matches && frame === 0) frame = requestAnimationFrame(label); };
    const observer = new MutationObserver(soon);
    observer.observe(document.body, { childList: true, characterData: true, subtree: true });
    narrow.addEventListener('change', soon);
    soon();
    return () => { observer.disconnect(); narrow.removeEventListener('change', soon); cancelAnimationFrame(frame); };
  }, []);
}
