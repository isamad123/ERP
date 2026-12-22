// Pure helpers of the case screens (slice S1.72e): what a note of the chain says (records are stored as facts, plain notes as text), the last day of a deadline, the stage a case
// goes to next, and the case-type editor's draft with the checks made before it is sent (the server checks everything again).
import { OUTCOME_ACTIONS, type CaseType, type CaseTypeWrite, type Names, type Outcome, type Stage } from '../../api/cases';

/** What a note says: its words and the facts beside them. Unknown or unreadable facts are never guessed: the text is shown as it was written. */
export interface NoteView {
  text: string | null;
  to?: string; from?: string; outcome?: string; result?: string; against?: string; heldAt?: string; place?: string; replyDueAt?: string; deciders?: string[];
  legalHold?: string; action?: { id?: string; action: string; status: string; kind?: string; note?: string };
}

// The values the server writes. Each becomes part of a text's key, so a value outside its list is never used: the entry is then shown exactly as it is stored.
const PARTIES: readonly string[] = ['complainant', 'respondent', 'reporter'];
const RESULTS: readonly string[] = ['approved', 'rejected', 'returned', 'cancelled'];
const HOLD_STEPS: readonly string[] = ['set', 'release_requested', 'release_withdrawn', 'lifted'];
const ACTIONS: readonly string[] = OUTCOME_ACTIONS;
const ANSWERS: readonly string[] = ['started', 'dismissed'];
const known = (list: readonly string[], v: unknown): boolean => v === undefined || v === null || (typeof v === 'string' && list.includes(v));

const str = (v: unknown): string | undefined => (typeof v === 'string' && v !== '' ? v : undefined);

function facts(text: string): Record<string, unknown> | null {
  if (!text.startsWith('{')) return null;
  try {
    const value: unknown = JSON.parse(text);
    return value !== null && typeof value === 'object' && !Array.isArray(value) ? (value as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

const defined = <T extends object>(values: T): T => Object.fromEntries(Object.entries(values).filter(([, v]) => v !== undefined)) as T;

/**
 * Reads a note's stored text by its kind (contracts S1.72a, S1.72b). A plain note or addendum is a person's own words and is shown as typed, except the two entries the server
 * itself writes under those kinds (a step of the legal hold, the answer to a proposed action), recognised by their exact keys and known values; the server refuses a typed note in
 * either shape (review S1.72 part e M2). The case's real hold and actions are always shown
 * from the case itself, never from a note.
 */
export function readNote(kind: string, text: string | null): NoteView {
  if (text === null) return { text: null };
  const f = facts(text);
  if (!f) return { text };
  switch (kind) {
    case 'proposal':
      return defined({ text: str(f.reasons) ?? '', outcome: str(f.outcome) });
    case 'decision':
      if (!known(RESULTS, f.result)) return { text };
      return defined({ text: str(f.comment) ?? '', outcome: str(f.outcome), result: str(f.result), deciders: Array.isArray(f.deciders) ? f.deciders.filter((d): d is string => typeof d === 'string') : undefined });
    case 'notice':
    case 'reply':
    case 'hearing':
      if (!known(PARTIES, f.to) || !known(PARTIES, f.from)) return { text };
      return defined({ text: str(f.text) ?? '', to: str(f.to), from: str(f.from), heldAt: str(f.heldAt), place: str(f.place), replyDueAt: str(f.replyDueAt) });
    case 'appeal':
      return defined({ text: str(f.text) ?? '', against: str(f.against) });
    case 'note':
    case 'addendum': {
      const keys = Object.keys(f).sort().join();
      if (keys === 'legalHold,reason' && HOLD_STEPS.includes(String(f.legalHold))) return { text: str(f.reason) ?? '', legalHold: String(f.legalHold) };
      if (kind === 'addendum' && str(f.actionId) && ACTIONS.includes(String(f.action)) && ANSWERS.includes(String(f.status))) {
        return { text: str(f.note) ?? '', action: defined({ id: str(f.actionId), action: String(f.action), status: String(f.status), kind: str(f.kind), note: str(f.note) }) };
      }
      return { text };
    }
    default:
      return { text };
  }
}

/** A deadline is stored as the first moment after its last day; people are told the last day. */
export const lastMoment = (dueAt: string): Date => new Date(new Date(dueAt).getTime() - 1);

/** A document can be made from a notice to a party, a hearing record, an approved decision or an appeal; never from a message to an anonymous reporter. */
export function documentable(kind: string, view: NoteView, purged: boolean): boolean {
  if (purged) return false;
  if (kind === 'decision') return view.result === 'approved';
  if (kind === 'notice') return view.to !== 'reporter';
  return kind === 'hearing' || kind === 'appeal';
}

export const nextStage = (stages: readonly Stage[], current: string): Stage | undefined => {
  const at = stages.findIndex((s) => s.code === current);
  return at < 0 ? undefined : stages[at + 1];
};

/** The templates a type names, whatever the stage, each once. */
export const templatesOf = (templates: Record<string, string[]>): string[] => [...new Set(Object.values(templates).flat())];

// ---------------------------------------------------------------------------------------------- the type editor's draft

export interface StageDraft { key: number; code: string; en: string; ur: string; days: string; basis: string; decision: boolean; appeal: boolean; templates: string }
export interface OutcomeDraft { key: number; code: string; en: string; ur: string; action: string }
export interface PersonDraft { id: string; label: string; available: boolean }
export interface TypeDraft {
  code: string; en: string; ur: string; kind: string; confidentiality: string; stages: StageDraft[]; outcomes: OutcomeDraft[]; intake: PersonDraft[]; committee: PersonDraft[];
  lineManagerSees: boolean; secondStep: boolean; employeeMayRaise: boolean; anonymousAllowed: boolean; reason: string;
}

export const RAISED_BY_EMPLOYEES: readonly string[] = ['grievance', 'complaint', 'harassment'];
export const REPORTED_ANONYMOUSLY: readonly string[] = ['complaint', 'harassment', 'incident', 'other'];
const CODE = /^[a-z][a-z0-9_]{0,39}$/;
const TYPE_CODE = /^[A-Za-z0-9_.-]{1,40}$/;

export const emptyStage = (key: number): StageDraft => ({ key, code: '', en: '', ur: '', days: '', basis: '', decision: false, appeal: false, templates: '' });
export const emptyOutcome = (key: number): OutcomeDraft => ({ key, code: '', en: '', ur: '', action: '' });

export const emptyDraft = (): TypeDraft => ({
  code: '', en: '', ur: '', kind: '', confidentiality: '', stages: [emptyStage(1)], outcomes: [emptyOutcome(1)], intake: [], committee: [],
  lineManagerSees: false, secondStep: false, employeeMayRaise: false, anonymousAllowed: false, reason: '',
});

export function draftOf(type: CaseType, person: (userId: string) => PersonDraft): TypeDraft {
  return {
    code: type.code, en: type.name.en ?? '', ur: type.name.ur ?? '', kind: type.kind, confidentiality: type.confidentiality,
    stages: type.stages.map((s, i) => ({
      key: i + 1, code: s.code, en: s.name.en ?? '', ur: s.name.ur ?? '', days: s.deadlineDays === null || s.deadlineDays === undefined ? '' : String(s.deadlineDays), basis: s.deadlineBasis ?? '',
      decision: s.decision, appeal: s.appeal, templates: (type.templates[s.code] ?? []).join(', '),
    })),
    outcomes: type.outcomes.map((o, i) => ({ key: i + 1, code: o.code, en: o.name.en ?? '', ur: o.name.ur ?? '', action: o.action ?? '' })),
    intake: (type.routing.intake ?? []).map(person), committee: (type.routing.committee ?? []).map(person),
    lineManagerSees: type.routing.lineManagerSees, secondStep: type.routing.secondStep, employeeMayRaise: type.employeeMayRaise, anonymousAllowed: type.anonymousAllowed, reason: '',
  };
}

/** Choosing a kind keeps the draft possible: harassment is always sensitive, and a switch the kind does not allow goes off. */
export function withKind(draft: TypeDraft, kind: string): TypeDraft {
  const confidentiality = kind === 'harassment' ? 'sensitive' : draft.confidentiality;
  return {
    ...draft, kind, confidentiality, lineManagerSees: draft.lineManagerSees && confidentiality === 'standard',
    employeeMayRaise: draft.employeeMayRaise && RAISED_BY_EMPLOYEES.includes(kind), anonymousAllowed: draft.anonymousAllowed && REPORTED_ANONYMOUSLY.includes(kind),
  };
}

export type DraftProblem = 'code' | 'name' | 'kind' | 'confidentiality' | 'stages' | 'outcomes' | 'templates' | 'deadline' | 'appeal';

const twice = (codes: string[]) => new Set(codes).size !== codes.length;
const codesOf = (text: string) => text.split(/[\s,،]+/).filter(Boolean);

/** What still stops the draft from being sent, one word per part of the form. */
export function problemsOf(d: TypeDraft): DraftProblem[] {
  const found: DraftProblem[] = [];
  if (!TYPE_CODE.test(d.code.trim())) found.push('code');
  if (!d.en.trim() || !d.ur.trim()) found.push('name');
  if (!d.kind) found.push('kind');
  if (!d.confidentiality) found.push('confidentiality');
  const named = (rows: { code: string; en: string; ur: string }[]) => rows.length > 0 && rows.every((r) => CODE.test(r.code.trim()) && r.en.trim() && r.ur.trim()) && !twice(rows.map((r) => r.code.trim()));
  if (!named(d.stages)) found.push('stages');
  // A deadline names its days and how they are counted, or has neither: nothing is assumed (AS-4).
  if (d.stages.some((s) => (s.days.trim() === '') !== (s.basis === '') || (s.days.trim() !== '' && !/^[1-9][0-9]{0,3}$/.test(s.days.trim())))) found.push('deadline');
  if (d.stages.filter((s) => s.appeal).length > 1 || d.stages[0]?.appeal) found.push('appeal');
  if (d.stages.some((s) => codesOf(s.templates).some((c) => !CODE.test(c)) || codesOf(s.templates).length > 10)) found.push('templates');
  if (!named(d.outcomes)) found.push('outcomes');
  return found;
}

/** Employees or anonymous reporters may raise it, but nobody is named to take it in: the server then refuses every one of them. The editor warns; it does not block. */
export const nobodyTakesIn = (d: TypeDraft): boolean => (d.employeeMayRaise || d.anonymousAllowed) && !d.intake.some((p) => p.available);

const names = (en: string, ur: string): Names => ({ en: en.trim(), ur: ur.trim() });

export function writeOf(d: TypeDraft, companyId: string, rowVersion?: number): CaseTypeWrite {
  const templates: Record<string, string[]> = {};
  for (const s of d.stages) {
    const codes = [...new Set(codesOf(s.templates))];
    if (codes.length > 0) templates[s.code.trim()] = codes;
  }
  const stages: Stage[] = d.stages.map((s) => ({
    code: s.code.trim(), name: names(s.en, s.ur), deadlineDays: s.days.trim() === '' ? null : Number(s.days.trim()), deadlineBasis: s.days.trim() === '' ? null : s.basis, decision: s.decision, appeal: s.appeal,
  }));
  const outcomes: Outcome[] = d.outcomes.map((o) => ({ code: o.code.trim(), name: names(o.en, o.ur), action: o.action || null }));
  return {
    companyId, code: d.code.trim(), name: names(d.en, d.ur), kind: d.kind, confidentiality: d.confidentiality, stages, outcomes, templates,
    routing: { intake: d.intake.map((p) => p.id), committee: d.committee.map((p) => p.id), lineManagerSees: d.lineManagerSees, secondStep: d.secondStep },
    employeeMayRaise: d.employeeMayRaise, anonymousAllowed: d.anonymousAllowed, ...(rowVersion === undefined ? {} : { rowVersion }), ...(d.reason.trim() ? { reason: d.reason.trim() } : {}),
  };
}
