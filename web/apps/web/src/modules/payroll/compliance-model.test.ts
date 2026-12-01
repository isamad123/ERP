import { describe, expect, it } from 'vitest';
import type { ComplianceTask, ImpactItem } from '../../api/compliance';
import { chosenColumns, impactOrder, isOpen, iso, leadText, monthGrid, monthRange, parseLeadDays, shiftMonth, tasksByDate, templateSummary, textIn } from './compliance-model';

const task = (id: string, dueDate: string): ComplianceTask => ({ id, dueDate } as ComplianceTask);

describe('compliance model (S1.46a, FR-HRM-CPL-01)', () => {
  it('the month grid has whole weeks starting on Monday and holds every day once', () => {
    const grid = monthGrid(2027, 2); // 1 February 2027 is a Monday
    expect(grid.every((week) => week.length === 7)).toBe(true);
    expect(grid[0]?.[0]).toBe('2027-02-01');
    expect(grid.flat().filter(Boolean)).toHaveLength(28);
    expect(grid).toHaveLength(4);
    const march = monthGrid(2027, 3); // starts on a Monday too; a month starting on a Sunday pads six cells
    expect(march[0]?.[0]).toBe('2027-03-01');
    const may = monthGrid(2027, 5); // 1 May 2027 is a Saturday
    expect(may[0]?.slice(0, 5)).toEqual([null, null, null, null, null]);
    expect(may[0]?.[5]).toBe('2027-05-01');
    expect(may.flat().filter(Boolean)).toHaveLength(31);
  });

  it('a month range, shifting across a year and the day text', () => {
    expect(monthRange(2028, 2)).toEqual({ from: '2028-02-01', to: '2028-02-29' });
    expect(shiftMonth(2027, 12, 1)).toEqual({ year: 2028, month: 1 });
    expect(shiftMonth(2027, 1, -1)).toEqual({ year: 2026, month: 12 });
    expect(iso(2027, 3, 5)).toBe('2027-03-05');
  });

  it('tasks are grouped by due date and an open status is told from a closed one', () => {
    const map = tasksByDate([task('a', '2027-03-15'), task('b', '2027-03-15'), task('c', '2027-03-20')]);
    expect(map.get('2027-03-15')?.map((t) => t.id)).toEqual(['a', 'b']);
    expect(['upcoming', 'due', 'overdue'].every(isOpen)).toBe(true);
    expect(['filed', 'not_applicable'].some(isOpen)).toBe(false);
  });

  it('reminder days are whole numbers from 1 to 90, at most six, none twice', () => {
    expect(parseLeadDays('7, 30')).toEqual([30, 7]);
    expect(parseLeadDays('')).toEqual([]);
    expect(parseLeadDays('0')).toBeNull();
    expect(parseLeadDays('91')).toBeNull();
    expect(parseLeadDays('7 7')).toBeNull();
    expect(parseLeadDays('1 2 3 4 5 6 7')).toBeNull();
    expect(parseLeadDays('a')).toBeNull();
    expect(leadText([30, 7])).toBe('30, 7');
  });

  it('register columns keep the catalogue, the order chosen and an English label for each', () => {
    const chosen = { employeeNo: { en: 'No', ur: 'نمبر' }, presentDays: { en: ' ', ur: '' }, other: { en: 'x', ur: '' } };
    expect(chosenColumns(['employeeNo', 'presentDays'], chosen, ['presentDays', 'employeeNo', 'other'])).toEqual([
      { field: 'presentDays', label: { en: 'presentDays' } },
      { field: 'employeeNo', label: { en: 'No', ur: 'نمبر' } },
    ]);
    expect(textIn({ en: 'A' }, 'ur')).toBe('A');
    expect(textIn({ en: 'A', ur: 'ب' }, 'ur')).toBe('ب');
    expect(textIn(null, 'en')).toBe('');
  });

  it('a pack preview lists what the customer changed first and summarises a template', () => {
    const item = (key: string, effect: ImpactItem['effect']): ImpactItem => ({ type: 't', key, companyId: null, companyCode: null, effect, customerValue: null, packValue: null });
    expect(impactOrder([item('b', 'unchanged'), item('a', 'add'), item('c', 'keep')]).map((i) => i.effect)).toEqual(['keep', 'add', 'unchanged']);
    expect(templateSummary({ fileType: 'csv', layout: { columns: [1, 2] } })).toEqual({ columns: 2, fileType: 'csv' });
    expect(templateSummary(null)).toEqual({ columns: null, fileType: null });
  });
});
