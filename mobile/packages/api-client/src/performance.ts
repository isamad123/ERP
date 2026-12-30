// The performance functions of the app's client layer (slice S1.71b Build item 8; FR-HRM-MOB-130, -131, PRF-11, OFF-01; R-1494 to R-1497).
// It holds NO business rule (MOB-02, GHR-12): it reads the person's own review cycles, goals and review tasks (S1.49a and S1.49b endpoints) and sends progress updates, review answers
// and the submit. The server decides who may review whom, what a manager sees of a person's team, the anonymity rules and when results are released: the app only shows the answer.
// No task or location data feeds a rating: the forms have no such field (TFA-56, TFA-59). Answers to a review are kept as a draft on the phone until the person sends them; submitting
// needs a connection (OFF-01). Goal weights and progress are fractions from 0 to 1 on the wire; the screens show percents.
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';

const ROOT = '/api/hrm/performance';
const enc = encodeURIComponent;

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const labels = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

// ------------------------------------------------------------------ cycles and goals
export interface MyCycle {
  cycleId: string;
  name: string;
  periodStart: string;
  periodEnd: string;
  /** `draft`, `goal_setting`, `in_progress`, `reviewing` or `closed`. */
  status: string;
  participantId: string | null;
  employmentId: string | null;
  participantStatus: string | null;
  goalsByStatus: Record<string, number>;
  teamSize: number;
}

export function readMyCycles(raw: unknown): MyCycle[] {
  return list(obj(raw).cycles).map((c) => ({
    cycleId: str(c.cycleId) ?? '', name: str(c.name) ?? '', periodStart: str(c.periodStart) ?? '', periodEnd: str(c.periodEnd) ?? '', status: str(c.status) ?? '', participantId: str(c.participantId),
    employmentId: str(c.employmentId), participantStatus: str(c.participantStatus),
    goalsByStatus: Object.fromEntries(Object.entries(obj(c.goalsByStatus)).filter((e): e is [string, number] => typeof e[1] === 'number')), teamSize: num(c.teamSize) ?? 0,
  }));
}

export async function fetchMyCycles(api: ApiClient): Promise<MyCycle[]> {
  return readMyCycles((await api.json('GET', `${ROOT}/my`)).body);
}

export interface Goal {
  id: string;
  cycleId: string;
  title: string;
  description: string | null;
  /** A fraction from 0 to 1. */
  weight: number;
  /** The figure to reach; null for a goal without one, whose progress is a percentage. */
  targetValue: number | null;
  targetUnit: string | null;
  actual: number | null;
  dueDate: string | null;
  /** A fraction from 0 to 1, or null when nothing was recorded. */
  progress: number | null;
  /** `draft`, `agreed`, `in_progress`, `achieved`, `partially_achieved`, `missed` or `cancelled`. */
  status: string;
  /** A new version of an approved goal waits for approval. */
  waiting: boolean;
  rowVersion: number | null;
}

export function readGoal(g: Record<string, unknown>): Goal {
  const target = obj(g.target);
  return {
    id: str(g.id) ?? '', cycleId: str(g.cycleId) ?? '', title: str(g.title) ?? '', description: str(g.description), weight: num(g.weight) ?? 0, targetValue: num(target.value), targetUnit: str(target.unit),
    actual: num(obj(g.actual).value), dueDate: str(g.dueDate), progress: num(g.progress), status: str(g.status) ?? '', waiting: g.waiting === true, rowVersion: num(g.rowVersion),
  };
}

/** The person's own goals of a cycle (`view=mine`: the server limits the list to their own; a manager's team goals are on the web). */
export async function fetchMyGoals(api: ApiClient, cycleId: string): Promise<Goal[]> {
  return list(obj((await api.json('GET', `${ROOT}/goals?cycleId=${enc(cycleId)}&view=mine&limit=200`)).body).items).map(readGoal);
}

export interface GoalProgressInput {
  /** A fraction from 0 to 1 (the screen takes a percent and divides by 100), for a goal without a figure. */
  progress?: number;
  /** The figure reached, for a goal with a target figure: the server works the progress out and refuses a percentage (B161, R-3870). */
  actual?: number;
  comment?: string;
}

export interface ProgressGap {
  field: 'progress' | 'comment';
  code: 'required' | 'range';
}

/** What is missing before sending (the server checks again): a percent from 0 to 100, or the figure reached for a goal with a target figure. */
export function progressGaps(text: string, figure = false): ProgressGap[] {
  const t = text.trim();
  if (t === '') return [{ field: 'progress', code: 'required' }];
  const good = figure ? /^-?\d{1,13}(\.\d{1,4})?$/.test(t) : /^\d{1,3}(\.\d{1,2})?$/.test(t) && Number(t) <= 100;
  return good ? [] : [{ field: 'progress', code: 'range' }];
}

export function progressBody(text: string, comment: string, figure = false): GoalProgressInput {
  const n = Number(text.trim());
  return { ...(figure ? { actual: n } : { progress: Math.round(n * 100) / 10000 }), ...(comment.trim() === '' ? {} : { comment: comment.trim() }) };
}

export async function recordProgress(api: ApiClient, goalId: string, body: GoalProgressInput): Promise<void> {
  await api.json('POST', `${ROOT}/goals/${enc(goalId)}/progress`, body);
}

// ------------------------------------------------------------------ review tasks (self-assessment, manager reviews)
export interface ReviewTask {
  assignmentId: string;
  /** `self`, `manager`, `skip_level`, `peer` or `360`. */
  reviewType: string;
  /** `proposed`, `pending`, `in_progress`, `submitted`, `declined`, `cancelled` or `expired`. */
  status: string;
  dueDate: string | null;
  cycleName: string;
  cycleStatus: string;
  answerable: boolean;
  isAnonymous: boolean;
  /** The person reviewed: their employee number and name (names follow field security; an anonymous review names nobody to the reviewer's peers). */
  subjectNo: string | null;
  subjectName: string | null;
}

export function readReviewTasks(raw: unknown): ReviewTask[] {
  return list(obj(raw).items).map((i) => ({
    assignmentId: str(i.assignmentId) ?? '', reviewType: str(i.reviewType) ?? '', status: str(i.status) ?? '', dueDate: str(i.dueDate), cycleName: str(i.cycleName) ?? '', cycleStatus: str(i.cycleStatus) ?? '',
    answerable: i.answerable === true, isAnonymous: i.isAnonymous === true, subjectNo: str(obj(i.subject).employeeNo), subjectName: str(obj(i.subject).name),
  }));
}

export async function fetchMyReviews(api: ApiClient): Promise<ReviewTask[]> {
  return readReviewTasks((await api.json('GET', `${ROOT}/my-reviews`)).body);
}

export type AnswerValue = string | number | boolean | string[] | { rating?: number | null; comment?: string | null } | null;
export type Answers = Record<string, AnswerValue>;

export type BlockKind = 'section' | 'text' | 'long_text' | 'choice' | 'multi_choice' | 'yes_no' | 'number' | 'rating' | 'competency';

export interface FormBlock {
  id: string;
  kind: BlockKind;
  label: Record<string, string>;
  help: Record<string, string>;
  mandatory: boolean;
  /** For a rating or competency: the scale's lowest and highest whole values. */
  scale: { min: number; max: number } | null;
  options: { code: string; label: Record<string, string> }[];
}

export interface ReviewForm {
  assignmentId: string;
  reviewType: string;
  status: string;
  dueDate: string | null;
  cycleName: string;
  subjectName: string | null;
  canEdit: boolean;
  rowVersion: number;
  answers: Answers;
  blocks: FormBlock[];
}

const KINDS: readonly string[] = ['section', 'text', 'long_text', 'choice', 'multi_choice', 'yes_no', 'number', 'rating', 'competency'];

export function readReviewForm(raw: unknown): ReviewForm {
  const p = obj(raw);
  const form = obj(p.form);
  const scales = new Map(list(form.scales).map((s) => [str(s.code) ?? '', { min: num(s.min) ?? 1, max: num(s.max) ?? 5 }] as const));
  return {
    assignmentId: str(p.assignmentId) ?? '', reviewType: str(p.reviewType) ?? '', status: str(p.status) ?? '', dueDate: str(p.dueDate), cycleName: str(p.cycleName) ?? '', subjectName: str(obj(p.subject).name),
    canEdit: p.canEdit === true, rowVersion: num(p.rowVersion) ?? 0, answers: (obj(p.answers) as Answers),
    blocks: list(form.blocks).filter((b) => KINDS.includes(str(b.kind) ?? '')).map((b) => ({
      id: str(b.id) ?? '', kind: b.kind as BlockKind, label: labels(b.label), help: labels(b.help), mandatory: b.mandatory === true, scale: scales.get(str(b.scale) ?? '') ?? null,
      options: list(b.options).map((o) => ({ code: str(o.code) ?? '', label: labels(o.label) })),
    })),
  };
}

export async function fetchReviewForm(api: ApiClient, assignmentId: string): Promise<ReviewForm> {
  return readReviewForm((await api.json('GET', `${ROOT}/assignments/${enc(assignmentId)}/form`)).body);
}

/** Saves the answers to the server (a draft on the company's side) and answers the new row version. */
export async function saveReviewAnswers(api: ApiClient, assignmentId: string, answers: Answers, rowVersion: number): Promise<number> {
  const p = obj((await api.json('PUT', `${ROOT}/assignments/${enc(assignmentId)}/answers`, { answers, rowVersion })).body);
  return num(p.rowVersion) ?? rowVersion;
}

export async function submitReview(api: ApiClient, assignmentId: string): Promise<void> {
  await api.json('POST', `${ROOT}/assignments/${enc(assignmentId)}/submit`, {});
}

export async function declineReview(api: ApiClient, assignmentId: string, reason: string): Promise<void> {
  await api.json('POST', `${ROOT}/assignments/${enc(assignmentId)}/decline`, { reason });
}

/** The blocks that must be answered before sending and are not (the server checks again): by block id. A section is a heading and needs nothing. */
export function missingAnswers(blocks: readonly FormBlock[], answers: Answers): string[] {
  return blocks.filter((b) => b.mandatory && b.kind !== 'section' && !isAnswered(b, answers[b.id])).map((b) => b.id);
}

function isAnswered(b: FormBlock, v: AnswerValue | undefined): boolean {
  if (v === undefined || v === null) return false;
  if (typeof v === 'string') return v.trim() !== '';
  if (Array.isArray(v)) return v.length > 0;
  if (typeof v === 'object') return b.kind === 'competency' ? typeof v.rating === 'number' : false;
  return true;
}

// ------------------------------------------------------------------ the person's own released result (PRF-11)
export interface MyResult {
  participantId: string;
  released: boolean;
  finalRating: string | null;
  /** The rating to work with after a calibration, when it is another one than the review's own (B162). */
  ratingInForce: string | null;
  finalScore: number | null;
  signedOffAt: string | null;
  acknowledgedAt: string | null;
  /** Whether the person may still acknowledge (signed off, not yet acknowledged). */
  canAcknowledge: boolean;
}

export function readMyResult(raw: unknown): MyResult {
  const p = obj(raw);
  const released = p.released === true;
  const fin = obj(p.final);
  const signoff = obj(p.signoff);
  const signedOffAt = str(signoff.signedOffAt);
  const acknowledgedAt = str(signoff.acknowledgedAt);
  return {
    participantId: str(p.participantId) ?? '', released, finalRating: str(fin.rating), ratingInForce: fin.inForce === fin.rating ? null : str(fin.inForce), finalScore: num(fin.score), signedOffAt, acknowledgedAt, canAcknowledge: released && p.subjectIsMe === true && signedOffAt !== null && acknowledgedAt === null,
  };
}

export async function fetchMyResult(api: ApiClient, participantId: string): Promise<MyResult> {
  return readMyResult((await api.json('GET', `${ROOT}/participants/${enc(participantId)}/results`)).body);
}

export async function acknowledgeResult(api: ApiClient, participantId: string, comment: string): Promise<void> {
  await api.json('POST', `${ROOT}/participants/${enc(participantId)}/acknowledge`, { comment });
}

// ------------------------------------------------------------------ words for the screens
export function reviewChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'submitted':
      return { code: 'submitted', tone: 'ok' };
    case 'pending':
    case 'proposed':
      return { code: 'todo', tone: 'wait' };
    case 'in_progress':
      return { code: 'in_progress', tone: 'wait' };
    case 'declined':
    case 'expired':
      return { code: status, tone: 'bad' };
    case 'cancelled':
      return { code: 'cancelled', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export function goalChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'achieved':
      return { code: 'achieved', tone: 'ok' };
    case 'agreed':
    case 'in_progress':
    case 'partially_achieved':
      return { code: status, tone: 'wait' };
    case 'missed':
      return { code: 'missed', tone: 'bad' };
    case 'draft':
    case 'cancelled':
      return { code: status, tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export function performanceReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known = ['closed', 'not_found', 'forbidden', 'changed', 'locked', 'required', 'own'];
  const last = code.split('.').pop() ?? '';
  return known.includes(last) ? last : 'generic';
}

// ------------------------------------------------------------------ answers kept on the phone until they are sent (OFF-01)
const DRAFT_PREFIX = 'erp.performance.draft.';

export interface ReviewDraft {
  assignmentId: string;
  savedAt: string;
  rowVersion: number;
  answers: Answers;
}

/**
 * The person's typed answers of a review, kept in the encrypted store so a lost connection loses nothing. They are the person's own words of a review and are removed when the review
 * is sent, when the person discards it and at sign-out and wipe (the store is erased). Nothing is sent from here.
 */
export class ReviewDrafts {
  constructor(private readonly store: KeyValueStore) {}

  async save(draft: ReviewDraft): Promise<void> {
    await this.store.set(DRAFT_PREFIX + draft.assignmentId, JSON.stringify(draft));
  }

  async read(assignmentId: string): Promise<ReviewDraft | null> {
    const text = await this.store.get(DRAFT_PREFIX + assignmentId);
    if (!text) return null;
    try {
      const p = obj(JSON.parse(text));
      return { assignmentId, savedAt: str(p.savedAt) ?? '', rowVersion: num(p.rowVersion) ?? 0, answers: obj(p.answers) as Answers };
    } catch {
      return null;
    }
  }

  async remove(assignmentId: string): Promise<void> {
    await this.store.remove(DRAFT_PREFIX + assignmentId);
  }
}
