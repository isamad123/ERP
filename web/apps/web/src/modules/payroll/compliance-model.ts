// Pure rules of the compliance screens (slice S1.46a): the month grid of the calendar (weeks start on Monday: the product has no week-start setting yet, R-381), the tasks of a day, the
// reminder days a person types, the register columns a template chooses, and the tone of a status. No statutory value is held here.
import type { ComplianceTask, ImpactItem, RegisterColumn, RegisterKind, TaskStatus } from '../../api/compliance';
import type { Status } from '@erp/ui';

export const OPEN: readonly TaskStatus[] = ['upcoming', 'due', 'overdue'];
export const isOpen = (status: string): boolean => (OPEN as readonly string[]).includes(status);

export const TONE: Record<TaskStatus, Status> = { upcoming: 'pending', due: 'on_hold', overdue: 'blocked', filed: 'approved', not_applicable: 'inactive' };
export const EFFECT_TONE: Record<string, Status> = { add: 'approved', update: 'pending', keep: 'on_hold', unchanged: 'inactive', retire: 'blocked', keep_retired: 'on_hold' };

export const textIn = (text: Record<string, string> | null | undefined, lang: string): string => text?.[lang] || text?.en || Object.values(text ?? {})[0] || '';

const pad = (n: number) => String(n).padStart(2, '0');
export const iso = (year: number, month: number, day: number): string => `${year}-${pad(month)}-${pad(day)}`;

/** The first and last day of a month (month 1 to 12). */
export function monthRange(year: number, month: number): { from: string; to: string } {
  return { from: iso(year, month, 1), to: iso(year, month, new Date(Date.UTC(year, month, 0)).getUTCDate()) };
}

export function shiftMonth(year: number, month: number, by: number): { year: number; month: number } {
  const index = year * 12 + (month - 1) + by;
  return { year: Math.floor(index / 12), month: (index % 12) + 1 };
}

/** The weeks (Monday first) of a month: seven cells each, null before the first and after the last day. */
export function monthGrid(year: number, month: number): (string | null)[][] {
  const days = new Date(Date.UTC(year, month, 0)).getUTCDate();
  const lead = (new Date(Date.UTC(year, month - 1, 1)).getUTCDay() + 6) % 7;
  const cells: (string | null)[] = [...Array<null>(lead).fill(null), ...Array.from({ length: days }, (_, i) => iso(year, month, i + 1))];
  while (cells.length % 7 !== 0) cells.push(null);
  return Array.from({ length: cells.length / 7 }, (_, w) => cells.slice(w * 7, w * 7 + 7));
}

export function tasksByDate(tasks: ComplianceTask[]): Map<string, ComplianceTask[]> {
  const map = new Map<string, ComplianceTask[]>();
  for (const task of tasks) map.set(task.dueDate, [...(map.get(task.dueDate) ?? []), task]);
  return map;
}

/** Reminder days typed as "30, 7": whole numbers 1 to 90, at most six, none twice (largest first); null when something else was typed. */
export function parseLeadDays(text: string): number[] | null {
  const parts = text.split(/[\s,;]+/).filter((p) => p !== '');
  if (parts.length > 6) return null;
  const days: number[] = [];
  for (const part of parts) {
    if (!/^\d{1,2}$/.test(part)) return null;
    const n = Number(part);
    if (n < 1 || n > 90 || days.includes(n)) return null;
    days.push(n);
  }
  return days.sort((a, b) => b - a);
}

export const leadText = (days: number[]): string => days.join(', ');

/** The columns a template chooses, in the order of the catalogue, each with the labels typed (an empty English label falls back to the field name). */
export function chosenColumns(catalogue: string[], chosen: Record<string, { en: string; ur: string }>, order: string[]): RegisterColumn[] {
  const keep = order.filter((f) => f in chosen && catalogue.includes(f));
  return keep.map((field) => {
    const label = chosen[field] as { en: string; ur: string };
    return { field, label: { en: label.en.trim() || field, ...(label.ur.trim() ? { ur: label.ur.trim() } : {}) } };
  });
}

export const REGISTER_KINDS: readonly RegisterKind[] = ['muster_roll', 'wage_register'];

/** A short line saying how a pack's template differs, for the preview (a register: its column count and file type; else the layout keys). */
export function templateSummary(value: Record<string, unknown> | null): { columns: number | null; fileType: string | null } {
  if (!value) return { columns: null, fileType: null };
  const layout = value.layout as { columns?: unknown[] } | undefined;
  return { columns: Array.isArray(layout?.columns) ? layout.columns.length : null, fileType: typeof value.fileType === 'string' ? value.fileType : null };
}

export const impactOrder = (items: ImpactItem[]): ImpactItem[] => {
  const rank: Record<string, number> = { keep: 0, keep_retired: 1, update: 2, add: 3, retire: 4, unchanged: 5 };
  return [...items].sort((a, b) => (rank[a.effect] ?? 9) - (rank[b.effect] ?? 9) || a.key.localeCompare(b.key) || (a.companyCode ?? '').localeCompare(b.companyCode ?? ''));
};
