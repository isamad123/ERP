// Pure helpers of the separation screens (slice S1.25b): the open items grouped by who owns them, the title of an item in the reader's language, the checks of the forms that the server
// checks again, and the filters of the probation list. No rule of the business lives here (the server decides); this only keeps a form from sending what it knows will be refused.
import type { OpenItem, ProbationOutcome, Separation, SeparationStatus } from '../../api/separations';
import type { Status } from '@erp/ui';

export const STATUS_TONE: Record<SeparationStatus, Status> = { submitted: 'pending', accepted: 'approved', rejected: 'rejected', withdrawn: 'inactive', completed: 'info' };

/** The sources in the order they are shown; any other source follows in the order it came. */
export const SOURCE_ORDER = ['clearance', 'approval', 'loans', 'expenses'] as const;

export interface ItemGroup { source: string; items: OpenItem[] }

export function groupItems(items: readonly OpenItem[]): ItemGroup[] {
  const sources = [...new Set(items.map((i) => i.source))];
  const rank = (s: string) => { const i = (SOURCE_ORDER as readonly string[]).indexOf(s); return i < 0 ? SOURCE_ORDER.length : i; };
  return sources.map((source, order) => ({ source, order })).sort((a, b) => rank(a.source) - rank(b.source) || a.order - b.order)
    .map(({ source }) => ({ source, items: items.filter((i) => i.source === source) }));
}

/** The item's own words in the reader's language, else English, else the server text of its key with its detail, else the detail. */
export function itemTitle(item: OpenItem, lang: string, server: (key: string, values?: Record<string, string | number>) => string | null): string {
  const own = item.title?.[lang] || item.title?.en;
  if (own) return own;
  return server(item.titleKey, { detail: item.detail ?? '' }) ?? item.detail ?? item.key;
}

/** Whether the person may still ask to withdraw an accepted separation (the permission is checked by the caller). */
export const canAskReverse = (s: Pick<Separation, 'status' | 'reversePending'>): boolean => s.status === 'accepted' && !s.reversePending;

/** The resignation form's checks: the note's length only (the server decides the dates). */
export const NOTE_MAX = 1000;
export const noteTooLong = (note: string): boolean => note.length > NOTE_MAX;

export interface RecordDraft { employeeNo: string; kind: string; lastDay: string; reason: string; note: string }

/** Message keys of what is missing from HR's record-an-exit form: a leaver, a kind, and a last working day for every kind but a resignation. */
export function checkRecord(draft: RecordDraft, employmentFound: boolean): Record<string, string> {
  const errors: Record<string, string> = {};
  if (!employmentFound) errors.employeeNo = 'sep.rec.number.help';
  if (draft.kind === '') errors.kind = 'sep.rec.kind';
  if (draft.kind !== '' && draft.kind !== 'resignation' && draft.lastDay === '') errors.lastDay = 'sep.rec.lastDay.help';
  if (noteTooLong(draft.note)) errors.note = 'sep.resign.note.help';
  return errors;
}

export interface ProposalDraft { outcome: ProbationOutcome; extendTo: string; comments: string }

/** Message keys of what is wrong with a probation proposal: extend needs a date after the current due date, not confirm needs comments, comments are at most 1000 characters. */
export function checkProposal(draft: ProposalDraft, due: string): Record<string, string> {
  const errors: Record<string, string> = {};
  if (draft.outcome === 'extend') {
    if (draft.extendTo === '') errors.extendTo = 'sep.prob.dialog.extendTo.required';
    else if (draft.extendTo <= due) errors.extendTo = 'sep.prob.dialog.extendTo.after';
  }
  if (draft.outcome === 'not_confirm' && draft.comments.trim() === '') errors.comments = 'sep.prob.dialog.comments.required';
  if (noteTooLong(draft.comments)) errors.comments = 'sep.resign.note.help';
  return errors;
}

export const PROBATION_FILTERS = ['open', 'waiting', 'confirmed', 'not_confirmed', 'transferred'] as const;
export type ProbationFilter = (typeof PROBATION_FILTERS)[number];

/** The query of a filter: "open" is the server's default, "waiting" its own switch, the others one status each. */
export const probationQuery = (filter: ProbationFilter): { status?: string; waiting?: boolean } =>
  filter === 'open' ? {} : filter === 'waiting' ? { waiting: true } : { status: filter };

/** Pages of a list: at least one. */
export const pagesOf = (total: number, pageSize: number): number => Math.max(1, Math.ceil(total / pageSize));
