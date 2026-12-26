// The column names in the cards of a stacked table (S1.74d2; FR-ADM-UXA-06, NFR-11).
import { afterEach, expect, it } from 'vitest';
import { labelStackedTables } from './stacked-tables';

afterEach(() => { document.body.innerHTML = ''; });

const rows = () => [...document.querySelectorAll('tbody tr')].map((r) => [...r.children].map((c) => (c as HTMLElement).dataset.column ?? null));

it('FR-ADM-UXA-06 each value gets its column\'s name; the row\'s own name, empty cells, buttons and spanning cells get none', () => {
  document.body.innerHTML = `<table class="erp-table-stack"><thead><tr><th>Queue</th><th>Waiting</th><th>Failed</th><th><span class="erp-visually-hidden">Actions</span></th></tr></thead>
    <tbody><tr><th scope="row">iam</th><td>4</td><td></td><td><button>Run</button></td></tr><tr><td colspan="2">none</td><td>7</td></tr></tbody></table>
    <table><thead><tr><th>A</th></tr></thead><tbody><tr><td>x</td></tr></tbody></table>`;
  labelStackedTables(document);
  expect(rows()).toEqual([[null, 'Waiting', null, null], [null, 'Failed'], [null]]);

  // Another language, and a value that went: the labels follow.
  document.querySelectorAll('thead th')[1]!.textContent = 'منتظر';
  document.querySelectorAll('tbody td')[4]!.textContent = '';
  labelStackedTables(document);
  expect(rows().slice(0, 2)).toEqual([[null, 'منتظر', null, null], [null, null]]);
});
