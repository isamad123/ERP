// Pure helpers of the field task screens (slice S1.67c): the status tone, which buttons a status offers, the calendar grouping, checkpoint and evidence progress and the
// package a person picks. Nothing here decides who may do what: the server judges every move again (the status model is data, R-991); these only decide what is worth offering.
import type { Status } from '@erp/ui';
import type { EvidenceRules, TaskDetail, TaskListItem, TaskStatus } from '../../api/tasks';

export const STATUS_TONE: Record<TaskStatus, Status> = {
  draft: 'draft', assigned: 'pending', acknowledged: 'pending', in_progress: 'info', on_hold: 'on_hold', submitted: 'pending', returned: 'blocked', completed: 'approved', rejected: 'rejected', closed: 'inactive',
};

/** The statuses in which the work is still open (the status model's `open` list): overdue only means something here. */
export const OPEN_STATUSES: readonly TaskStatus[] = ['assigned', 'acknowledged', 'in_progress', 'on_hold', 'returned'];

export type AssigneeAction = 'acknowledge' | 'start' | 'progress' | 'checkpoint' | 'submit' | 'cannotPerform' | 'rework' | 'hold';
export type ManagerAction = 'assign' | 'hold' | 'resume' | 'cancel' | 'close' | 'reopen' | 'reassign' | 'refresh';

/** What the assignee may be offered in a status (the status model's rows for the actor "assignee"). */
export function assigneeActions(status: TaskStatus): AssigneeAction[] {
  switch (status) {
    case 'assigned': return ['acknowledge'];
    case 'acknowledged': return ['start'];
    case 'in_progress': return ['progress', 'checkpoint', 'submit', 'cannotPerform', 'hold'];
    case 'returned': return ['rework'];
    default: return [];
  }
}

/** What a manager, the assigner or the creator may be offered in a status. A permission is still needed for each (the page asks the shell). */
export function managerActions(status: TaskStatus, isGroup: boolean): ManagerAction[] {
  switch (status) {
    case 'draft': return ['assign', 'cancel'];
    case 'assigned': return ['hold', 'cancel', 'reassign', ...(isGroup ? ['refresh' as const] : [])];
    case 'acknowledged': return ['hold', 'cancel', 'reassign'];
    case 'in_progress': return ['hold', 'cancel', 'reassign'];
    case 'on_hold': return ['resume', 'cancel', 'reassign'];
    case 'rejected': return ['close'];
    case 'completed': return ['close', 'reopen'];
    default: return [];
  }
}

/** The actions that ask for a reason or a comment before they are sent (the status model's `reason`/`comment` required rows, plus the optional draft cancel). */
export const NEEDS_REASON: readonly string[] = ['hold', 'cancel', 'reopen', 'reassign'];
export const REASON_REQUIRED_CLOSE: readonly TaskStatus[] = ['rejected'];

export interface CheckpointProgress { done: number; total: number; requiredLeft: number }
export function checkpointProgress(task: Pick<TaskDetail, 'checkpoints'>): CheckpointProgress {
  const total = task.checkpoints.length;
  const done = task.checkpoints.filter((c) => c.completedAt !== null).length;
  const requiredLeft = task.checkpoints.filter((c) => c.required && c.completedAt === null).length;
  return { done, total, requiredLeft };
}

/** With ordered checkpoints only the first one not yet done may be completed; with free ones any open one. */
export function nextCheckpointIds(task: Pick<TaskDetail, 'checkpoints' | 'checkpointsOrdered'>): Set<string> {
  const open = [...task.checkpoints].sort((a, b) => a.sortOrder - b.sortOrder).filter((c) => c.completedAt === null);
  return new Set((task.checkpointsOrdered ? open.slice(0, 1) : open).map((c) => c.id));
}

export interface EvidenceCounts { photos: number; documents: number; signature: boolean }
/** The evidence still missing for a submission, by the task's rules; the server checks again (and says so in its own words). */
export function evidenceMissing(rules: EvidenceRules, have: EvidenceCounts, summary: string, minutes: number | null, recipient: string, checkpointsLeft: number): string[] {
  const missing: string[] = [];
  if (checkpointsLeft > 0) missing.push('checkpoints');
  if (have.photos < rules.photos) missing.push('photos');
  if (have.documents < rules.documents) missing.push('documents');
  if (rules.signature && (!have.signature || recipient.trim() === '')) missing.push('signature');
  if (rules.summaryRequired && summary.trim() === '') missing.push('summary');
  if (rules.workMinutesRequired && (minutes === null || minutes <= 0)) missing.push('minutes');
  return missing;
}

/** Tasks grouped by their company due date for the calendar (undated ones last); dates are the server's `dueDate`, never worked out from the instant in the browser's zone. */
export function groupByDueDate(items: readonly TaskListItem[]): { date: string | null; items: TaskListItem[] }[] {
  const groups = new Map<string | null, TaskListItem[]>();
  for (const item of items) {
    const key = item.dueDate ?? null;
    groups.set(key, [...(groups.get(key) ?? []), item]);
  }
  return [...groups.entries()].sort(([a], [b]) => (a === b ? 0 : a === null ? 1 : b === null ? -1 : a < b ? -1 : 1)).map(([date, list]) => ({ date, items: list }));
}

/** Hours and minutes of a recorded duration as whole numbers; the screen formats them with the locale's numerals. */
export function minutesParts(total: number): { hours: number; minutes: number } {
  const safe = Math.max(0, Math.floor(total));
  return { hours: Math.floor(safe / 60), minutes: safe % 60 };
}

export const textOf = (names: Record<string, string> | null | undefined, lang: string): string => names?.[lang] ?? names?.en ?? Object.values(names ?? {})[0] ?? '';

/** A package file the person picked: the JSON of an export, or null with the reason when it cannot be one. */
export function parsePackage(text: string): { value: Record<string, unknown> | null; problem: 'empty' | 'json' | 'format' | null } {
  if (text.trim() === '') return { value: null, problem: 'empty' };
  try {
    const value = JSON.parse(text) as unknown;
    if (value === null || typeof value !== 'object' || Array.isArray(value) || (value as Record<string, unknown>).format !== 'erp.task-setup/1') return { value: null, problem: 'format' };
    return { value: value as Record<string, unknown>, problem: null };
  } catch {
    return { value: null, problem: 'json' };
  }
}

/** The report measures that are rates (exact decimal fractions of four places in the answer) and the ones that are minutes; every other numeric column is a count. */
export const RATE_COLUMNS: readonly string[] = ['onTimeRate', 'reworkRate'];
export const MINUTE_COLUMNS: readonly string[] = ['avgTurnaroundMinutes', 'avgDecisionMinutes', 'workMinutes'];

/** The instant of a company wall-clock date and time (`2026-12-20`, `17:00`) in an IANA zone, as ISO text with the zone's offset; null when either part is missing or invalid. */
export function zonedInstant(date: string, time: string, timeZone: string): string | null {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(date) || !/^\d{2}:\d{2}$/.test(time)) return null;
  const [y, mo, d] = date.split('-').map(Number) as [number, number, number];
  const [h, mi] = time.split(':').map(Number) as [number, number];
  if (mo < 1 || mo > 12 || d < 1 || d > 31 || h > 23 || mi > 59) return null;
  const guess = Date.UTC(y, mo - 1, d, h, mi);
  const offsetAt = (at: number): number => {
    const parts = new Intl.DateTimeFormat('en-US', { timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' }).formatToParts(new Date(at));
    const get = (type: string) => Number(parts.find((p) => p.type === type)?.value);
    return Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute')) - at;
  };
  // Two passes settle a date near a clock change.
  let at = guess - offsetAt(guess);
  at = guess - offsetAt(at);
  return new Date(at).toISOString();
}

export interface CheckpointDraft { title: string; required: boolean; evidenceKinds?: string[] }
/** The checkpoints of a form as the server takes them: titles trimmed, empty ones dropped; a step keeps the evidence it asks for. */
export function checkpointWrites(rows: readonly CheckpointDraft[]): { title: string; required: boolean; evidenceKinds: string[] }[] {
  return rows.map((r) => ({ title: r.title.trim(), required: r.required, evidenceKinds: r.evidenceKinds ?? [] })).filter((r) => r.title !== '');
}

const stepName = (s: CheckpointDraft) => s.title.trim().toLowerCase();
/** The steps a kind of task (and a template over it) brings: the template's where it has its own, with the kind's compulsory ones (FR-HRM-TFA-07). */
export function kindSteps(kind: readonly CheckpointDraft[] = [], template?: readonly CheckpointDraft[] | null): CheckpointDraft[] {
  if (!template) return [...kind];
  const missing = kind.filter((k) => k.required && !template.some((s) => s.required && stepName(s) === stepName(k)));
  return [...template.filter((s) => !missing.some((k) => stepName(k) === stepName(s))), ...missing];
}
/** The steps after another kind is chosen: what the person added or changed stays, the untouched steps of the kind before give way to the new ones. */
export function changeSteps(rows: readonly CheckpointDraft[], before: readonly CheckpointDraft[], after: readonly CheckpointDraft[]): CheckpointDraft[] {
  const own = rows.filter((r) => !before.some((s) => stepName(s) === stepName(r) && s.required === r.required));
  return [...after.filter((s) => !own.some((r) => stepName(r) === stepName(s))), ...own];
}

/** A fraction of four places as text (`0.8333`) shifted two places to a percentage text (`83.33`), by moving the point in the text: never through a float. */
export function fractionToPercent(value: string): string | null {
  const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(value.trim());
  if (!m) return null;
  const digits = (m[2] ?? '') + (m[3] ?? '').padEnd(2, '0');
  const point = (m[2] ?? '').length;
  const whole = digits.slice(0, point + 2).replace(/^0+(?=\d)/, '');
  const rest = digits.slice(point + 2);
  return `${m[1] ?? ''}${whole}${rest ? `.${rest}` : ''}`;
}
