// Pure rules of the income tax screens (slice S1.36b): checking typed decimals before they are sent, comparing two exact decimals without a floating-point number, the field errors of a
// refused save by line, the table versions grouped by code, and the rows of a new table version as the server reads them. Every rule of tax itself is the server's: nothing here calculates tax.
import type { DeclarationLine, TableRowBody, TableVersion } from '../../api/tax';

/** A non-negative exact decimal as typed: digits, at most one point and four decimals (the server's money scale). */
export const DECIMAL = /^\d{1,15}(\.\d{1,4})?$/;
/** A rate or factor as typed (rates may carry more decimals than money). */
export const RATE = /^\d{1,6}(\.\d{1,10})?$/;
export const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export const CURRENCY = /^[A-Z]{3}$/;
export const TABLE_CODE = /^[a-z0-9][a-z0-9_.-]{0,59}$/;

export const isDecimal = (value: string) => DECIMAL.test(value.trim());
export const isPositive = (value: string) => isDecimal(value) && /[1-9]/.test(value);

/** Compares two non-negative decimal strings exactly: -1, 0 or 1. */
export function compareDecimal(a: string, b: string): number {
  const split = (v: string): [string, string] => {
    const [i = '0', f = ''] = v.trim().split('.');
    return [i.replace(/^0+(?=\d)/, ''), f.replace(/0+$/, '')];
  };
  const [ai, af] = split(a);
  const [bi, bf] = split(b);
  if (ai.length !== bi.length) return ai.length < bi.length ? -1 : 1;
  if (ai !== bi) return ai < bi ? -1 : 1;
  const width = Math.max(af.length, bf.length);
  const fa = af.padEnd(width, '0');
  const fb = bf.padEnd(width, '0');
  return fa === fb ? 0 : fa < fb ? -1 : 1;
}

/** The pending lines of a declaration (the employee may change them); decided lines stay as they are. */
export const pendingLines = (lines: DeclarationLine[]) => lines.filter((l) => l.status === 'pending');
export const decidedLines = (lines: DeclarationLine[]) => lines.filter((l) => l.status !== 'pending');

/** A pending line as the employee edits it; `units` is the count of a per-unit credit (S1.54c G3), empty for another kind. */
export interface LineDraft { key: string; id?: string; kind: string; amount: string; fileIds: string[]; units: string }

export const draftsOf = (lines: DeclarationLine[]): LineDraft[] =>
  pendingLines(lines).map((l) => ({ key: l.id, id: l.id, kind: l.kind, amount: l.declaredAmount ?? '', fileIds: [...l.fileIds], units: l.declaredUnits == null ? '' : String(l.declaredUnits) }));

/** The most a declared count may be (the server and the database refuse more). */
export const MOST_UNITS = 99;

/** A whole count from `least` to the most, or null. */
export function countOf(value: string, least = 1, most = MOST_UNITS): number | null {
  const v = value.trim();
  if (!/^\d{1,3}$/.test(v)) return null;
  const n = Number(v);
  return n >= least && n <= most ? n : null;
}

/** What a draft line lacks, by line key ('kind', 'amount' or 'units': a count is needed exactly for the kinds of a per-unit credit); empty when every line can be sent. */
export function checkDrafts(drafts: LineDraft[], kinds: readonly string[], unitKinds: readonly string[] = []): Map<string, { kind?: true; amount?: true; units?: true }> {
  const found = new Map<string, { kind?: true; amount?: true; units?: true }>();
  for (const d of drafts) {
    const problems: { kind?: true; amount?: true; units?: true } = {};
    if (!kinds.includes(d.kind)) problems.kind = true;
    if (!isPositive(d.amount)) problems.amount = true;
    // A count is checked only for a kind that takes one; a count left in a line whose kind takes none is never sent (review S1.54c finding 5).
    if (unitKinds.includes(d.kind) && countOf(d.units) === null) problems.units = true;
    if (problems.kind || problems.amount || problems.units) found.set(d.key, problems);
  }
  return found;
}

/** True when the drafts differ from the saved pending lines (kind, amount or files of any line, or a line added or removed). */
export function changed(drafts: LineDraft[], saved: DeclarationLine[]): boolean {
  const pending = pendingLines(saved);
  if (drafts.length !== pending.length) return true;
  return drafts.some((d) => {
    const s = pending.find((p) => p.id === d.id);
    return !s || s.kind !== d.kind || !isDecimal(d.amount) || compareDecimal(s.declaredAmount ?? '0', d.amount) !== 0 || s.fileIds.join(',') !== d.fileIds.join(',')
      || (s.declaredUnits == null ? '' : String(s.declaredUnits)) !== d.units.trim();
  });
}

/** The field errors of a refused save as (line number from 1, or null for the whole form, and the server key), in the order the server sent them. */
export function fieldProblems(fieldErrors: Readonly<Record<string, readonly string[]>>, prefix = 'lines'): { line: number | null; field: string; key: string }[] {
  const out: { line: number | null; field: string; key: string }[] = [];
  const pattern = new RegExp(`^${prefix}\\[(\\d+)\\]\\.?(.*)$`, 'i');
  for (const [path, keys] of Object.entries(fieldErrors)) {
    const m = pattern.exec(path);
    for (const key of keys) out.push({ line: m ? Number(m[1]) + 1 : null, field: m ? (m[2] ?? '') : path, key });
  }
  return out;
}

/** Table versions by code (each code's versions by start date), codes in alphabetical order. */
export function byCode(items: TableVersion[]): { code: string; versions: TableVersion[] }[] {
  const map = new Map<string, TableVersion[]>();
  for (const v of items) map.set(v.code, [...(map.get(v.code) ?? []), v]);
  return [...map.entries()].sort(([a], [b]) => a.localeCompare(b)).map(([code, versions]) => ({ code, versions: [...versions].sort((x, y) => x.validFrom.localeCompare(y.validFrom)) }));
}

/** A row of a new table version as typed. */
export interface RowDraft { key: string; lowerBound: string; upperBound: string; fixedAmount: string; rate: string; rowKey: string; currencyCode: string }

export const emptyRow = (n: number): RowDraft => ({ key: `r${n}`, lowerBound: '', upperBound: '', fixedAmount: '', rate: '', rowKey: '', currencyCode: '' });

/** The rows of a version as the form shows them, to be put right (G7, R-3764). */
const typed = (v: string | null) => (v === null ? '' : v.includes('.') ? v.replace(/\.?0+$/, '') : v);
export const draftsOfRows = (rows: TableVersion['rows']): RowDraft[] => rows.map((r, i) => ({
  key: `r${i}`, lowerBound: typed(r.lowerBound), upperBound: typed(r.upperBound), fixedAmount: typed(r.fixedAmount), rate: typed(r.rate), rowKey: r.key ?? '', currencyCode: r.currencyCode ?? '',
}));

/** What a typed row lacks, by row key; the server checks the same again. */
export function checkRows(rows: RowDraft[]): Map<string, Set<keyof RowDraft>> {
  const found = new Map<string, Set<keyof RowDraft>>();
  for (const r of rows) {
    const bad = new Set<keyof RowDraft>();
    const money = (field: 'lowerBound' | 'upperBound' | 'fixedAmount') => { if (r[field].trim() !== '' && !isDecimal(r[field])) bad.add(field); };
    money('lowerBound'); money('upperBound'); money('fixedAmount');
    if (r.rate.trim() !== '' && !RATE.test(r.rate.trim())) bad.add('rate');
    if (r.fixedAmount.trim() === '' && r.rate.trim() === '') bad.add('rate');
    if (!bad.has('lowerBound') && !bad.has('upperBound') && r.lowerBound.trim() !== '' && r.upperBound.trim() !== '' && compareDecimal(r.lowerBound, r.upperBound) >= 0) bad.add('upperBound');
    if (r.currencyCode.trim() !== '' && !CURRENCY.test(r.currencyCode.trim())) bad.add('currencyCode');
    if (r.rowKey.trim().length > 40) bad.add('rowKey');
    if (bad.size > 0) found.set(r.key, bad);
  }
  return found;
}

/** The rows as the server reads them: numbered from 1 in the order shown, empty cells left out. */
export function rowBodies(rows: RowDraft[]): TableRowBody[] {
  return rows.map((r, i) => {
    const body: TableRowBody = { seq: i + 1 };
    if (r.lowerBound.trim()) body.lowerBound = r.lowerBound.trim();
    if (r.upperBound.trim()) body.upperBound = r.upperBound.trim();
    if (r.fixedAmount.trim()) body.fixedAmount = r.fixedAmount.trim();
    if (r.rate.trim()) body.rate = r.rate.trim();
    if (r.rowKey.trim()) body.key = r.rowKey.trim();
    if (r.currencyCode.trim()) body.currencyCode = r.currencyCode.trim();
    return body;
  });
}
