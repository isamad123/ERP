// Pure rules of the weekly grid (slice S1.90; FR-HRM-ATT-22, R-2734, R-2737): hours as whole minutes, rows from entries and back, copying last week, and where a refusal of the server belongs. No number of its own.
import type { MyWeekView, SheetDay, SheetEntry, SheetProject } from '../../api/timesheets';

export interface Cell { text: string; note: string }
export interface GridRow { key: string; projectId: string; taskId: string | null; billable: boolean; cells: Record<string, Cell> }
export const EMPTY: Cell = { text: '', note: '' };
export const DAY = 1440;

export const rowKey = (e: { projectId: string; taskId: string | null; billable: boolean }) => `${e.projectId}|${e.taskId ?? ''}|${e.billable}`;

/** A row for a new line of the grid; its key stays when the billable mark changes, so it never takes one that is in use. */
export function newRow(rows: readonly GridRow[], line: { projectId: string; taskId: string | null; billable: boolean }): GridRow {
  let key = rowKey(line);
  while (rows.some((r) => r.key === key)) key += '+';
  return { key, projectId: line.projectId, taskId: line.taskId, billable: line.billable, cells: {} };
}

const latin = (text: string) => text.replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x6f0)).replace(/[٠-٩]/g, (d) => String(d.charCodeAt(0) - 0x660)).replace(/[٫,]/g, '.');

/** What was typed as minutes: `7:30`, `7.5` and `7,5` are the same; empty or nought is null; anything else cannot be read (undefined). Digits are counted, never a floating-point hour. */
export function minutesOf(typed: string): number | null | undefined {
  const text = latin(typed).replace(/\s/g, '');
  if (text === '') return null;
  const clock = /^(\d{1,2}):([0-5]\d)$/.exec(text);
  const part = clock ? null : /^(\d{0,2})(?:\.(\d{1,2}))?$/.exec(text);
  const minutes = clock ? Number(clock[1]) * 60 + Number(clock[2]) : part && (part[1] || part[2]) ? Number(part[1] || 0) * 60 + Math.floor((Number((part[2] ?? '').padEnd(2, '0')) * 60 + 50) / 100) : NaN;
  return minutes <= DAY ? minutes || null : undefined;
}

export const hoursText = (minutes: number) => `${Math.floor(minutes / 60)}:${String(minutes % 60).padStart(2, '0')}`;

export const addDays = (iso: string, n: number) => new Date(Date.parse(`${iso}T00:00:00Z`) + n * 86_400_000).toISOString().slice(0, 10);

/** One row for each project, task and billable mark, in the order of the projects. */
export function rowsOf(entries: readonly SheetEntry[], projects: readonly SheetProject[]): GridRow[] {
  const rows = new Map<string, GridRow>();
  for (const e of entries) {
    const key = rowKey(e);
    const row = rows.get(key) ?? { key, projectId: e.projectId, taskId: e.taskId, billable: e.billable, cells: {} };
    row.cells[e.date] = { text: hoursText(e.minutes), note: e.note ?? '' };
    rows.set(key, row);
  }
  const place = new Map(projects.map((p, i) => [p.id, i]));
  return [...rows.values()].sort((a, b) => (place.get(a.projectId) ?? 0) - (place.get(b.projectId) ?? 0));
}

/** What is sent, and which cell each entry came from, so a refusal finds its cell again. */
export function entriesOf(rows: readonly GridRow[]): { entries: SheetEntry[]; cells: string[] } {
  const entries: SheetEntry[] = [];
  const cells: string[] = [];
  for (const row of rows) {
    for (const [date, cell] of Object.entries(row.cells).sort(([a], [b]) => a.localeCompare(b))) {
      const minutes = minutesOf(cell.text);
      if (!minutes) continue;
      entries.push({ date, projectId: row.projectId, taskId: row.taskId, billable: row.billable, minutes, note: cell.note.trim() || null });
      cells.push(`${row.key}@${date}`);
    }
  }
  return { entries, cells };
}

/** The grid as one text, to see whether anything changed since it was saved. */
export const written = (rows: readonly GridRow[]) =>
  rows.flatMap((r) => Object.entries(r.cells).filter(([, c]) => c.text.trim() || c.note.trim()).map(([d, c]) => [rowKey(r), d, minutesOf(c.text) ?? c.text, c.note.trim()].join('|'))).sort().join('\n');

export const sum = (rows: readonly GridRow[], date?: string) => rows.reduce((n, r) => n + Object.entries(r.cells).reduce((m, [d, c]) => (date === undefined || d === date ? m + (minutesOf(c.text) ?? 0) : m), 0), 0);

const inside = (p: SheetProject, date: string) => (!p.firstDay || p.firstDay <= date) && (!p.lastDay || p.lastDay >= date);
/** Whether new hours can be written here; the server decides again. */
export const mayEnter = (p: SheetProject | undefined, taskId: string | null, day: SheetDay) =>
  !!p && p.bookable && day.open && inside(p, day.date) && (taskId === null || p.tasks.some((k) => k.id === taskId && k.open));

/** The problems the screen sees by itself: `<row>@<day>` or `<row>` to a text key of the web, or a server key. */
export function problemsOf(rows: readonly GridRow[]): Map<string, string> {
  const found = new Map<string, string>();
  const seen = new Set<string>();
  for (const row of rows) {
    if (seen.has(rowKey(row))) found.set(row.key, 'errors.hrm.timesheet.duplicate');
    seen.add(rowKey(row));
    for (const [date, cell] of Object.entries(row.cells)) {
      const minutes = minutesOf(cell.text);
      if (minutes === undefined) found.set(`${row.key}@${date}`, 'ts.problem.unreadable');
      else if (minutes === null && cell.note.trim()) found.set(`${row.key}@${date}`, 'ts.problem.noteAlone');
    }
  }
  return found;
}

/** The refusals of the server: `entries[i].x` at its cell, `days.<day>` at the day, anything else at the week. */
export function refusalsOf(fields: Readonly<Record<string, readonly string[]>>, cells: readonly string[]): Map<string, string> {
  const found = new Map<string, string>();
  for (const [field, keys] of Object.entries(fields)) {
    const entry = /^entries\[(\d+)\]/.exec(field);
    const at = entry ? cells[Number(entry[1])] : field.startsWith('days.') ? `@${field.slice(5)}` : undefined;
    found.set(at ?? '', keys[0] ?? 'errors.data.invalid_request');
  }
  return found;
}

/** Last week in this week's empty cells: projects, tasks, billable marks and hours, never notes (R-2737). `left` counts the rows of which something can no longer be booked. */
export function copyWeek(rows: readonly GridRow[], last: MyWeekView, week: MyWeekView): { rows: GridRow[]; copied: number; left: number } {
  const next = rows.map((r) => ({ ...r, cells: { ...r.cells } }));
  const left = new Set<string>();
  let copied = 0;
  const days = new Map(week.days.map((d) => [d.date, d]));
  for (const e of last.sheet?.entries ?? []) {
    const key = rowKey(e);
    const day = days.get(addDays(e.date, 7));
    if (!day) continue; // a shorter week has no such day
    if (!mayEnter(week.projects.find((p) => p.id === e.projectId), e.taskId, day)) { left.add(key); continue; }
    let row = next.find((r) => rowKey(r) === key);
    if (!row) { row = newRow(next, e); next.push(row); }
    if (row.cells[day.date]?.text.trim()) continue;
    row.cells[day.date] = { text: hoursText(e.minutes), note: row.cells[day.date]?.note ?? '' };
    copied += 1;
  }
  return { rows: next, copied, left: left.size };
}

/** A share as a percentage text: 0.7826 is "78.26". */
export const percent = (share: number | null) => (share === null ? null : String(Math.round(share * 10_000) / 100));
