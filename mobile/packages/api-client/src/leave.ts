// The leave functions of the app's client layer (slice S1.68b Build items 8 to 11; FR-HRM-MOB-50 to -53, LVE-01 to -06, LVE-17, OFF-01, MUX-05, MUX-09; R-1070 to R-1079).
// It holds NO business rule (MOB-02, GHR-12): it builds the requests the server's S1.32b, S1.33a, S1.68b and workflow endpoints take and reads their answers into what a screen
// shows. Whether leave may be taken, what it counts as, and whether a person may decide a request is always the server's answer. Applying needs a connection (the balance and
// the policy checks are the server's); a draft is kept on the phone until then.
import { readQuestions } from './read.ts';
import type { QuestionEntry } from './read.ts';
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';

const ROOT = '/api/hrm';
export const LEAVE_OWNER_TYPE = 'hrm.leave_requests';

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

// ------------------------------------------------------------------ the summary (Build item 8)
export interface LeaveLot {
  quantity: number;
  expiresOn: string;
}

export interface LeaveBalance {
  leaveTypeId: string;
  code: string;
  name: Record<string, string>;
  /** `day`, `half_day` or `hour`: how the balance is counted. */
  unit: string;
  counting: string;
  requiresDocument: boolean;
  leaveYear: number;
  yearStart: string | null;
  yearEnd: string | null;
  balance: number;
  /** Approved leave still to come, and what is left once it is taken. */
  ahead: number;
  afterAhead: number;
  /** What waits for a decision; null when the person may not read their requests. */
  pending: number | null;
  /** Leave about to expire this leave year (open lots with a last day). */
  expiring: LeaveLot[];
  /** The policy in force for the type; null when none applies (then `noPolicy` says why and the server refuses a request). */
  policy: { code: string; version: number | null; model: string } | null;
  noPolicy: string | null;
}

export interface Holiday {
  date: string;
  name: Record<string, string>;
  kind: string;
}

export interface LeaveSummary {
  employmentId: string;
  today: string | null;
  balances: LeaveBalance[];
  /** null when the person may not read them. */
  holidays: Holiday[] | null;
}

export function readLeaveSummary(raw: unknown): LeaveSummary {
  const p = obj(raw);
  // The server's list of the employment's calendar for the year: rows of `{ holiday: { date, name, kind, ... }, chosen, open }` (the web's optional-holidays answer).
  const holidayRows = list(obj(p.holidays).holidays).map((r) => obj(r.holiday));
  return {
    employmentId: str(p.employmentId) ?? '',
    today: str(p.today),
    balances: list(p.balances).map((b) => {
      const policy = obj(b.policy);
      return {
        leaveTypeId: str(b.leaveTypeId) ?? '', code: str(b.code) ?? '', name: i18n(b.name), unit: str(b.unit) ?? 'day', counting: str(b.counting) ?? '', requiresDocument: b.requiresDocument === true,
        leaveYear: num(b.leaveYear) ?? 0, yearStart: str(b.yearStart), yearEnd: str(b.yearEnd), balance: num(b.balance) ?? 0, ahead: num(b.approvedAhead) ?? 0,
        afterAhead: num(b.afterApproved) ?? 0, pending: num(b.pending),
        expiring: list(b.expiring).flatMap((l) => { const q = num(l.quantity); const d = str(l.expiresOn); return q !== null && d ? [{ quantity: q, expiresOn: d }] : []; }),
        policy: str(policy.code) ? { code: str(policy.code) as string, version: num(policy.version), model: str(policy.model) ?? '' } : null,
        noPolicy: str(obj(b.noPolicy).reason),
      };
    }),
    holidays: p.holidays === null || p.holidays === undefined ? null : holidayRows.flatMap((x) => { const d = str(x.date); return d ? [{ date: d, name: i18n(x.name), kind: str(x.kind) ?? '' }] : []; }),
  };
}

export async function fetchLeaveSummary(api: ApiClient): Promise<LeaveSummary> {
  return readLeaveSummary((await api.json('GET', `${ROOT}/me/leave/summary`)).body);
}

// ------------------------------------------------------------------ the history (Build items 8 and 10)
/** The chip of a request status: its word and tone (text and a mark on the screen, never colour alone, MUX-05). */
export function leaveChip(status: string): { code: string; tone: Tone } {
  switch (status) {
    case 'approved':
      return { code: 'approved', tone: 'ok' };
    case 'submitted':
      return { code: 'pending', tone: 'wait' };
    case 'cancel_requested':
      return { code: 'cancel_pending', tone: 'wait' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'cancelled':
      return { code: 'cancelled', tone: 'info' };
    case 'draft':
      return { code: 'draft', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export type LeaveAction = 'submit' | 'edit' | 'cancel' | 'withdraw' | 'change';

export interface LeaveRow {
  id: string;
  requestNo: string;
  leaveTypeId: string;
  leaveTypeName: Record<string, string>;
  unit: string;
  status: string;
  startDate: string;
  endDate: string;
  startPart: string;
  endPart: string;
  days: number;
  hours: number | null;
  reason: string | null;
  files: number;
  workflowInstanceId: string | null;
  /** What the server says the person may still do (it checks again on every call). */
  actions: LeaveAction[];
  rowVersion: number | null;
}

export interface LeaveHistory {
  total: number;
  limit: number;
  offset: number;
  items: LeaveRow[];
}

const ACTIONS: readonly LeaveAction[] = ['submit', 'edit', 'cancel', 'withdraw', 'change'];

export function readLeaveHistory(raw: unknown): LeaveHistory {
  const p = obj(raw);
  return {
    total: num(p.total) ?? 0,
    limit: num(p.limit) ?? 0,
    offset: num(p.offset) ?? 0,
    items: list(p.items).map((r) => ({
      id: str(r.id) ?? '', requestNo: str(r.requestNo) ?? '', leaveTypeId: str(r.leaveTypeId) ?? '', leaveTypeName: i18n(r.leaveTypeName), unit: str(r.unit) ?? 'day', status: str(r.status) ?? '',
      startDate: str(r.startDate) ?? '', endDate: str(r.endDate) ?? '', startPart: str(r.startPart) ?? 'full', endPart: str(r.endPart) ?? 'full', days: num(r.days) ?? 0, hours: num(r.hours),
      reason: str(r.reason), files: num(r.files) ?? 0, workflowInstanceId: str(r.workflowInstanceId), rowVersion: num(r.rowVersion),
      actions: (Array.isArray(r.actions) ? r.actions : []).filter((a): a is LeaveAction => ACTIONS.includes(a as LeaveAction)),
    })),
  };
}

export interface LeaveFilter {
  status?: string | null;
  leaveTypeId?: string | null;
  from?: string | null;
  to?: string | null;
  limit?: number;
  offset?: number;
}

export async function fetchLeaveHistory(api: ApiClient, filter: LeaveFilter = {}): Promise<LeaveHistory> {
  const query = new URLSearchParams();
  for (const [k, v] of Object.entries(filter)) if (v !== null && v !== undefined && v !== '') query.set(k, String(v));
  const suffix = query.size > 0 ? `?${query.toString()}` : '';
  return readLeaveHistory((await api.json('GET', `${ROOT}/me/leave/requests${suffix}`)).body);
}

// ------------------------------------------------------------------ applying (Build item 9)
export type LeavePart = 'full' | 'first_half' | 'second_half';

export interface LeaveInput {
  leaveTypeId: string;
  /** `yyyy-MM-dd`. */
  startDate: string;
  endDate?: string | null;
  startPart?: LeavePart | null;
  endPart?: LeavePart | null;
  /** Only for a type counted in hours. */
  hours?: number | null;
  reason?: string | null;
}

/** What the form must still fill before it asks the server (the server checks every rule again). */
export function leaveGaps(input: Partial<LeaveInput>): ('leaveTypeId' | 'startDate' | 'dateOrder')[] {
  const gaps: ('leaveTypeId' | 'startDate' | 'dateOrder')[] = [];
  if (!input.leaveTypeId) gaps.push('leaveTypeId');
  if (!input.startDate) gaps.push('startDate');
  else if (input.endDate && input.endDate < input.startDate) gaps.push('dateOrder');
  return gaps;
}

export function leaveBody(input: LeaveInput, submit: boolean | null = null): Record<string, unknown> {
  const body: Record<string, unknown> = { leaveTypeId: input.leaveTypeId, startDate: input.startDate, endDate: input.endDate || input.startDate };
  if (input.startPart) body.startPart = input.startPart;
  if (input.endPart) body.endPart = input.endPart;
  if (input.hours !== null && input.hours !== undefined) body.hours = input.hours;
  const reason = input.reason?.trim();
  if (reason) body.reason = reason;
  if (submit !== null) body.submit = submit;
  return body;
}

export interface PlanDay {
  date: string;
  dayType: string;
  quantity: number;
  /** `leave`, `sandwich` or `off`: how the server counted the day. */
  kind: string;
  part: string;
  /** The server's explanation as a key (`hrm.leave.day.*`). */
  reason: string | null;
}

export interface LeavePreview {
  allowed: boolean;
  /** The refusing rule's code, when the server refused. */
  error: string | null;
  /** Field errors by field name. */
  errors: Record<string, string[]> | null;
  /** What a refusal is about, when the server says it: the days of notice needed, the reason HR wrote on a restriction. */
  noticeDays: number | null;
  because: string | null;
  documentRequired: boolean;
  days: PlanDay[];
  total: number;
  unit: string;
  balance: number | null;
  pending: number | null;
  /** What a change gives back of the approved leave it replaces, counted in `after`. */
  returned: number | null;
  after: number | null;
  lowest: number | null;
}

export function readLeavePreview(raw: unknown): LeavePreview {
  const p = obj(raw);
  const plan = obj(p.plan);
  const errors = obj(p.errors);
  const details = obj(p.details);
  return {
    allowed: p.allowed === true,
    error: str(p.error),
    errors: Object.keys(errors).length === 0 ? null : Object.fromEntries(Object.entries(errors).map(([k, v]) => [k, Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []])),
    noticeDays: num(details.minNoticeDays), because: str(details.restriction) ? str(details.reason) : null, // elsewhere `reason` is a code
    documentRequired: p.documentRequired === true,
    days: list(plan.days).map((d) => ({ date: str(d.date) ?? '', dayType: str(d.dayType) ?? '', quantity: num(d.quantity) ?? 0, kind: str(d.kind) ?? 'leave', part: str(d.part) ?? 'full', reason: str(d.reason) })),
    total: num(plan.total) ?? 0,
    unit: str(plan.unit) ?? 'day',
    balance: num(plan.balance),
    pending: num(plan.pending),
    returned: num(plan.returned),
    after: num(plan.after),
    lowest: num(plan.lowest),
  };
}

/** What a preview is about when it is not a new request: the approved leave it would change, or the saved draft. */
export type PreviewAbout = { modifiesRequestId: string } | { requestId: string };

/** The balance effect before submitting (LVE-04): nothing is saved. */
export async function previewLeave(api: ApiClient, input: LeaveInput, about?: PreviewAbout): Promise<LeavePreview> {
  return readLeavePreview((await api.json('POST', `${ROOT}/leave-requests/preview`, { ...leaveBody(input), ...about })).body);
}

export interface LeaveSaved {
  id: string;
  requestNo: string;
  status: string;
  rowVersion: number | null;
  documentRequired: boolean;
}

function readSaved(raw: unknown): LeaveSaved {
  const p = obj(raw);
  return { id: str(p.id) ?? '', requestNo: str(p.requestNo) ?? '', status: str(p.status) ?? '', rowVersion: num(p.rowVersion), documentRequired: p.documentRequired === true };
}

/** Saves the request as a draft (`submit` false) or sends it for approval at once. Needs a connection. */
export async function createLeave(api: ApiClient, input: LeaveInput, submit: boolean): Promise<LeaveSaved> {
  return readSaved((await api.json('POST', `${ROOT}/leave-requests`, leaveBody(input, submit))).body);
}

export async function updateLeaveDraft(api: ApiClient, id: string, input: LeaveInput, rowVersion: number | null): Promise<LeaveSaved> {
  return readSaved((await api.json('PUT', `${ROOT}/leave-requests/${encodeURIComponent(id)}/draft`, { ...leaveBody(input), rowVersion })).body);
}

export async function submitLeave(api: ApiClient, id: string, rowVersion: number | null): Promise<LeaveSaved> {
  return readSaved((await api.json('POST', `${ROOT}/leave-requests/${encodeURIComponent(id)}/submit`, { rowVersion })).body);
}

/** Cancels a draft or approved leave (a cancellation may wait for approval, as the policy says). */
export async function cancelLeave(api: ApiClient, id: string, reason: string, rowVersion: number | null): Promise<LeaveSaved> {
  return readSaved((await api.json('POST', `${ROOT}/leave-requests/${encodeURIComponent(id)}/cancel`, { reason: reason.trim() || null, rowVersion })).body);
}

/** Asks to change approved leave: a new request linked to the old one. */
export async function changeLeave(api: ApiClient, id: string, input: LeaveInput): Promise<LeaveSaved> {
  return readSaved((await api.json('POST', `${ROOT}/leave-requests/${encodeURIComponent(id)}/change`, leaveBody(input, true))).body);
}

/** A request that is with its approvers is withdrawn through the approvals (the web does the same). */
export async function withdrawLeave(api: ApiClient, instanceId: string, reason: string): Promise<void> {
  await api.json('POST', `/api/wf/instances/${encodeURIComponent(instanceId)}/withdraw`, { reason: reason.trim() || null });
}

// ------------------------------------------------------------------ one request (Build items 10 and 11)
export interface LeaveDetail {
  id: string;
  requestNo: string;
  employeeName: string | null;
  employeeNo: string | null;
  leaveTypeCode: string;
  unit: string;
  status: string;
  startDate: string;
  endDate: string;
  startPart: string;
  endPart: string;
  days: number;
  hours: number | null;
  reason: string | null;
  documentRequired: boolean;
  files: number;
  workflowInstanceId: string | null;
  onBehalf: boolean;
  /** Balance before and after for a request still waiting or in draft; null otherwise. */
  impact: { balance: number | null; pending: number | null; returned: number | null; after: number | null } | null;
  dayList: { date: string; quantity: number; kind: string; status: string | null }[];
  rowVersion: number | null;
}

export function readLeaveDetail(raw: unknown): LeaveDetail {
  const p = obj(raw);
  const impact = p.impact === null || p.impact === undefined ? null : obj(p.impact);
  return {
    id: str(p.id) ?? '', requestNo: str(p.requestNo) ?? '', employeeName: str(p.employeeName), employeeNo: str(p.employeeNo), leaveTypeCode: str(p.leaveTypeCode) ?? '', unit: str(p.unit) ?? 'day',
    status: str(p.status) ?? '', startDate: str(p.startDate) ?? '', endDate: str(p.endDate) ?? '', startPart: str(p.startPart) ?? 'full', endPart: str(p.endPart) ?? 'full', days: num(p.days) ?? 0,
    hours: num(p.hours), reason: str(p.reason), documentRequired: p.documentRequired === true, files: Array.isArray(p.fileIds) ? p.fileIds.length : 0, workflowInstanceId: str(p.workflowInstanceId),
    onBehalf: p.onBehalf === true,
    impact: impact ? { balance: num(impact.balance), pending: num(impact.pending), returned: num(impact.returned), after: num(impact.after) } : null,
    dayList: list(p.dayList).map((d) => ({ date: str(d.date) ?? '', quantity: num(d.quantity) ?? 0, kind: str(d.kind) ?? 'leave', status: str(d.status) })),
    rowVersion: num(p.rowVersion),
  };
}

export async function fetchLeaveDetail(api: ApiClient, id: string): Promise<LeaveDetail> {
  return readLeaveDetail((await api.json('GET', `${ROOT}/leave-requests/${encodeURIComponent(id)}/details`)).body);
}

/** One step's decision on the person's request, with the approver's comment (MOB-52). The server shows a person only the requests they made. */
export interface DecisionNote {
  step: Record<string, string>;
  /** `approved`, `rejected`, `returned`, … as the workflow says. */
  status: string;
  comment: string | null;
  actedAt: string | null;
}

export function readDecisionNotes(raw: unknown): DecisionNote[] {
  return list(obj(raw).tasks)
    .filter((t) => str(t.actedAt) !== null)
    .map((t) => ({ step: i18n(t.stepName), status: str(t.status) ?? '', comment: str(t.comment), actedAt: str(t.actedAt) }))
    .sort((a, b) => (a.actedAt ?? '').localeCompare(b.actedAt ?? ''));
}

/** What the approvers decided on the person's own request and what they wrote (the same request page the web's "my requests" opens). */
export async function fetchDecisionNotes(api: ApiClient, instanceId: string): Promise<DecisionNote[]> {
  return readDecisionNotes((await api.json('GET', `/api/wf/instances/${encodeURIComponent(instanceId)}`)).body);
}

export interface CoverageDay {
  date: string;
  teamSize: number;
  away: number;
  percent: number;
  warn: boolean;
  people: { employeeNo: string | null; name: string }[];
}

export interface Coverage {
  teamKnown: boolean;
  limitPercent: number | null;
  teamSize: number;
  warn: boolean;
  days: CoverageDay[];
}

export function readCoverage(raw: unknown): Coverage {
  const p = obj(raw);
  return {
    teamKnown: p.teamKnown === true,
    limitPercent: num(p.limitPercent),
    teamSize: num(p.teamSize) ?? 0,
    warn: p.warn === true,
    days: list(p.days).map((d) => ({
      date: str(d.date) ?? '', teamSize: num(d.teamSize) ?? 0, away: num(d.away) ?? 0, percent: num(d.percent) ?? 0, warn: d.warn === true,
      people: list(d.people).map((x) => ({ employeeNo: str(x.employeeNo), name: [str(x.firstName), str(x.lastName)].filter(Boolean).join(' ') })),
    })),
  };
}

/** Who else of the approver's team is away on the days of a request (LVE-15, LVE-17). The server shows only the people the approver may read. */
export async function fetchCoverage(api: ApiClient, id: string): Promise<Coverage> {
  return readCoverage((await api.json('GET', `${ROOT}/leave-requests/${encodeURIComponent(id)}/coverage`)).body);
}

// ------------------------------------------------------------------ the approver's decision (Build item 11, LVE-17, FR-XM-32)
export type Decision = 'approve' | 'reject' | 'return';

export interface TaskView {
  taskId: string;
  /** The leave request the task is about (the document id of its workflow instance). */
  documentId: string;
  documentType: string;
  status: string;
  requesterName: string | null;
  /** The decisions the server offers this person on this task. */
  actions: Decision[];
  reasonRequired: Decision[];
  canAsk: boolean;
  questions: QuestionEntry[];
}

export function readTask(raw: unknown): TaskView {
  const p = obj(raw);
  const task = obj(p.task);
  const request = obj(p.request);
  const context = obj(p.context);
  const decisions = (v: unknown): Decision[] => (Array.isArray(v) ? v.filter((x): x is Decision => x === 'approve' || x === 'reject' || x === 'return') : []);
  return {
    taskId: str(task.id) ?? '', documentId: str(request.documentId) ?? '', documentType: str(request.documentType) ?? '', status: str(task.status) ?? '',
    requesterName: str(context.requesterName), actions: decisions(context.actions), reasonRequired: decisions(context.reasonRequired),
    canAsk: Array.isArray(context.actions) && context.actions.includes('ask'), questions: readQuestions(p.history),
  };
}

export async function fetchTask(api: ApiClient, taskId: string): Promise<TaskView> {
  return readTask((await api.json('GET', `/api/wf/tasks/${encodeURIComponent(taskId)}`)).body);
}

/** Approve, reject or return the task (online only). The server refuses a person's own request (FR-XM-32) and a reject or return without a reason. */
export async function decideTask(api: ApiClient, taskId: string, decision: Decision, comment: string): Promise<{ status: string }> {
  const body = (await api.json('POST', `/api/wf/tasks/${encodeURIComponent(taskId)}/${decision}`, { comment: comment.trim() || null })).body;
  return { status: str(obj(body).status) ?? '' };
}

// ------------------------------------------------------------------ drafts kept on the phone (Build item 9)
export interface LeaveDraft extends LeaveInput {
  /** Local id of the draft (never sent). */
  id: string;
  savedAt: string;
}

/**
 * Leave drafts saved on the phone while there is no connection (OFF-01: a draft offline, the submit needs the server). A draft is only the person's form values: no balance,
 * no policy answer, nothing the server decides. It is erased with the encrypted store at sign-out and wipe, and removed once the request is saved on the server.
 */
export class LeaveDrafts {
  static readonly key = 'hrm.leave.drafts';

  constructor(private readonly kv: KeyValueStore) {}

  async list(): Promise<LeaveDraft[]> {
    try {
      const raw = JSON.parse((await this.kv.get(LeaveDrafts.key)) ?? '[]') as unknown;
      return list(raw).flatMap((d) => (str(d.id) && str(d.leaveTypeId) && str(d.startDate) ? [{
        id: str(d.id) as string, leaveTypeId: str(d.leaveTypeId) as string, startDate: str(d.startDate) as string, endDate: str(d.endDate), startPart: str(d.startPart) as LeavePart | null,
        endPart: str(d.endPart) as LeavePart | null, hours: num(d.hours), reason: str(d.reason), savedAt: str(d.savedAt) ?? '',
      }] : [])).sort((a, b) => b.savedAt.localeCompare(a.savedAt));
    } catch {
      return [];
    }
  }

  async save(draft: LeaveDraft): Promise<void> {
    const others = (await this.list()).filter((d) => d.id !== draft.id);
    await this.kv.set(LeaveDrafts.key, JSON.stringify([draft, ...others]));
  }

  async remove(id: string): Promise<void> {
    const rest = (await this.list()).filter((d) => d.id !== id);
    if (rest.length === 0) await this.kv.remove(LeaveDrafts.key);
    else await this.kv.set(LeaveDrafts.key, JSON.stringify(rest));
  }

  async clear(): Promise<void> {
    await this.kv.remove(LeaveDrafts.key);
  }
}

// ------------------------------------------------------------------ plain-language codes (MUX-08)
/**
 * The text key of a leave refusal, under `lv.reason.*` in the app's catalogue: the last part of the server's code (`errors.hrm.leave.request.overlap` is `overlap`). The
 * server's own wording for each is in its catalogues; the app carries the same words. Unknown codes fall back to the generic text, never to the raw code.
 */
export function leaveReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.client.offline': 'offline',
    'errors.iam.device.blocked': 'device_blocked',
    'errors.iam.device.not_trusted': 'device_not_trusted',
    'errors.access.forbidden': 'forbidden',
    'errors.workflow.sod_conflict': 'own_request',
    'errors.access.sod_conflict': 'own_request',
    'errors.hrm.leave.below_allowed': 'below_allowed',
    'errors.hrm.leave.no_policy': 'no_policy',
    'errors.hrm.leave.period_locked': 'period_locked',
    'errors.data.required': 'required',
  };
  if (known[code]) return known[code] as string;
  const request = /^errors\.hrm\.leave\.request\.([a-z_]+)$/.exec(code);
  if (request) return request[1] as string;
  const own = /^errors\.hrm\.leave\.my\.([a-z_]+)$/.exec(code);
  return own ? (own[1] as string) : 'generic';
}

/** The text key of a day's counting reason (`hrm.leave.day.sandwich_holiday` is `sandwich_holiday`), under `lv.day.*`. */
export function leaveDayReason(key: string | null): string {
  const m = key ? /^hrm\.leave\.day\.([a-z_]+)$/.exec(key) : null;
  return m ? (m[1] as string) : 'other';
}
