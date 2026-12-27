// The rules of the weekly grid (slice S1.90; FR-HRM-ATT-22, R-2734, R-2737).
import { describe, expect, it } from 'vitest';
import type { MyWeekView, SheetProject } from '../../api/timesheets';
import { copyWeek, entriesOf, hoursText, mayEnter, minutesOf, newRow, percent, problemsOf, refusalsOf, rowsOf, sum, written, type GridRow } from './timesheets-model';

const project = (id: string, extra: Partial<SheetProject> = {}): SheetProject => ({ id, code: id, name: { en: id }, clientName: null, firstDay: null, lastDay: null, billable: true, bookable: true, tasks: [], ...extra });
const days = (from: number, open = true) => Array.from({ length: 7 }, (_, i) => ({ date: `2026-12-${String(from + i).padStart(2, '0')}`, open, attendanceMinutes: null }));
const week = (from: number, projects: SheetProject[], entries: MyWeekView['sheet'] = null) => ({ weekStart: `2026-12-${from}`, days: days(from), projects, sheet: entries }) as unknown as MyWeekView;
const entry = (date: string, projectId: string, minutes: number, note: string | null = null, billable = true) => ({ date, projectId, taskId: null, billable, minutes, note });

describe('FR-HRM-ATT-22 hours are exact minutes', () => {
  it.each([['7.5', 450], ['7,5', 450], ['7:30', 450], ['7', 420], ['.25', 15], ['0.33', 20], ['0:20', 20], ['24', 1440], ['24:00', 1440], ['۷٫۵', 450], [' 8 ', 480]])('reads %s', (text, minutes) => {
    expect(minutesOf(text)).toBe(minutes);
  });
  it.each(['', '0', '0:00', '  '])('takes "%s" as nothing', (text) => expect(minutesOf(text)).toBeNull());
  it.each(['24:01', '25', '7:5', '7:60', 'seven', '-1', '1.234', '.', '100'])('does not read %s', (text) => expect(minutesOf(text)).toBeUndefined());
  it('writes what it reads, every minute of a day', () => {
    for (let m = 1; m <= 1440; m += 1) expect(minutesOf(hoursText(m))).toBe(m);
  });
  it('shows a share without rounding errors', () => expect([percent(0.7826), percent(1), percent(0.0001), percent(null)]).toEqual(['78.26', '100', '0.01', null]));
});

describe('FR-HRM-ATT-22 rows and entries', () => {
  const entries = [entry('2026-12-15', 'B', 60, 'x'), entry('2026-12-14', 'A', 450), entry('2026-12-14', 'A', 30, null, false)];
  it('makes one row for each project, task and billable mark and gives back the same entries', () => {
    const rows = rowsOf(entries, [project('A'), project('B')]);
    expect(rows.map((r) => [r.projectId, r.billable])).toEqual([['A', true], ['A', false], ['B', true]]);
    expect(new Set(entriesOf(rows).entries.map((e) => JSON.stringify(e)))).toEqual(new Set(entries.map((e) => JSON.stringify(e))));
    expect([sum(rows), sum(rows, '2026-12-14')]).toEqual([540, 480]);
  });
  it('finds the cell of a refusal, the day and the week', () => {
    const { cells } = entriesOf(rowsOf(entries, [project('A'), project('B')]));
    const found = refusalsOf({ 'entries[2].projectId': ['closed'], 'days.2026-12-14': ['full'], week: ['limit'] }, cells);
    expect([...found]).toEqual([['B||true@2026-12-15', 'closed'], ['@2026-12-14', 'full'], ['', 'limit']]);
  });
  it('names a cell it cannot read, a note without hours and two rows that are the same', () => {
    const row = (key: string, cells: GridRow['cells']): GridRow => ({ key, projectId: 'A', taskId: null, billable: true, cells });
    expect([...problemsOf([row('1', { d1: { text: 'x', note: '' }, d2: { text: '', note: 'n' } }), row('2', {})])])
      .toEqual([['1@d1', 'ts.problem.unreadable'], ['1@d2', 'ts.problem.noteAlone'], ['2', 'errors.hrm.timesheet.duplicate']]);
  });
  it('knows whether anything changed, whatever the way the hours are written', () => {
    const rows = rowsOf([entry('2026-12-14', 'A', 450)], [project('A')]);
    const cell = (text: string, note = '') => written([{ ...rows[0], cells: { '2026-12-14': { text, note } } } as GridRow]);
    expect([cell('7.5') === written(rows), cell('7:31') === written(rows), cell('7:30', 'n') === written(rows)]).toEqual([true, false, false]);
  });
  it('gives a new row a key that is not in use, also after a billable mark was changed', () => {
    const first = newRow([], { projectId: 'A', taskId: null, billable: true });
    expect(newRow([{ ...first, billable: false }], { projectId: 'A', taskId: null, billable: true }).key).not.toBe(first.key);
  });
});

describe('FR-HRM-ATT-22 copying last week (R-2737)', () => {
  it('copies hours and marks into empty cells, never notes, and counts the rows it left out', () => {
    const last = week(14, [], { entries: [entry('2026-12-14', 'A', 450, 'secret plan'), entry('2026-12-15', 'A', 60), entry('2026-12-14', 'closed', 60), entry('2026-12-18', 'ending', 60), entry('2026-12-14', 'ending', 30), entry('2026-12-15', 'gone', 5)] } as unknown as MyWeekView['sheet']);
    const now = week(21, [project('A'), project('closed', { bookable: false }), project('ending', { lastDay: '2026-12-22' })]);
    const mine: GridRow = { key: 'k', projectId: 'A', taskId: null, billable: true, cells: { '2026-12-22': { text: '3:00', note: 'mine' } } };
    const done = copyWeek([mine], last, now);
    expect([done.copied, done.left]).toEqual([2, 3]);
    expect(entriesOf(done.rows).entries).toEqual([entry('2026-12-21', 'A', 450), entry('2026-12-22', 'A', 180, 'mine'), entry('2026-12-21', 'ending', 30)]);
    expect(mine.cells['2026-12-21']).toBeUndefined(); // the grid on show is not changed in place
  });
  it('writes new hours only on an open project, task and day', () => {
    const day = { date: '2026-12-14', open: true, attendanceMinutes: null };
    const p = project('A', { firstDay: '2026-12-14', lastDay: '2026-12-14', tasks: [{ id: 't', code: 't', name: {}, open: false }] });
    expect([mayEnter(p, null, day), mayEnter(p, 't', day), mayEnter(p, null, { ...day, open: false }), mayEnter(p, null, { ...day, date: '2026-12-15' }), mayEnter({ ...p, bookable: false }, null, day), mayEnter(undefined, null, day)])
      .toEqual([true, false, false, false, false, false]);
  });
});
